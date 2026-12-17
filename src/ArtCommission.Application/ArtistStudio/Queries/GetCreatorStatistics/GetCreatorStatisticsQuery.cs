using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.ArtistStudio.Queries.GetCreatorStatistics;

public sealed record GetCreatorStatisticsQuery(Guid CreatorId)
    : IRequest<(bool Success, CreatorStatisticsDto? Data, string[] Errors)>;

public sealed record CreatorStatisticsDto(
    decimal CommissionCompletionRate,
    int SuccessfulAuctionCount,
    decimal AverageRating,
    int ReviewCount,
    int TotalOrders = 0,
    int CompletedCount = 0,
    int CancelledCount = 0,
    int DisputeCount = 0,
    int EvaluatedWithDeadlineCount = 0,
    int OnTimeCount = 0,
    int LateCount = 0,
    decimal OnTimeRate = 0m,
    decimal LateRate = 0m,
    decimal CancellationRate = 0m,
    decimal DisputeRate = 0m,
    decimal AverageTurnaroundDays = 0m,
    decimal AverageDelayHours = 0m);

public sealed class GetCreatorStatisticsQueryHandler
    : IRequestHandler<GetCreatorStatisticsQuery, (bool, CreatorStatisticsDto?, string[])>
{
    private readonly IApplicationDbContext _db;

    public GetCreatorStatisticsQueryHandler(IApplicationDbContext db) => _db = db;

    public async Task<(bool, CreatorStatisticsDto?, string[])> Handle(
        GetCreatorStatisticsQuery request, CancellationToken cancellationToken)
    {
        if (request.CreatorId == Guid.Empty)
        {
            return (false, null, ["Thiếu mã creator profile."]);
        }

        var creator = await _db.CreatorProfiles.AsNoTracking()
            .Where(x => (x.Id == request.CreatorId || x.UserId == request.CreatorId) && !x.IsDeleted)
            .Select(x => new { x.Id, x.UserId, x.RatingAverage, x.RatingCount })
            .FirstOrDefaultAsync(cancellationToken);
        if (creator is null)
        {
            return (false, null, ["Không tìm thấy creator profile."]);
        }

        var orders = await _db.Commissions.AsNoTracking()
            .Where(x => x.CreatorId == creator.Id && !x.IsDeleted)
            .Select(x => new
            {
                x.Id,
                x.Status,
                x.DeadlineAt,
                x.CreatedAt,
                x.UpdatedAt
            })
            .ToListAsync(cancellationToken);

        var now = DateTimeOffset.UtcNow;
        var completed = orders.Count(x => x.Status == CommissionStatus.Completed);
        var cancelled = orders.Count(x => x.Status == CommissionStatus.Cancelled);
        var denominator = completed + cancelled;
        var completionRate = denominator == 0 ? 0m : (decimal)completed / denominator;

        var orderIds = orders.Select(x => x.Id).ToList();
        var disputeOrderIds = orderIds.Count > 0
            ? await _db.Disputes.AsNoTracking()
                .Where(d => orderIds.Contains(d.CommissionId) && !d.IsDeleted)
                .Select(d => d.CommissionId)
                .Distinct()
                .CountAsync(cancellationToken)
            : 0;
        var disputeCount = Math.Max(
            orders.Count(x => x.Status == CommissionStatus.Disputed),
            disputeOrderIds);

        var onTimeCount = 0;
        var lateCount = 0;
        var delayHours = new List<double>();
        var turnaroundDays = new List<double>();

        foreach (var order in orders)
        {
            if (order.Status == CommissionStatus.Completed && order.UpdatedAt.HasValue)
            {
                var days = (order.UpdatedAt.Value - order.CreatedAt).TotalDays;
                if (days >= 0) turnaroundDays.Add(days);
            }

            if (!order.DeadlineAt.HasValue) continue;

            if (order.Status is CommissionStatus.Completed or CommissionStatus.Delivered)
            {
                var finishAt = order.UpdatedAt ?? order.CreatedAt;
                if (finishAt > order.DeadlineAt.Value)
                {
                    lateCount++;
                    delayHours.Add((finishAt - order.DeadlineAt.Value).TotalHours);
                }
                else
                {
                    onTimeCount++;
                }
            }
            else if (order.Status is CommissionStatus.InProgress or CommissionStatus.Disputed)
            {
                if (now > order.DeadlineAt.Value)
                {
                    lateCount++;
                    delayHours.Add((now - order.DeadlineAt.Value).TotalHours);
                }
            }
        }

        var evaluatedWithDeadline = onTimeCount + lateCount;
        var onTimeRate = evaluatedWithDeadline == 0 ? 0m : Math.Round((decimal)onTimeCount / evaluatedWithDeadline * 100m, 1);
        var lateRate = evaluatedWithDeadline == 0 ? 0m : Math.Round((decimal)lateCount / evaluatedWithDeadline * 100m, 1);
        var totalOrders = orders.Count;
        var cancellationRate = totalOrders == 0 ? 0m : Math.Round((decimal)cancelled / totalOrders * 100m, 1);
        var disputeRate = totalOrders == 0 ? 0m : Math.Round((decimal)disputeCount / totalOrders * 100m, 1);
        var avgTurnaroundDays = turnaroundDays.Count == 0 ? 0m : Math.Round((decimal)turnaroundDays.Average(), 1);
        var avgDelayHours = delayHours.Count == 0 ? 0m : Math.Round((decimal)delayHours.Average(), 1);

        var successfulAuctions = await _db.Auctions.CountAsync(
            x => x.SellerId == creator.UserId && !x.IsDeleted
                && x.Status == AuctionStatus.Settled && x.WinnerId.HasValue,
            cancellationToken);

        return (true, new CreatorStatisticsDto(
            completionRate,
            successfulAuctions,
            creator.RatingAverage,
            creator.RatingCount,
            totalOrders,
            completed,
            cancelled,
            disputeCount,
            evaluatedWithDeadline,
            onTimeCount,
            lateCount,
            onTimeRate,
            lateRate,
            cancellationRate,
            disputeRate,
            avgTurnaroundDays,
            avgDelayHours), []);
    }
}
