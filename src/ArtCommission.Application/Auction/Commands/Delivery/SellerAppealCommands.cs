using System.Text.Json;
using ArtCommission.Application.Auction.Common;
using ArtCommission.Application.Auction.DTOs;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Notifications.Common;
using ArtCommission.Domain.Entities.Auction;
using ArtCommission.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

// Alias tránh trùng tên với MediatR
using INotificationPublisher = ArtCommission.Application.Notifications.Common.INotificationPublisher;

namespace ArtCommission.Application.Auction.Commands.Delivery;

// =====================================================================
// 1. Người bán kháng cáo quyết định phân xử khiếu nại giao nhận
// =====================================================================

/// <summary>
/// Người bán gửi bằng chứng kháng cáo khiếu nại giao nhận của phiên mình bán,
/// kèm bằng chứng (tối đa 5 ảnh + 1 video).
///
/// LUẬT:
///   - Chỉ NGƯỜI BÁN của phiên (Auction.SellerId == người gọi) mới được kháng cáo.
///   - Khiếu nại phải đang MỞ (DeliveryStatus.Disputed, chưa có DisputeResolvedAt) —
///     người bán gửi bằng chứng TRONG lúc chờ phân xử, không phải sau khi Admin đã quyết.
///   - Trong hạn 24 giờ kể từ DisputeOpenedAt; quá hạn thì Admin toàn quyền quyết định.
///   - Mỗi đơn giao nhận chỉ được kháng cáo MỘT lần (SellerAppealStatus != null ⇒ chặn).
/// </summary>
public sealed record SubmitSellerAppealCommand(
    Guid UserId,
    Guid AuctionId,
    string Reason,
    IReadOnlyList<string>? ImageUrls = null,
    string? VideoUrl = null
) : IRequest<(bool Success, AuctionDeliveryDto? Data, string[] Errors)>;

