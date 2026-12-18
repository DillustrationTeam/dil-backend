using ArtCommission.Application.Auction.Common;
using ArtCommission.Application.Auction.DTOs;
using ArtCommission.Application.Common.Interfaces;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.API.Hubs;

public sealed class AuctionRealtimePublisher : IAuctionRealtimePublisher
{
    private readonly IHubContext<AuctionHub> _hub;
    private readonly IHubContext<NotificationHub> _notificationHub;
    private readonly IApplicationDbContext _db;
    private readonly ILogger<AuctionRealtimePublisher> _logger;

    public AuctionRealtimePublisher(
        IHubContext<AuctionHub> hub,
        IHubContext<NotificationHub> notificationHub,
        IApplicationDbContext db,
        ILogger<AuctionRealtimePublisher> logger)
    {
        _hub = hub;
        _notificationHub = notificationHub;
        _db = db;
        _logger = logger;
    }

    public Task PublishBidPlacedAsync(
        Guid auctionId,
        PlaceBidResultDto bid,
        decimal currentPrice,
        decimal minimumNextBid,
        DateTimeOffset endAt,
        CancellationToken cancellationToken,
        string? auctionStatus = null,
        Guid? leadingBidderId = null) =>
        _hub.Clients.Group(AuctionHub.GroupName(auctionId)).SendAsync("BidPlaced", new
        {
            auctionId,
            bid = bid.Bid,
            currentPrice,
            minimumNextBid,
            endAt,
            // Trạng thái thật của phiên (có thể đã chốt nếu lượt này chạm giá mua ngay),
            // thay vì hard-code "Active" như trước.
            auctionStatus = auctionStatus ?? "Active",
            // Người đang dẫn đầu có thể khác người gửi lệnh khi auto-bid nâng giá thay họ.
            leadingBidderId
        }, cancellationToken);

    public Task PublishAuctionExtendedAsync(Guid auctionId, Guid bidId, DateTimeOffset oldEndAt, DateTimeOffset newEndAt, CancellationToken cancellationToken) =>
        _hub.Clients.Group(AuctionHub.GroupName(auctionId)).SendAsync("AuctionExtended", new
        {
            auctionId,
            bidId,
            oldEndAt,
            endAt = newEndAt
        }, cancellationToken);

    public Task PublishAuctionStatusChangedAsync(Guid auctionId, string status, decimal currentPrice, DateTimeOffset endAt, CancellationToken cancellationToken) =>
        _hub.Clients.Group(AuctionHub.GroupName(auctionId)).SendAsync("AuctionStatusChanged", new
        {
            auctionId,
            status,
            currentPrice,
            endAt
        }, cancellationToken);

    public async Task PublishDeliveryUpdatedAsync(Guid auctionId, AuctionDeliveryDto? delivery, CancellationToken cancellationToken)
    {
        try
        {
            var parties = await _db.Auctions
                .AsNoTracking()
                .Where(a => a.Id == auctionId)
                .Select(a => new { a.SellerId, a.WinnerId, a.Status })
                .FirstOrDefaultAsync(cancellationToken);

            if (parties is null)
            {
                return;
            }

            // Group phiên chỉ nhận TÍN HIỆU (không kèm delivery): ai đăng nhập cũng JoinAuction
            // được group của phiên chưa huỷ, nên gửi kèm delivery ở đây là lộ địa chỉ nhận / số
            // điện thoại / tên người nhận cho người không liên quan. Client refetch qua API có
            // phân quyền (GetAuctionById chỉ trả delivery cho bên liên quan).
            await _hub.Clients.Group(AuctionHub.GroupName(auctionId))
                .SendAsync("DeliveryUpdated", new
                {
                    auctionId,
                    auctionStatus = parties.Status.ToString()
                }, cancellationToken);

            // Group user của riêng người bán + người thắng: màn danh sách giao nhận
            // (/my-auctions/deliveries) không join group phiên nên cần đường riêng, và đây là
            // kênh đóng — payload đầy đủ chỉ đi cho đúng hai người liên quan.
            var userIds = new[] { parties.SellerId, parties.WinnerId ?? Guid.Empty }
                .Where(id => id != Guid.Empty)
                .Distinct()
                .ToArray();

            foreach (var userId in userIds)
            {
                await _notificationHub.Clients.Group(NotificationHub.UserGroup(userId))
                    .SendAsync("DeliveryUpdated", new
                    {
                        auctionId,
                        auctionStatus = parties.Status.ToString(),
                        delivery
                    }, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            // Người dùng offline / hub chưa sẵn sàng không được làm hỏng nghiệp vụ giao nhận.
            _logger.LogWarning(ex, "Không đẩy được sự kiện DeliveryUpdated cho phiên {AuctionId}", auctionId);
        }
    }
}
