using ArtCommission.Application.Admin.DTOs;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Admin.Queries;

/// <summary>
/// Query lấy báo cáo tổng quan hệ thống, KPIs tài chính, vận hành và dữ liệu biểu đồ (SCR-24 / UC32).
/// </summary>
public record GetAdminDashboardOverviewQuery(int Days = 365) : IRequest<AdminDashboardOverviewDto>;

public class GetAdminDashboardOverviewQueryHandler : IRequestHandler<GetAdminDashboardOverviewQuery, AdminDashboardOverviewDto>
{
    private readonly IApplicationDbContext _db;

    public GetAdminDashboardOverviewQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<AdminDashboardOverviewDto> Handle(GetAdminDashboardOverviewQuery request, CancellationToken cancellationToken)
    {
        var days = request.Days is > 0 and <= 365 ? request.Days : 365;
        var now = DateTimeOffset.UtcNow;
        var todayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var sevenDaysAgo = now.AddDays(-7);
        var thirtyDaysAgo = now.AddDays(-30);
        var trendStartDate = todayStart.AddDays(-days);

        // Tải trước 2 danh sách này (vốn dùng cho biểu đồ dòng tiền theo ngày ở mục 5) để dùng
        // luôn cho các KPI tài chính bên dưới — tránh truy vấn lặp và đảm bảo "Tổng GMV"/"Doanh thu
        // phí nền tảng" thực sự phản ánh đúng khoảng `days` đã chọn (7N/30N/90N/12T) thay vì
        // tính all-time như trước (badge thời gian trên thẻ KPI trước đây không có tác dụng gì).
        var recentCommissions = await _db.Commissions
            .AsNoTracking()
            .Where(c => !c.IsDeleted && c.CreatedAt >= trendStartDate && c.Status == CommissionStatus.Completed)
            .Select(c => new { c.CreatedAt, c.FinalPrice, c.EscrowHeldAmount })
            .ToListAsync(cancellationToken);

        var recentPlatformFees = await _db.WalletTransactions
            .AsNoTracking()
            .Where(t => !t.IsDeleted && t.Type == WalletTransactionType.PlatformFee && t.CreatedAt >= trendStartDate)
            .Select(t => new { t.CreatedAt, t.Amount })
            .ToListAsync(cancellationToken);

        var recentNewUsers = await _db.Users
            .AsNoTracking()
            .Where(u => !u.IsDeleted && u.CreatedAt >= trendStartDate)
            .Select(u => u.CreatedAt)
            .ToListAsync(cancellationToken);

        // 1. CHỈ SỐ TÀI CHÍNH (Financial KPIs)
        var totalGmv = recentCommissions.Sum(c => c.FinalPrice);

        // Snapshot trạng thái hiện tại (tiền đang bị khoá NGAY LÚC NÀY), không lọc theo days —
        // một đơn đang InProgress từ trước khoảng `days` vẫn đang giữ escrow thật ở hiện tại.
        var activeEscrowLocked = await _db.Commissions
            .Where(c => !c.IsDeleted && (c.Status == CommissionStatus.InProgress || c.Status == CommissionStatus.Disputed))
            .SumAsync(c => (decimal?)c.EscrowHeldAmount, cancellationToken) ?? 0m;

        var netPlatformRevenue = recentPlatformFees.Sum(t => t.Amount);

        // Số dư ví hiện tại — cũng là snapshot, không lọc theo days.
        var totalPlatformBalance = await _db.Wallets
            .Where(w => !w.IsDeleted)
            .SumAsync(w => (decimal?)(w.Balance + w.LockedBalance), cancellationToken) ?? 0m;

        var totalPayoutsProcessed = await _db.PayoutRequests
            .Where(p => !p.IsDeleted && p.Status == PayoutStatus.Processed && p.CreatedAt >= trendStartDate)
            .SumAsync(p => (decimal?)p.Amount, cancellationToken) ?? 0m;

        var financialKpis = new AdminFinancialKpiDto
        {
            TotalGmv = totalGmv,
            ActiveEscrowLocked = activeEscrowLocked,
            NetPlatformRevenue = netPlatformRevenue,
            TotalPlatformBalance = totalPlatformBalance,
            TotalPayoutsProcessed = totalPayoutsProcessed
        };

        // 2. CHỈ SỐ NGƯỜI DÙNG (User Metrics)
        var totalUsers = await _db.Users
            .CountAsync(u => !u.IsDeleted, cancellationToken);

        var newUsersToday = await _db.Users
            .CountAsync(u => !u.IsDeleted && u.CreatedAt >= todayStart, cancellationToken);

        var newUsersLast7Days = await _db.Users
            .CountAsync(u => !u.IsDeleted && u.CreatedAt >= sevenDaysAgo, cancellationToken);

        var newUsersLast30Days = await _db.Users
            .CountAsync(u => !u.IsDeleted && u.CreatedAt >= thirtyDaysAgo, cancellationToken);

        var newUsersInWindow = recentNewUsers.Count;

        var clientRoleId = await _db.Set<IdentityRole<Guid>>()
            .Where(r => r.Name == UserRoleNames.Client)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var creatorRoleId = await _db.Set<IdentityRole<Guid>>()
            .Where(r => r.Name == UserRoleNames.Creator)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var modRoleId = await _db.Set<IdentityRole<Guid>>()
            .Where(r => r.Name == UserRoleNames.Moderator)
            .Select(r => r.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var totalClients = clientRoleId != Guid.Empty
            ? await _db.Set<IdentityUserRole<Guid>>().CountAsync(ur => ur.RoleId == clientRoleId, cancellationToken)
            : 0;

        var totalCreators = creatorRoleId != Guid.Empty
            ? await _db.Set<IdentityUserRole<Guid>>().CountAsync(ur => ur.RoleId == creatorRoleId, cancellationToken)
            : 0;

        var totalModerators = modRoleId != Guid.Empty
            ? await _db.Set<IdentityUserRole<Guid>>().CountAsync(ur => ur.RoleId == modRoleId, cancellationToken)
            : 0;

        var userMetrics = new AdminUserMetricsDto
        {
            TotalUsers = totalUsers,
            NewUsersToday = newUsersToday,
            NewUsersLast7Days = newUsersLast7Days,
            NewUsersLast30Days = newUsersLast30Days,
            NewUsersInWindow = newUsersInWindow,
            TotalClients = totalClients,
            TotalCreators = totalCreators,
            TotalModerators = totalModerators
        };

        // 3. CHỈ SỐ ĐƠN COMMISSION (Commission Metrics)
        // Snapshot trạng thái hiện tại (đang chờ nhận/đang thực hiện/đã huỷ/tranh chấp) — không lọc
        // theo days vì đây là số đơn ở TRẠNG THÁI đó ngay bây giờ, không phải phát sinh trong kỳ.
        var commissionStatusCounts = await _db.Commissions
            .Where(c => !c.IsDeleted)
            .GroupBy(c => c.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var pendingAcceptanceCount = commissionStatusCounts.FirstOrDefault(x => x.Status == CommissionStatus.PendingAcceptance)?.Count ?? 0;
        var inProgressCount = commissionStatusCounts.FirstOrDefault(x => x.Status == CommissionStatus.InProgress)?.Count ?? 0;
        // Khác với các dòng trên: "hoàn tất" dùng cho thẻ KPI có badge khoảng thời gian (7N/30N/90N/12T),
        // nên phải đếm đúng số đơn hoàn tất TRONG KHOẢNG ĐÓ — tái dùng `recentCommissions` đã lọc theo `trendStartDate`.
        var completedCount = recentCommissions.Count;
        var cancelledCount = commissionStatusCounts.FirstOrDefault(x => x.Status == CommissionStatus.Cancelled)?.Count ?? 0;
        var disputedCount = commissionStatusCounts.FirstOrDefault(x => x.Status == CommissionStatus.Disputed)?.Count ?? 0;
        var totalCommissions = commissionStatusCounts.Sum(x => x.Count);

        var commissionMetrics = new AdminCommissionMetricsDto
        {
            TotalCommissions = totalCommissions,
            PendingAcceptanceCount = pendingAcceptanceCount,
            InProgressCount = inProgressCount,
            CompletedCount = completedCount,
            CancelledCount = cancelledCount,
            DisputedCount = disputedCount
        };

        // 4. HÀNG ĐỢI XỬ LÝ (Action Required Queue)
        var pendingDisputesCount = await _db.Disputes
            .CountAsync(d => !d.IsDeleted && d.Status == "Pending", cancellationToken);

        var pendingCreatorApplicationsCount = await _db.CreatorApplications
            .CountAsync(a => !a.IsDeleted && a.Status == ApplicationStatus.Pending, cancellationToken);

        var pendingPayoutsCount = await _db.PayoutRequests
            .CountAsync(p => !p.IsDeleted && p.Status == PayoutStatus.Pending, cancellationToken);

        var flaggedArtworksCount = await _db.Artworks
            .CountAsync(a => !a.IsDeleted && (a.ModerationStatus == "Flagged" || a.ModerationStatus == "Pending"), cancellationToken);

        var actionRequiredQueue = new AdminActionRequiredQueueDto
        {
            PendingDisputesCount = pendingDisputesCount,
            PendingCreatorApplicationsCount = pendingCreatorApplicationsCount,
            PendingPayoutsCount = pendingPayoutsCount,
            FlaggedArtworksCount = flaggedArtworksCount
        };

        // 5. BIỂU ĐỒ DÒNG TIỀN THEO NGÀY (Revenue Trend)
        // `recentCommissions`/`recentPlatformFees` đã được tải ở mục 1 (dùng chung cho KPI + biểu đồ).
        var trendList = new List<AdminDailyRevenueDto>();
        for (int i = 0; i <= days; i++)
        {
            var date = trendStartDate.AddDays(i).Date;
            var nextDate = date.AddDays(1);

            var dayComms = recentCommissions
                .Where(c => c.CreatedAt.Date == date)
                .ToList();

            var dayGmv = dayComms
                .Sum(c => c.FinalPrice);

            var dayEscrow = dayComms.Sum(c => c.EscrowHeldAmount);
            var dayRevenue = recentPlatformFees
                .Where(t => t.CreatedAt.Date == date)
                .Sum(t => t.Amount);
            var dayNewUsers = recentNewUsers.Count(d => d.Date == date);

            trendList.Add(new AdminDailyRevenueDto
            {
                Date = date.ToString("yyyy-MM-dd"),
                Gmv = dayGmv,
                PlatformRevenue = dayRevenue,
                EscrowDeposited = dayEscrow,
                CompletedCount = dayComms.Count,
                NewUsersCount = dayNewUsers
            });
        }

        // 6. GIAO DỊCH GẦN NHẤT (Recent Transactions - up to 50 for max 10 per page pagination)
        var rawTransactions = await _db.WalletTransactions
            .AsNoTracking()
            .Where(t => !t.IsDeleted)
            .OrderByDescending(t => t.CreatedAt)
            .Take(50)
            .ToListAsync(cancellationToken);

        var recentTxList = new List<AdminRecentTransactionDto>();
        if (rawTransactions.Count > 0)
        {
            var walletIds = rawTransactions.Select(t => t.WalletId).Distinct().ToList();
            var wallets = await _db.Wallets
                .AsNoTracking()
                .Where(w => walletIds.Contains(w.Id))
                .ToDictionaryAsync(w => w.Id, w => w.UserId, cancellationToken);

            var userIds = wallets.Values.Distinct().ToList();
            var users = await _db.Users
                .AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u, cancellationToken);

            recentTxList = rawTransactions.Select(t =>
            {
                wallets.TryGetValue(t.WalletId, out var userId);
                users.TryGetValue(userId, out var user);

                return new AdminRecentTransactionDto
                {
                    Id = t.Id,
                    WalletId = t.WalletId,
                    UserName = user?.FullName ?? user?.UserName ?? "User",
                    UserEmail = user?.Email ?? string.Empty,
                    Type = t.Type.ToString(),
                    Direction = t.Direction.ToString(),
                    Amount = t.Amount,
                    BalanceAfter = t.BalanceAfter,
                    Note = t.Note,
                    CreatedAt = t.CreatedAt
                };
            }).ToList();
        }

        // 7. CHỈ SỐ ĐẤU GIÁ (Auction Metrics)
        var auctionStatusCounts = await _db.Auctions
            .Where(a => !a.IsDeleted)
            .GroupBy(a => a.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var auctionMetrics = new AdminAuctionMetricsDto
        {
            TotalAuctions = auctionStatusCounts.Sum(x => x.Count),
            ScheduledCount = auctionStatusCounts.FirstOrDefault(x => x.Status == AuctionStatus.Scheduled)?.Count ?? 0,
            ActiveCount = auctionStatusCounts.FirstOrDefault(x => x.Status == AuctionStatus.Active)?.Count ?? 0,
            CompletedSettledCount = auctionStatusCounts
                .Where(x => x.Status == AuctionStatus.Ended || x.Status == AuctionStatus.Settled || x.Status == AuctionStatus.Completed || x.Status == AuctionStatus.AwaitingPhysical || x.Status == AuctionStatus.InTransit)
                .Sum(x => x.Count),
            DisputedCount = auctionStatusCounts.FirstOrDefault(x => x.Status == AuctionStatus.Disputed)?.Count ?? 0,
            CancelledExpiredCount = auctionStatusCounts
                .Where(x => x.Status == AuctionStatus.Cancelled || x.Status == AuctionStatus.Expired)
                .Sum(x => x.Count)
        };

        // 8. CHỈ SỐ TRAO ĐỔI TRANH (Trade Metrics)
        var tradeStatusCounts = await _db.ArtTrades
            .Where(t => !t.IsDeleted)
            .GroupBy(t => t.Status)
            .Select(g => new { Status = g.Key, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var tradeMetrics = new AdminTradeMetricsDto
        {
            TotalTrades = tradeStatusCounts.Sum(x => x.Count),
            ProposedCount = tradeStatusCounts.FirstOrDefault(x => x.Status == TradeStatus.Proposed)?.Count ?? 0,
            InProgressCount = tradeStatusCounts
                .Where(x => x.Status == TradeStatus.Accepted || x.Status == TradeStatus.BothSubmitted)
                .Sum(x => x.Count),
            CompletedCount = tradeStatusCounts.FirstOrDefault(x => x.Status == TradeStatus.Completed)?.Count ?? 0,
            DisputedCount = tradeStatusCounts.FirstOrDefault(x => x.Status == TradeStatus.Disputed)?.Count ?? 0,
            CancelledRejectedCount = tradeStatusCounts
                .Where(x => x.Status == TradeStatus.Rejected || x.Status == TradeStatus.Cancelled)
                .Sum(x => x.Count)
        };

        return new AdminDashboardOverviewDto
        {
            FinancialKpis = financialKpis,
            UserMetrics = userMetrics,
            CommissionMetrics = commissionMetrics,
            ActionRequiredQueue = actionRequiredQueue,
            RevenueTrend = trendList,
            RecentTransactions = recentTxList,
            AuctionMetrics = auctionMetrics,
            TradeMetrics = tradeMetrics
        };
    }
}