public sealed class SubmitSellerAppealCommandHandler
    : IRequestHandler<SubmitSellerAppealCommand, (bool, AuctionDeliveryDto?, string[])>
{
    public const string PendingStatus = "Pending";
    public const string AcceptedStatus = "Accepted";
    public const string RejectedStatus = "Rejected";

    /// <summary>Hạn người bán được gửi bằng chứng kháng cáo, tính từ lúc người mua mở khiếu nại.</summary>
    public const int AppealWindowHours = 24;

    private const int MinReasonLength = 10;
    private const int MaxReasonLength = 1000;

    private readonly IApplicationDbContext _db;
    private readonly INotificationPublisher _notifications;
    private readonly ILogger<SubmitSellerAppealCommandHandler> _logger;

    public SubmitSellerAppealCommandHandler(
        IApplicationDbContext db,
        INotificationPublisher notifications,
        ILogger<SubmitSellerAppealCommandHandler> logger)
    {
        _db = db;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<(bool, AuctionDeliveryDto?, string[])> Handle(
        SubmitSellerAppealCommand request,
        CancellationToken cancellationToken)
    {
        var reason = (request.Reason ?? string.Empty).Trim();
        if (reason.Length < MinReasonLength)
        {
            return (false, null, [$"Lý do kháng cáo phải có ít nhất {MinReasonLength} ký tự."]);
        }
        if (reason.Length > MaxReasonLength)
        {
            return (false, null, [$"Lý do kháng cáo tối đa {MaxReasonLength} ký tự."]);
        }

        var auction = await _db.Auctions
            .FirstOrDefaultAsync(a => a.Id == request.AuctionId && !a.IsDeleted, cancellationToken);
        if (auction is null)
        {
            return (false, null, ["Không tìm thấy phiên đấu giá."]);
        }
        if (auction.SellerId != request.UserId)
        {
            return (false, null, ["Chỉ người bán của phiên mới có quyền gửi kháng cáo."]);
        }

        var delivery = await _db.Set<AuctionDelivery>()
            .FirstOrDefaultAsync(d => d.AuctionId == auction.Id && !d.IsDeleted, cancellationToken);
        if (delivery is null)
        {
            return (false, null, ["Không tìm thấy thông tin giao nhận của phiên."]);
        }
        // Khiếu nại phải đang mở: người bán gửi bằng chứng trong lúc chờ phân xử.
        // Admin đã ra quyết định (DisputeResolvedAt != null) thì hồ sơ khép lại.
        if (delivery.DisputeResolvedAt.HasValue || delivery.Status != DeliveryStatus.Disputed)
        {
            return (false, null, ["Phiên này không có khiếu nại nào đang mở nên không thể gửi bằng chứng kháng cáo."]);
        }
        if (!string.IsNullOrWhiteSpace(delivery.SellerAppealStatus))
        {
            return delivery.SellerAppealStatus == PendingStatus
                ? (false, null, ["Bạn đã gửi kháng cáo cho khiếu nại này và đang chờ Ban quản trị xử lý."])
                : (false, null, ["Kháng cáo của bạn cho khiếu nại này đã được Ban quản trị xử lý xong."]);
        }

        var now = DateTimeOffset.UtcNow;
        // Dữ liệu cũ chưa có DisputeOpenedAt: lấy UpdatedAt (được đặt đúng lúc mở khiếu nại) làm mốc.
        var openedAt = delivery.DisputeOpenedAt ?? delivery.UpdatedAt ?? now;
        delivery.DisputeOpenedAt ??= openedAt;
        if (now > openedAt.AddHours(AppealWindowHours))
        {
            return (false, null,
                [$"Đã quá {AppealWindowHours} giờ kể từ khi người mua khiếu nại — quyền quyết định hoàn toàn thuộc về Ban quản trị."]);
        }

        var images = (request.ImageUrls ?? Array.Empty<string>())
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Select(u => u.Trim())
            .Distinct()
            .ToList();
        if (images.Count > DisputeEvidenceLimits.MaxImages)
        {
            return (false, null, [$"Chỉ được đính kèm tối đa {DisputeEvidenceLimits.MaxImages} ảnh bằng chứng."]);
        }

        delivery.SellerAppealReason = reason;
        delivery.SellerAppealImageUrls = images.Count > 0 ? JsonSerializer.Serialize(images) : null;
        delivery.SellerAppealVideoUrl = string.IsNullOrWhiteSpace(request.VideoUrl)
            ? null
            : request.VideoUrl.Trim();
        delivery.SellerAppealAt = now;
        delivery.SellerAppealStatus = PendingStatus;
        delivery.SellerAppealResolvedAt = null;
        delivery.SellerAppealResolvedNote = null;
        delivery.SellerAppealResolvedBy = null;
        delivery.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            var shortId = auction.Id.ToString()[..8].ToUpperInvariant();
            await _notifications.PublishAsync(
                userId: request.UserId,
                notificationType: NotificationType.DisputeStatusChanged,
                title: "Đã ghi nhận bằng chứng kháng cáo của bạn",
                body: $"Bằng chứng kháng cáo của bạn cho phiên #{shortId} đã được gửi tới Ban quản trị để xem xét khi phân xử khiếu nại.",
                refType: "Auction",
                refId: auction.Id,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi gửi thông báo kháng cáo phiên {AuctionId}", auction.Id);
        }

        return (true, AuctionMapper.ToDeliveryDto(delivery), []);
    }
}

// =====================================================================
// 2. Admin xử lý kháng cáo của người bán
// =====================================================================

/// <summary>
/// Admin chấp nhận hoặc bác kháng cáo của người bán.
///
/// LUẬT:
///   - Chỉ xử lý khi kháng cáo đang Pending.
///   - <c>accept</c>: đánh dấu chấp nhận và THU HỒI án phạt gắn với phiên này (nếu còn hiệu lực) —
///     tiền/ký quỹ đã phân xử trước đó không tự hoàn tác.
///   - <c>reject</c>: giữ nguyên quyết định cũ.
///   - Ghi chú bắt buộc (≥ 10 ký tự) để lưu vết kiểm toán.
/// </summary>
public sealed record ResolveSellerAppealCommand(
    Guid AdminUserId,
    Guid AuctionId,
    string Decision,
    string Note
) : IRequest<(bool Success, AuctionDeliveryDto? Data, string[] Errors)>;

public sealed class ResolveSellerAppealCommandHandler
    : IRequestHandler<ResolveSellerAppealCommand, (bool, AuctionDeliveryDto?, string[])>
{
    private const string AcceptDecision = "accept";
    private const string RejectDecision = "reject";
    private const int MinNoteLength = 10;
    private const int MaxNoteLength = 500;

    private readonly IApplicationDbContext _db;
    private readonly INotificationPublisher _notifications;
    private readonly ILogger<ResolveSellerAppealCommandHandler> _logger;

    public ResolveSellerAppealCommandHandler(
        IApplicationDbContext db,
        INotificationPublisher notifications,
        ILogger<ResolveSellerAppealCommandHandler> logger)
    {
        _db = db;
        _notifications = notifications;
        _logger = logger;
    }

    public async Task<(bool, AuctionDeliveryDto?, string[])> Handle(
        ResolveSellerAppealCommand request,
        CancellationToken cancellationToken)
    {
        var decision = (request.Decision ?? string.Empty).Trim().ToLowerInvariant();
        if (decision is not (AcceptDecision or RejectDecision))
        {
            return (false, null, ["Quyết định không hợp lệ (hợp lệ: accept | reject)."]);
        }

        var note = (request.Note ?? string.Empty).Trim();
        if (note.Length < MinNoteLength)
        {
            return (false, null, [$"Ghi chú xử lý kháng cáo phải có ít nhất {MinNoteLength} ký tự."]);
        }
        if (note.Length > MaxNoteLength)
        {
            return (false, null, [$"Ghi chú xử lý kháng cáo tối đa {MaxNoteLength} ký tự."]);
        }

        var auction = await _db.Auctions
            .FirstOrDefaultAsync(a => a.Id == request.AuctionId && !a.IsDeleted, cancellationToken);
        if (auction is null)
        {
            return (false, null, ["Không tìm thấy phiên đấu giá."]);
        }

        var delivery = await _db.Set<AuctionDelivery>()
            .FirstOrDefaultAsync(d => d.AuctionId == auction.Id && !d.IsDeleted, cancellationToken);
        if (delivery is null)
        {
            return (false, null, ["Không tìm thấy thông tin giao nhận của phiên."]);
        }
        if (delivery.SellerAppealStatus != SubmitSellerAppealCommandHandler.PendingStatus)
        {
            return (false, null, ["Kháng cáo của phiên này không còn ở trạng thái chờ xử lý."]);
        }

        var now = DateTimeOffset.UtcNow;
        var accepted = decision == AcceptDecision;

        delivery.SellerAppealStatus = accepted
            ? SubmitSellerAppealCommandHandler.AcceptedStatus
            : SubmitSellerAppealCommandHandler.RejectedStatus;
        delivery.SellerAppealResolvedAt = now;
        delivery.SellerAppealResolvedNote = note;
        delivery.SellerAppealResolvedBy = request.AdminUserId;
        delivery.UpdatedAt = now;

        if (accepted)
        {
            // Chấp nhận kháng cáo ⇒ thu hồi án phạt của phiên này (nếu còn hiệu lực).
            var penalty = await _db.AuctionPenalties
                .FirstOrDefaultAsync(
                    p => p.SourceAuctionId == auction.Id
                         && p.Status == PenaltyStatus.Active
                         && !p.IsDeleted,
                    cancellationToken);
            if (penalty is not null)
            {
                penalty.Status = PenaltyStatus.Revoked;
                penalty.RevokedAt = now;
                penalty.RevokedByAdminId = request.AdminUserId;
                penalty.RevokeReason = note;
                penalty.UpdatedAt = now;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);

        try
        {
            var shortId = auction.Id.ToString()[..8].ToUpperInvariant();
            await _notifications.PublishAsync(
                userId: auction.SellerId,
                notificationType: NotificationType.DisputeStatusChanged,
                title: accepted ? "Kháng cáo được chấp nhận" : "Kháng cáo bị bác",
                body: accepted
                    ? $"Ban quản trị đã chấp nhận kháng cáo của bạn cho phiên #{shortId}. Án phạt liên quan (nếu có) đã được thu hồi. Ghi chú: {note}"
                    : $"Ban quản trị đã bác kháng cáo của bạn cho phiên #{shortId}. Ghi chú: {note}",
                refType: "Auction",
                refId: auction.Id,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Lỗi gửi thông báo xử lý kháng cáo phiên {AuctionId}", auction.Id);
        }

        return (true, AuctionMapper.ToDeliveryDto(delivery), []);
    }
}
