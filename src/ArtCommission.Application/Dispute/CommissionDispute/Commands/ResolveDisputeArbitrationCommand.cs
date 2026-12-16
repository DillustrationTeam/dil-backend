using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Common.Services;
using ArtCommission.Application.Concurrency;
using ArtCommission.Application.Dispute.CommissionDispute.Validators;
using ArtCommission.Application.Payment.Common;
using ArtCommission.Domain.Entities.Payment;
using ArtCommission.Domain.Enums;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using INotificationPublisher = ArtCommission.Application.Notifications.Common.INotificationPublisher;

namespace ArtCommission.Application.Dispute.CommissionDispute.Commands;

/// <summary>
/// Command thực thi phán quyết trọng tài và phân bổ tiền ký quỹ Escrow nguyên tử (SCR-22 / UC30).
/// </summary>
public record ResolveDisputeArbitrationCommand(
    Guid DisputeId,
    decimal ClientRefundPercent,
    string AdminNote,
    Guid? ModeratorId = null
) : IRequest<(bool Success, string Message, string[] Errors)>;

public class ResolveDisputeArbitrationCommandHandler
    : IRequestHandler<ResolveDisputeArbitrationCommand, (bool Success, string Message, string[] Errors)>
{
    private readonly IApplicationDbContext _db;
    private readonly IWalletService _walletService;
    private readonly INotificationPublisher _notifications;
    private readonly ILogger<ResolveDisputeArbitrationCommandHandler> _logger;
    private readonly ITrustScoreService? _trustScoreService;

    public ResolveDisputeArbitrationCommandHandler(
        IApplicationDbContext db,
        IWalletService walletService,
        INotificationPublisher notifications,
        ILogger<ResolveDisputeArbitrationCommandHandler> logger,
        ITrustScoreService? trustScoreService = null)
    {
        _db = db;
        _walletService = walletService;
        _notifications = notifications;
        _logger = logger;
        _trustScoreService = trustScoreService;
    }

    public async Task<(bool Success, string Message, string[] Errors)> Handle(
        ResolveDisputeArbitrationCommand request,
        CancellationToken cancellationToken)
    {
        var validator = new ResolveDisputeArbitrationCommandValidator();
        var validationResult = await validator.ValidateAsync(request, cancellationToken);
        if (!validationResult.IsValid)
        {
            return (false, string.Empty, validationResult.Errors.Select(e => e.ErrorMessage).ToArray());
        }

        var lockKey = $"resolve_dispute_{request.DisputeId:D}";

        using (await AsyncKeyedLockManager.LockAsync(lockKey, cancellationToken))
        {
            var isSqlServer = _db.Database.IsRelational() &&
                              _db.Database.ProviderName?.Contains("SqlServer", StringComparison.OrdinalIgnoreCase) == true;

            // Chạy trong 1 EF Core DB Transaction (IApplicationDbContext.Database.BeginTransactionAsync)
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

            try
            {
                if (isSqlServer)
                {
                    await _db.Database.ExecuteSqlInterpolatedAsync(
                        $"EXEC sp_getapplock @Resource = {lockKey}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 10000;",
                        cancellationToken);
                }

                var dispute = await _db.Disputes
                    .Include(d => d.Commission)
                    .FirstOrDefaultAsync(d => d.Id == request.DisputeId && !d.IsDeleted, cancellationToken);

            if (dispute == null)
            {
                return (false, string.Empty, new[] { "Không tìm thấy vụ tranh chấp tương ứng." });
            }

            if (dispute.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase))
            {
                return (false, string.Empty, new[] { "Vụ tranh chấp này đã được phân xử trước đó và đã đóng hồ sơ." });
            }

            var commission = dispute.Commission;
            var totalLockedEscrow = commission.EscrowHeldAmount;
            var creatorUserId = await _db.CreatorProfiles
                .Where(profile => profile.Id == commission.CreatorId && !profile.IsDeleted)
                .Select(profile => profile.UserId)
                .SingleAsync(cancellationToken);

            // Tính toán số tiền phân bổ Escrow
            var clientRefundAmount = Math.Round(totalLockedEscrow * (request.ClientRefundPercent / 100m), 2);
            var creatorGrossAmount = totalLockedEscrow - clientRefundAmount;

            decimal feePercent = await _walletService.GetDecimalConfigAsync(
                PlatformConfigKeys.PlatformFeePercent, 10.0m, cancellationToken);
            decimal platformFee = Math.Round(creatorGrossAmount * (feePercent / 100m), 2);
            decimal creatorPayAmount = Math.Max(0m, creatorGrossAmount - platformFee);
            bool usedCreatorHold = false;

            if (totalLockedEscrow > 0)
            {
                var clientWallet = await _walletService.GetOrCreateWalletAsync(commission.ClientId, cancellationToken);
                var creatorWallet = await _walletService.GetOrCreateWalletAsync(creatorUserId, cancellationToken);

                // ------------------------------------------------------------------
                // SỬA 3 LỖI SỔ CÁI Ở KHỐI NÀY:
                // 1. LockedBalance của Client dùng RefundHeldFundsAsync / ReleaseFundsAsync
                // 2. Tiền trả Creator ghi bằng EscrowReceive
                // 3. Phí sàn ghi bằng PlatformFee
                // ------------------------------------------------------------------
                var effectiveEscrow = Math.Min(clientWallet.LockedBalance, totalLockedEscrow);

                clientRefundAmount = Math.Round(effectiveEscrow * (request.ClientRefundPercent / 100m), 2);
                creatorGrossAmount = effectiveEscrow - clientRefundAmount;
                platformFee = Math.Round(creatorGrossAmount * (feePercent / 100m), 2);
                creatorPayAmount = Math.Max(0m, creatorGrossAmount - platformFee);

                // (1) Phần hoàn về Client: LockedBalance → Balance
                if (clientRefundAmount > 0)
                {
                    await _walletService.RefundHeldFundsAsync(
                        clientWallet,
                        WalletTransactionType.RefundFromHold,
                        clientRefundAmount,
                        "Commission",
                        commission.Id,
                        $"Hoàn {request.ClientRefundPercent}% tiền cọc Escrow do giải quyết tranh chấp (Mã vụ: {dispute.Id}): {request.AdminNote}",
                        cancellationToken);
                }

                // (2) Phần trả Creator: rời hẳn khỏi LockedBalance của Client
                if (creatorGrossAmount > 0)
                {
                    await _walletService.ReleaseFundsAsync(
                        clientWallet,
                        WalletTransactionType.EscrowRelease,
                        creatorGrossAmount,
                        "Commission",
                        commission.Id,
                        $"Giải ngân tiền cọc Escrow theo phán quyết tranh chấp (Mã vụ: {dispute.Id}): {request.AdminNote}",
                        cancellationToken);
                }

                // (3) Creator nhận khoản gộp — chiều VÀO số dư khả dụng
                if (creatorGrossAmount > 0)
                {
                    await _walletService.CreditAsync(
                        creatorWallet,
                        WalletTransactionType.EscrowReceive,
                        creatorGrossAmount,
                        "Commission",
                        commission.Id,
                        $"Nhận tiền cọc Escrow theo phán quyết tranh chấp (Mã vụ: {dispute.Id}): {request.AdminNote}",
                        cancellationToken);
                }

                // (4) Phí sàn — chiều RA
                if (platformFee > 0)
                {
                    await _walletService.DebitAsync(
                        creatorWallet,
                        WalletTransactionType.PlatformFee,
                        platformFee,
                        "Commission",
                        commission.Id,
                        $"Phí nền tảng {feePercent}% trên tiền giải ngân tranh chấp (Mã vụ: {dispute.Id})",
                        cancellationToken);
                }
            }
            else
            {
                // Tranh chấp phát sinh sau khi milestone cuối đã duyệt (ở trạng thái Delivered):
                // tiền mốc cuối đang tạm giữ trong LockedBalance của Creator.
                var creatorWallet = await _walletService.GetOrCreateWalletAsync(creatorUserId, cancellationToken);
                var holdRows = await _db.WalletTransactions
                    .AsNoTracking()
                    .Where(t => t.WalletId == creatorWallet.Id
                        && !t.IsDeleted
                        && t.RefType == "CommissionFinalHold"
                        && t.RefId == commission.Id)
                    .Select(t => new { t.Type, t.Amount })
                    .ToListAsync(cancellationToken);

                var creatorHeld = holdRows.Where(t => t.Type == WalletTransactionType.EscrowHold).Sum(t => t.Amount)
                                - holdRows.Where(t => t.Type == WalletTransactionType.RefundFromHold).Sum(t => t.Amount)
                                - holdRows.Where(t => t.Type == WalletTransactionType.EscrowRelease).Sum(t => t.Amount);
                var effectiveCreatorHeld = Math.Min(creatorWallet.LockedBalance, Math.Max(0m, creatorHeld));

                if (effectiveCreatorHeld > 0)
                {
                    usedCreatorHold = true;
                    var clientWallet = await _walletService.GetOrCreateWalletAsync(commission.ClientId, cancellationToken);
                    clientRefundAmount = Math.Round(effectiveCreatorHeld * (request.ClientRefundPercent / 100m), 2);
                    creatorGrossAmount = effectiveCreatorHeld - clientRefundAmount;
                    platformFee = 0m;
                    creatorPayAmount = creatorGrossAmount;

                    if (creatorGrossAmount > 0)
                    {
                        await _walletService.RefundHeldFundsAsync(
                            creatorWallet,
                            WalletTransactionType.RefundFromHold,
                            creatorGrossAmount,
                            "CommissionFinalHold",
                            commission.Id,
                            $"Mở khoá phần tiền mốc cuối cho Creator theo phán quyết tranh chấp (Mã vụ: {dispute.Id}): {request.AdminNote}",
                            cancellationToken);
                    }

                    if (clientRefundAmount > 0)
                    {
                        await _walletService.ReleaseFundsAsync(
                            creatorWallet,
                            WalletTransactionType.EscrowRelease,
                            clientRefundAmount,
                            "CommissionFinalHold",
                            commission.Id,
                            $"Thu hồi {request.ClientRefundPercent}% tiền tạm giữ mốc cuối để hoàn về Client (Mã vụ: {dispute.Id}): {request.AdminNote}",
                            cancellationToken);

                        await _walletService.CreditAsync(
                            clientWallet,
                            WalletTransactionType.Refund,
                            clientRefundAmount,
                            "CommissionFinalHold",
                            commission.Id,
                            $"Hoàn {request.ClientRefundPercent}% tiền từ khoản tạm giữ nghiệm thu file gốc (Mã vụ: {dispute.Id}): {request.AdminNote}",
                            cancellationToken);
                    }
                }
            }

            // Cập nhật Commission.EscrowStatus sang Refunded / Released / Split
            if (request.ClientRefundPercent >= 100m)
            {
                commission.EscrowStatus = EscrowStatus.Refunded;
            }
            else if (request.ClientRefundPercent <= 0m)
            {
                commission.EscrowStatus = EscrowStatus.Released;
            }
            else
            {
                commission.EscrowStatus = EscrowStatus.Split;
            }

            // Cập nhật Commission.Status sang Completed hoặc Cancelled
            if (request.ClientRefundPercent <= 0m)
            {
                commission.Status = CommissionStatus.Completed;
            }
            else
            {
                commission.Status = CommissionStatus.Cancelled;
            }

            commission.EscrowHeldAmount = 0m;
            if (usedCreatorHold)
            {
                commission.DisbursedAmount = Math.Max(0m, commission.DisbursedAmount - clientRefundAmount);
            }
            else
            {
                commission.DisbursedAmount += creatorPayAmount;
            }
            commission.UpdatedAt = DateTimeOffset.UtcNow;

            // Cập nhật Dispute.Status = "Resolved", Resolution, ResolvedAt = DateTimeOffset.UtcNow
            string resolution = request.ClientRefundPercent >= 100m ? "ClientWin100"
                : request.ClientRefundPercent <= 0m ? "ArtistWin100"
                : $"Split_{request.ClientRefundPercent}_{100 - request.ClientRefundPercent}";

            dispute.Status = "Resolved";
            dispute.Resolution = resolution;
            dispute.ClientRefundAmount = clientRefundAmount;
            dispute.ArtistPayAmount = creatorPayAmount;
            dispute.AdminNote = request.AdminNote;
            dispute.ResolvedAt = DateTimeOffset.UtcNow;
            dispute.UpdatedAt = DateTimeOffset.UtcNow;

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);

            if (_trustScoreService != null)
            {
                var resolvedCreatorUserId = await _db.CreatorProfiles
                    .AsNoTracking()
                    .Where(p => p.Id == commission.CreatorId)
                    .Select(p => p.UserId)
                    .FirstOrDefaultAsync(cancellationToken);

                if (request.ClientRefundPercent >= 100m && resolvedCreatorUserId != Guid.Empty)
                {
                    await _trustScoreService.AdjustScoreAsync(
                        resolvedCreatorUserId,
                        -15,
                        "dispute_lost",
                        $"Thua tranh chấp đơn đặt vẽ “{commission.Title}” (Hoàn tiền 100% cho Client)",
                        sourceType: "CommissionDispute",
                        sourceId: dispute.Id,
                        actorUserId: request.ModeratorId,
                        triggerAutoEscalation: true,
                        ct: cancellationToken);
                }
                else if (request.ClientRefundPercent <= 0m)
                {
                    await _trustScoreService.AdjustScoreAsync(
                        commission.ClientId,
                        -15,
                        "dispute_lost",
                        $"Thua tranh chấp đơn đặt vẽ “{commission.Title}” (Giải ngân 100% cho Creator)",
                        sourceType: "CommissionDispute",
                        sourceId: dispute.Id,
                        actorUserId: request.ModeratorId,
                        triggerAutoEscalation: true,
                        ct: cancellationToken);
                }
                else
                {
                    if (resolvedCreatorUserId != Guid.Empty)
                    {
                        await _trustScoreService.AdjustScoreAsync(
                            resolvedCreatorUserId,
                            -5,
                            "dispute_split",
                            $"Tranh chấp đơn đặt vẽ “{commission.Title}” phân chia trách nhiệm",
                            sourceType: "CommissionDispute",
                            sourceId: dispute.Id,
                            actorUserId: request.ModeratorId,
                            triggerAutoEscalation: true,
                            ct: cancellationToken);
                    }
                    await _trustScoreService.AdjustScoreAsync(
                        commission.ClientId,
                        -5,
                        "dispute_split",
                        $"Tranh chấp đơn đặt vẽ “{commission.Title}” phân chia trách nhiệm",
                        sourceType: "CommissionDispute",
                        sourceId: dispute.Id,
                        actorUserId: request.ModeratorId,
                        triggerAutoEscalation: true,
                        ct: cancellationToken);
                }
            }

            string summary = request.ClientRefundPercent >= 100m
                ? $"Phán quyết Client thắng 100%. Đã hoàn trả {clientRefundAmount:N0} VND vào ví của Client."
                : request.ClientRefundPercent <= 0m
                    ? $"Phán quyết Creator thắng 100%. Đã giải ngân {creatorPayAmount:N0} VND vào ví Creator (sau khi trừ {feePercent}% phí sàn {platformFee:N0} VND)."
                    : $"Phán quyết phân chia ({request.ClientRefundPercent}% - {100 - request.ClientRefundPercent}%). Đã hoàn {clientRefundAmount:N0} VND vào ví Client, giải ngân {creatorPayAmount:N0} VND vào ví Creator.";

            await PublishResolutionNotificationSafeAsync(
                commission.ClientId, commission.Id, dispute.Id, summary, cancellationToken);
            await PublishResolutionNotificationSafeAsync(
                creatorUserId, commission.Id, dispute.Id, summary, cancellationToken);

            return (true, summary, Array.Empty<string>());
        }
        catch (Exception ex)
        {
            await transaction.RollbackAsync(cancellationToken);
            return (false, string.Empty, new[] { $"Lỗi xử lý giao dịch phân xử tranh chấp: {ex.Message}" });
        }
    }
    }

    private async Task PublishResolutionNotificationSafeAsync(
        Guid userId,
        Guid commissionId,
        Guid disputeId,
        string summary,
        CancellationToken cancellationToken)
    {
        try
        {
            await _notifications.PublishAsync(
                userId,
                NotificationType.DisputeStatusChanged,
                "Tranh chấp đã được phân xử",
                summary,
                "Commission",
                commissionId,
                dedupKey: $"DisputeResolved:{disputeId}:{userId}",
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Không phát được thông báo phân xử. UserId={UserId} DisputeId={DisputeId}",
                userId, disputeId);
        }
    }
}