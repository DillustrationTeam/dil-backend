using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Payment.Commands.CreatePayoutRequest;
using ArtCommission.Application.Payment.Common;
using ArtCommission.Application.Payment.Queries.GetPaymentOrders;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Payment.Queries.GetPayoutRequests;

/// <summary>
/// UC49 — GET /api/v1/payout-requests
/// Creator xem lịch sử yêu cầu rút tiền của mình.
/// Admin truyền <paramref name="UserId"/> để xem hàng chờ duyệt của một Creator,
/// hoặc để trống để xem toàn bộ hàng chờ.
/// </summary>
/// <param name="RequesterId">Người gọi API.</param>
/// <param name="IsAdmin">Người gọi có vai trò Administrator không.</param>
/// <param name="UserId">Chỉ Admin dùng — lọc theo Creator.</param>
public record GetPayoutRequestsQuery(
    Guid RequesterId,
    bool IsAdmin,
    string? Status = null,
    Guid? UserId = null,
    string? Cursor = null,
    int Limit = 20
) : IRequest<(bool Success, CursorPage<PayoutRequestDto>? Data, string[] Errors)>;

public class GetPayoutRequestsQueryHandler
    : IRequestHandler<GetPayoutRequestsQuery, (bool, CursorPage<PayoutRequestDto>?, string[])>
{
    private const int MaxLimit = 100;

    private readonly IApplicationDbContext _db;

    public GetPayoutRequestsQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<(bool, CursorPage<PayoutRequestDto>?, string[])> Handle(
        GetPayoutRequestsQuery request,
        CancellationToken cancellationToken)
    {
        var limit = request.Limit <= 0 ? 20 : Math.Min(request.Limit, MaxLimit);

        var query = _db.PayoutRequests
            .AsNoTracking()
            .Where(p => !p.IsDeleted);

        // Creator chỉ thấy đơn của mình. Admin thấy tất cả, hoặc lọc theo 1 Creator.
        if (!request.IsAdmin)
        {
            query = query.Where(p => p.UserId == request.RequesterId);
        }
        else if (request.UserId.HasValue)
        {
            query = query.Where(p => p.UserId == request.UserId.Value);
        }

        if (!string.IsNullOrWhiteSpace(request.Status))
        {
            if (!Enum.TryParse<PayoutStatus>(request.Status, ignoreCase: true, out var status))
            {
                return (false, null,
                    [$"Trạng thái không hợp lệ. Hợp lệ: {string.Join(", ", PayoutStatusNames.All)}."]);
            }

            query = query.Where(p => p.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(request.Cursor))
        {
            if (!DateTimeOffset.TryParse(
                    request.Cursor,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var cursorTime))
            {
                return (false, null, ["Cursor không hợp lệ."]);
            }

            query = query.Where(p => p.CreatedAt < cursorTime);
        }

        var rows = await query
            .OrderByDescending(p => p.CreatedAt)
            .ThenByDescending(p => p.Id)
            .Take(limit + 1)
            .Select(p => new
            {
                Payout = p,
                BankAccount = _db.BankAccounts.FirstOrDefault(b => b.Id == p.BankAccountId)
            })
            .ToListAsync(cancellationToken);

        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            nextCursor = rows[^1].Payout.CreatedAt.ToString(
                "O", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (!request.IsAdmin || rows.Count == 0)
        {
            var plainItems = rows
                .Select(r => CreatePayoutRequestCommandHandler.MapToDto(r.Payout, r.BankAccount))
                .ToList();

            return (true, new CursorPage<PayoutRequestDto>(plainItems, nextCursor), []);
        }

        var userIds = rows.Select(r => r.Payout.UserId).Distinct().ToList();

        var userInfos = await _db.Users
            .AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName, u.AvatarUrl })
            .ToDictionaryAsync(u => u.Id, cancellationToken);

        var wallets = await _db.Wallets
            .AsNoTracking()
            .Where(w => userIds.Contains(w.UserId) && !w.IsDeleted)
            .Select(w => new { w.Id, w.UserId, w.Balance, w.LockedBalance })
            .ToListAsync(cancellationToken);

        var walletByUser = wallets.ToDictionary(w => w.UserId);
        var walletIds = wallets.Select(w => w.Id).ToList();

        var allRecentTx = walletIds.Count == 0
            ? []
            : await _db.WalletTransactions
                .AsNoTracking()
                .Where(tx => walletIds.Contains(tx.WalletId) && !tx.IsDeleted)
                .OrderByDescending(tx => tx.CreatedAt)
                .Take(walletIds.Count * 5)
                .Select(tx => new
                {
                    tx.WalletId,
                    Dto = new PayoutWalletTransactionDto(
                        tx.Id,
                        tx.Type.ToString(),
                        tx.Direction.ToString(),
                        tx.Amount,
                        tx.Note,
                        tx.RefType,
                        tx.RefId,
                        tx.CreatedAt)
                })
                .ToListAsync(cancellationToken);

        var txByWallet = allRecentTx
            .GroupBy(x => x.WalletId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<PayoutWalletTransactionDto>)g.Take(5).Select(x => x.Dto).ToList());

        var items = rows
            .Select(r =>
            {
                var dto = CreatePayoutRequestCommandHandler.MapToDto(r.Payout, r.BankAccount);
                userInfos.TryGetValue(r.Payout.UserId, out var userInfo);
                walletByUser.TryGetValue(r.Payout.UserId, out var wallet);
                IReadOnlyList<PayoutWalletTransactionDto>? recentTx = null;
                if (wallet is not null)
                {
                    txByWallet.TryGetValue(wallet.Id, out recentTx);
                }

                return dto with
                {
                    RequesterName = userInfo?.FullName,
                    RequesterAvatarUrl = userInfo?.AvatarUrl,
                    WalletBalance = wallet?.Balance,
                    WalletLockedBalance = wallet?.LockedBalance,
                    RecentWalletTransactions = recentTx ?? [],
                };
            })
            .ToList();

        return (true, new CursorPage<PayoutRequestDto>(items, nextCursor), []);
    }
}
