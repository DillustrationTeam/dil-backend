using ArtCommission.Application.Auction.Commands.Delivery;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace ArtCommission.API.BackgroundWorkers;

/// <summary>Cấu hình job nhắc người bán gửi bằng chứng kháng cáo.</summary>
public sealed class SellerAppealReminderSettings
{
    public bool Enabled { get; set; } = true;

    /// <summary>Chu kỳ quét (phút). Để 5 phút để mốc "mỗi giờ" luôn có lượt chạy đúng giờ.</summary>
    public int IntervalMinutes { get; set; } = 5;

    /// <summary>Chờ trước lượt chạy đầu tiên (giây).</summary>
    public int InitialDelaySeconds { get; set; } = 60;

    public int BatchSize { get; set; } = 200;
}

/// <summary>
/// Sau khi người mua khiếu nại giao nhận, NGƯỜI BÁN có 24 giờ để gửi bằng chứng kháng cáo.
/// Worker này nhắc người bán MỖI GIỜ một lần trong suốt cửa sổ đó; quá 24 giờ thì Admin toàn quyền
/// quyết định nên không nhắc nữa.
///
/// Chống trùng: dedupKey <c>SellerAppealReminder:{auctionId}:{hourIndex}</c> — mỗi giờ đúng 1 thông báo,
/// dù job quét 5 phút/lần. Hết giờ, người bán đã gửi kháng cáo hoặc Admin đã phân xử → dừng nhắc.
/// </summary>
public sealed class SellerAppealReminderWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IOptionsMonitor<SellerAppealReminderSettings> _settings;
    private readonly ILogger<SellerAppealReminderWorker> _logger;

    public SellerAppealReminderWorker(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<SellerAppealReminderSettings> settings,
        ILogger<SellerAppealReminderWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _settings.CurrentValue;
        if (!options.Enabled)
        {
            _logger.LogInformation("Seller appeal reminder worker is disabled by configuration.");
            return;
        }

        _logger.LogInformation(
            "Job nhắc người bán gửi bằng chứng kháng cáo khởi động: chu kỳ {Minutes} phút, nhắc mỗi giờ trong {Hours} giờ kể từ khi người mua khiếu nại.",
            options.IntervalMinutes, SubmitSellerAppealCommandHandler.AppealWindowHours);

        if (options.InitialDelaySeconds > 0)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(options.InitialDelaySeconds), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.IntervalMinutes)));
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await SafeWaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var options = _settings.CurrentValue;
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var notifications = scope.ServiceProvider
                .GetRequiredService<ArtCommission.Application.Notifications.Common.INotificationPublisher>();

            var now = DateTimeOffset.UtcNow;
            var windowStart = now.AddHours(-SubmitSellerAppealCommandHandler.AppealWindowHours);
            // Nhắc bắt đầu sau 1 giờ: lúc mở khiếu nại người bán đã nhận thông báo đầu tiên rồi.
            var firstReminderAt = now.AddHours(-1);

            var due = await db.Set<ArtCommission.Domain.Entities.Auction.AuctionDelivery>()
                .AsNoTracking()
                .Where(d => !d.IsDeleted
                            && d.Status == DeliveryStatus.Disputed
                            && d.DisputeResolvedAt == null
                            && d.SellerAppealStatus == null
                            && d.DisputeOpenedAt != null
                            && d.DisputeOpenedAt > windowStart
                            && d.DisputeOpenedAt <= firstReminderAt)
                .OrderBy(d => d.DisputeOpenedAt)
                .Take(Math.Max(1, options.BatchSize))
                .Select(d => new { d.AuctionId, d.DisputeOpenedAt })
                .ToListAsync(cancellationToken);

            if (due.Count == 0)
            {
                return;
            }

            var auctionIds = due.Select(d => d.AuctionId).ToList();
            var sellers = await db.Auctions
                .AsNoTracking()
                .Where(a => auctionIds.Contains(a.Id) && !a.IsDeleted)
                .Select(a => new { a.Id, a.SellerId })
                .ToListAsync(cancellationToken);

            var sellerByAuction = sellers.ToDictionary(s => s.Id, s => s.SellerId);
            var sent = 0;

            foreach (var item in due)
            {
                if (!item.DisputeOpenedAt.HasValue)
                {
                    continue;
                }
                if (!sellerByAuction.TryGetValue(item.AuctionId, out var sellerId) || sellerId == Guid.Empty)
                {
                    continue;
                }

                var elapsed = now - item.DisputeOpenedAt.Value;
                // Mốc giờ thứ 0, 1, 2... kể từ lúc khiếu nại được mở → mỗi giờ đúng 1 thông báo.
                var hourIndex = Math.Max(0, (int)Math.Floor(elapsed.TotalHours));
                var hoursLeft = Math.Max(1, (int)Math.Ceiling(SubmitSellerAppealCommandHandler.AppealWindowHours - elapsed.TotalHours));
                var shortId = item.AuctionId.ToString()[..8].ToUpperInvariant();

                try
                {
                    await notifications.PublishAsync(
                        sellerId,
                        NotificationType.DisputeStatusChanged,
                        "Nhắc gửi bằng chứng kháng cáo",
                        $"Người mua đã khiếu nại phiên #{shortId}. Bạn còn khoảng {hoursLeft} giờ để gửi bằng chứng kháng cáo; "
                        + "quá hạn, quyền quyết định hoàn toàn thuộc về Ban quản trị.",
                        "Auction",
                        item.AuctionId,
                        NotificationChannel.InApp,
                        $"SellerAppealReminder:{item.AuctionId}:{hourIndex}",
                        cancellationToken);

                    sent++;
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Không gửi được nhắc kháng cáo cho phiên {AuctionId}, người bán {SellerId}.",
                        item.AuctionId, sellerId);
                }
            }

            if (sent > 0)
            {
                _logger.LogInformation(
                    "Nhắc kháng cáo: {Sent} thông báo cho {Auctions} phiên đang chờ bằng chứng người bán.",
                    sent, due.Count);
            }
        }
        catch (OperationCanceledException)
        {
            // App đang tắt
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lỗi trong lượt chạy của job nhắc người bán gửi bằng chứng kháng cáo.");
        }
    }
}
