using ArtCommission.Domain.Entities.Auction;
using ArtCommission.Domain.Enums;

namespace ArtCommission.Application.Auction.DTOs;

// =====================================================================
// Auction (UC32–UC35)
// =====================================================================

/// <summary>Tóm tắt tranh gắn trong phiên — chỉ trường cần cho danh sách/chi tiết.</summary>
public sealed record AuctionArtworkDto(
    Guid ArtworkId,
    string ArtworkTitle,
    string? ThumbnailUrl,
    string? ImageUrl,
    string? Style,
    DateTimeOffset? CreatedAt = null,
    string? Resolution = null,
    long? FileSizeBytes = null,
    string? FileFormat = null,
    int DeliverableCount = 0,
    bool HasMasterFilePack = false
);

public sealed record AuctionSellerDto(
    Guid UserId,
    string? FullName,
    /// <summary>Mã hồ sơ Creator — dùng để mở trang profile công khai. Null nếu người bán chưa có hồ sơ.</summary>
    Guid? CreatorProfileId = null
);

public sealed record AuctionParticipantDto(
    Guid UserId,
    string? FullName,
    string Role,
    decimal? HighestBid,
    int BidCount
);

/// <summary>Phiên đấu giá trả về sau khi tạo/sửa — khớp hợp đồng POST /auctions.</summary>
public sealed record AuctionDto(
    Guid AuctionId,
    Guid ArtworkId,
    Guid SellerId,
    string AuctionType,
    decimal StartPrice,
    decimal BidStep,
    decimal? BuyNowPrice,
    decimal CurrentPrice,
    int BidCount,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string AuctionStatus,
    Guid? WinnerId,
    decimal? FinalPrice,
    DateTimeOffset? SettledAt,
    DateTimeOffset? PaymentDeadline,
    string? CancelReason,
    /// <summary>Tên file gốc bàn giao cho winner. Null khi người gọi không đủ quyền xem.</summary>
    string? OriginalFileUrl,
    bool HasPhysicalCopy = false,
    string? PhysicalDescription = null,
    bool? RequiresPhysicalDelivery = null,
    DateTimeOffset? PhysicalChoiceDeadline = null
);

/// <summary>Một dòng trong danh sách chợ đấu giá (GET /auctions).</summary>
public sealed record AuctionListItemDto(
    Guid AuctionId,
    AuctionArtworkDto? Artwork,
    decimal CurrentPrice,
    int BidCount,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string AuctionStatus,
    int WatchCount,
    bool HasPhysicalCopy = false,
    string? PhysicalDescription = null,
    /// <summary>Giá chốt cuối cùng — null khi phiên chưa settle.</summary>
    decimal? FinalPrice = null
);

/// <summary>Chi tiết phiên kèm lịch sử bid gần nhất (GET /auctions/{id}).</summary>
public sealed record AuctionDetailDto(
    Guid AuctionId,
    AuctionArtworkDto? Artwork,
    AuctionSellerDto? Seller,
    string AuctionType,
    decimal StartPrice,
    decimal? BuyNowPrice,
    decimal BidStep,
    decimal CurrentPrice,
    int BidCount,
    int WatchCount,
    Guid? WinnerId,
    DateTimeOffset StartAt,
    DateTimeOffset EndAt,
    string AuctionStatus,
    DateTimeOffset? PaymentDeadline,
    /// <summary>Người gọi hiện tại có đang theo dõi phiên không.</summary>
    bool IsWatching,
    /// <summary>Người dẫn đầu hiện tại.</summary>
    Guid? LeadingBidderId,
    IReadOnlyList<AuctionParticipantDto> Participants,
    bool HasPhysicalCopy = false,
    string? PhysicalDescription = null,
    bool? RequiresPhysicalDelivery = null,
    DateTimeOffset? PhysicalChoiceDeadline = null,
    AuctionDeliveryDto? Delivery = null,
    IReadOnlyList<AuctionReceiptDto>? Receipts = null,
    /// <summary>Giá chốt cuối cùng — null khi phiên chưa settle.</summary>
    decimal? FinalPrice = null,

    /// <summary>
    /// True khi kiểm duyệt đã XÁC NHẬN gian lận cho phiên: chặn nhận giá mới và hiện banner cho
    /// người xem. Chỉ nêu trạng thái, không lộ điểm hay tên dấu hiệu.
    /// </summary>
    bool BiddingBlocked = false,

    string? BiddingBlockedReason = null,
    /// <summary>
    /// Current step of the seller on the delivery-dispute penalty ladder (0 = no penalty).
    /// Highest step among penalties that were not revoked, so the ladder keeps accumulating
    /// until step 5. The seller form shows the ladder and marks this step.
    /// </summary>
    int SellerPenaltyLevel = 0,
    /// <summary>
    /// Giá trần đặt giá tự động của CHÍNH người đang xem (null nếu chưa đăng ký).
    /// Trước đây FE giữ giá trị này trong RAM nên F5 là mất banner "Auto-bid đang hoạt động"
    /// dù backend vẫn đang tự nâng giá theo trần đó.
    /// </summary>
    decimal? MyAutoBidMax = null
);

/// <summary>Thông tin giao nhận tranh vật lý của phiên.</summary>
public sealed record AuctionDeliveryDto(
    Guid Id,
    Guid AuctionId,
    Guid RecipientId,
    string RecipientName,
    string RecipientPhone,
    string ShippingAddress,
    string? NoteToSeller,
    string? CarrierName,
    string? TrackingCode,
    string? TrackingUrl,
    string? ShippingReceiptUrl,
    string? PackageImageUrl,
    string? DeliveryReceiptUrl,
    string Status,
    DateTimeOffset? ShippedAt,
    DateTimeOffset? DeliveredAt,
    DateTimeOffset? ConfirmedAt,
    string? DisputeReason,
    string? DisputeEvidenceUrl,
    /// <summary>
    /// Mốc hệ thống tự động xác nhận đã nhận hàng (shippedAt + 48h). Null khi chưa gửi hàng
    /// hoặc đơn đã kết thúc. Người mua không bấm xác nhận thì mốc này sẽ tự hoàn tất đơn.
    /// </summary>
    DateTimeOffset? AutoConfirmAt = null,
    /// <summary>Khiếu nại được gửi sau khi ký quỹ đã giải ngân (không còn quỹ để đóng băng/hoàn).</summary>
    bool IsPostPayoutDispute = false,
    /// <summary>Kết quả phân xử: release | refund | paid-out. Null khi chưa xử lý.</summary>
    string? DisputeResolution = null,
    DateTimeOffset? DisputeResolvedAt = null,
    string? DisputeResolvedNote = null,
    /// <summary>Thời điểm người mua mở khiếu nại — hạn 24 giờ để người bán gửi bằng chứng kháng cáo.</summary>
    DateTimeOffset? DisputeOpenedAt = null,
    /// <summary>Danh sách ảnh bằng chứng khiếu nại (tối đa 5). Luôn gồm cả ảnh cũ trong DisputeEvidenceUrl.</summary>
    IReadOnlyList<string>? DisputeImageUrls = null,
    /// <summary>Video bằng chứng khiếu nại (tối đa 1).</summary>
    string? DisputeVideoUrl = null,
    /// <summary>Người mua được phép đánh giá người bán cho phiên này.</summary>
    bool CanRateSeller = false,
    /// <summary>Người mua đã đánh giá người bán cho phiên này rồi.</summary>
    bool HasRatedSeller = false,
    /// <summary>
    /// Người bán báo bưu phẩm đã đến nơi (chỉ để đối soát, không giải ngân, không đổi trạng thái).
    /// </summary>
    DateTimeOffset? SellerReportedDeliveredAt = null,
    /// <summary>Ảnh bưu kiện đã đến nơi — bắt buộc khi người bán không khai link tra cứu hành trình.</summary>
    string? ArrivalProofUrl = null,
    /// <summary>Lý do người bán kháng cáo quyết định phân xử (null nếu chưa kháng cáo).</summary>
    string? SellerAppealReason = null,
    /// <summary>Ảnh bằng chứng người bán gửi kèm kháng cáo (tối đa 5).</summary>
    IReadOnlyList<string>? SellerAppealImageUrls = null,
    /// <summary>Video bằng chứng kháng cáo (tối đa 1).</summary>
    string? SellerAppealVideoUrl = null,
    DateTimeOffset? SellerAppealAt = null,
    /// <summary>Pending | Accepted | Rejected. Null = chưa kháng cáo.</summary>
    string? SellerAppealStatus = null,
    DateTimeOffset? SellerAppealResolvedAt = null,
    string? SellerAppealResolvedNote = null
);

/// <summary>Dữ liệu tóm tắt cho màn hình Quản lý giao nhận tranh vật lý (User & Admin).</summary>
public sealed record PhysicalDeliveryListItemDto(
    Guid AuctionId,
    Guid ArtworkId,
    string ArtworkTitle,
    string? ArtworkImageUrl,
    string? ArtworkStyle,
    Guid SellerId,
    string SellerName,
    Guid? WinnerId,
    string? WinnerName,
    string AuctionStatus,
    decimal CurrentPrice,
    decimal? FinalPrice,
    bool HasPhysicalCopy,
    string? PhysicalDescription,
    DateTimeOffset? PhysicalChoiceDeadline,
    bool? RequiresPhysicalDelivery,
    AuctionDeliveryDto? Delivery,
    string EscrowStatus,
    /// <summary>Hồ sơ nghệ sĩ của người bán — dùng cho form đánh giá người bán sau khiếu nại.</summary>
    Guid? SellerCreatorProfileId = null
);

/// <summary>Biên lai liên quan đến giao dịch đấu giá (Ký quỹ, Vận chuyển, Quyết toán, Giao hàng).</summary>
public sealed record AuctionReceiptDto(
    string ReceiptType,
    string ReceiptNumber,
    DateTimeOffset IssuedAt,
    decimal Amount,
    decimal? FeeAmount,
    decimal? NetAmount,
    string Title,
    string? ProofImageUrl,
    string? Description,
    Guid? PayerId,
    Guid? PayeeId
);

/// <summary>
/// Người đặt giá, trả dạng object lồng theo đặc tả `bidder: { userId, fullName }`.
/// </summary>
public sealed record BidderDto(
    Guid UserId,
    string? FullName,
    string? AvatarUrl = null
);

public sealed record BidDto(
    Guid BidId,
    Guid AuctionId,
    /// <summary>Giữ lại ID phẳng để tương thích; object `bidder` mới là dạng đặc tả yêu cầu.</summary>
    Guid BidderId,
    string? BidderFullName,
    /// <summary>Dạng lồng mà đặc tả API ghi: <c>bidder: { userId, fullName }</c>.</summary>
    BidderDto? Bidder,
    decimal Amount,
    decimal HoldAmount,
    string BidStatus,
    string HoldStatus,
    DateTimeOffset PlacedAt
);

/// <summary>
/// Số dư ví trả kèm sau một thao tác tiền, để FE cập nhật ngay không phải gọi thêm.
/// Tách thành object riêng vì đặc tả API ghi rõ `wallet: { balance, lockedBalance }` —
/// trả phẳng hai trường ở cấp ngoài sẽ lệch hợp đồng mà FE đang đọc.
/// </summary>
public sealed record WalletSnapshotDto(
    decimal Balance,
    decimal LockedBalance
);

/// <summary>
/// Kết quả đặt giá — trả kèm số dư ví.
/// <paramref name="Bid"/> null khi chỉ đăng ký auto-bid (chưa tạo lượt đặt giá nào),
/// lúc đó <paramref name="AutoBidMax"/> là trần vừa đăng ký/cập nhật.
/// </summary>
public sealed record PlaceBidResultDto(
    BidDto? Bid,
    WalletSnapshotDto Wallet,
    decimal? AutoBidMax = null
);

/// <summary>Trạng thái mới nhất khi bid thua một thao tác cạnh tranh.</summary>
public sealed record AuctionBidConflictDto(
    decimal CurrentPrice,
    decimal MinimumNextBid,
    DateTimeOffset EndAt,
    string AuctionStatus
);

/// <summary>Kết quả theo dõi / bỏ theo dõi.</summary>
public sealed record AuctionWatchDto(
    Guid? AuctionWatchId,
    Guid AuctionId,
    Guid UserId,
    bool IsWatching
);

/// <summary>Kết quả chốt phiên (POST /auctions/{id}/settle).</summary>
public sealed record AuctionSettlementDto(
    Guid AuctionId,
    Guid? WinnerId,
    decimal FinalPrice,
    DateTimeOffset SettledAt,
    Guid? ArtworkOwnershipId,
    Guid? EscrowTransactionId
);

/// <summary>Trạng thái thanh toán của winner (GET /auctions/{id}/settlement).</summary>
public sealed record AuctionSettlementStatusDto(
    Guid AuctionId,
    Guid? WinnerId,
    decimal FinalPrice,
    DateTimeOffset? SettledAt,
    string? PaymentOrderStatus,
    Guid? ArtworkOwnershipId,
    DateTimeOffset? PaymentDeadline,
    decimal? EscrowHeldAmount
);

/// <summary>Link tải file gốc có hạn (POST /auctions/{id}/settlement/download-url).</summary>
public sealed record DeliverableDownloadDto(
    string DownloadUrl,
    DateTimeOffset ExpiresAt,
    string FileName,
    string? MimeType = null,
    long? FileSizeBytes = null,
    string? CertificateNumber = null,
    string? LicenseType = null,
    string? ArtworkImageUrl = null,
    string? ArtworkImageDownloadUrl = null,
    string? ArtworkTitle = null,
    bool HasMasterPack = false
);

/// <summary>Kết quả xử lý winner quá hạn thanh toán.</summary>
public sealed record AuctionExpireResultDto(
    Guid AuctionId,
    Guid? ExpiredBidId,
    decimal ReleasedHoldAmount,
    Guid? NextBidderId
);

public sealed record BuyNowResultDto(
    AuctionDto Auction,
    Guid? PaymentOrderId,
    DateTimeOffset? PaymentDeadline
);

/// <summary>
/// Chứng nhận quyền sở hữu số cho tác phẩm thắng đấu giá.
/// </summary>
public sealed record AuctionCertificateDto(
    string CertificateNumber,
    Guid AuctionId,
    Guid ArtworkId,
    string ArtworkTitle,
    string? ArtworkImageUrl,
    string? Style,
    Guid CreatorId,
    string? CreatorName,
    Guid OwnerId,
    string? OwnerName,
    decimal FinalPrice,
    DateTimeOffset IssuedAt,
    string VerificationCode,
    string DigitalSignature,
    string LicenseType
);

// =====================================================================
// Workroom Chat (UC43)
// =====================================================================

public sealed record ChatAttachmentDto(
    Guid MessageAttachmentId,
    Guid MessageId,
    string FileUrl,
    string? FileName,
    string MimeType,
    long FileSize
);

public sealed record ChatMessageDto(
    Guid MessageId,
    Guid? RoomId,
    Guid SenderId,
    string? SenderFullName,
    string Body,
    string? TranslatedBody,
    string? SourceLang,
    string? TargetLang,
    string TranslationStatus,
    string MessageType,
    DateTimeOffset SentAt,
    bool IsRead,
    IReadOnlyList<ChatAttachmentDto> Attachments
);

public sealed record ChatRoomMemberDto(
    Guid UserId,
    string? FullName,
    string MemberRole,
    DateTimeOffset? LastReadAt
);

/// <summary>
/// Phòng chat trả về cho FE (UC43).
/// </summary>
/// <param name="CommissionId">
/// Commission gắn với phòng (null với phòng đấu giá / phòng hỗ trợ).
/// FE dùng để gọi /commissions/{id}/deadline-risks cho widget tiến độ (UC46)
/// mà không phải đoán từ tiêu đề phòng.
/// </param>
public sealed record ChatRoomDto(
    Guid RoomId,
    string ChatRoomType,
    string ChatRoomTitle,
    Guid? CommissionId,
    DateTimeOffset? LastMessageAt,
    bool IsLocked,
    IReadOnlyList<ChatRoomMemberDto> Members,
    Guid? ArtTradeId = null
);

public sealed record ChatReadReceiptDto(
    Guid RoomId,
    DateTimeOffset LastReadAt
);

public sealed record TranslationResultDto(
    Guid MessageId,
    string TranslatedBody,
    string? SourceLang,
    string TargetLang
);

// =====================================================================
// AI Assistant (UC44 / UC46)
// =====================================================================

public sealed record AiConversationDto(
    Guid AiConversationId,
    string Topic,
    string ContextType,
    Guid? ContextId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? LastMessageAt,
    int MessageCount
);

public sealed record AiMessageDto(
    Guid AiMessageId,
    Guid ConversationId,
    string Role,
    string Content,
    int? TokenCount,
    bool? Helpful,
    string? Note,
    string? ModelVersion,
    DateTimeOffset CreatedAt
);

public sealed record SendAiMessageResultDto(
    AiMessageDto UserMessage,
    AiMessageDto AssistantMessage
);

public sealed record AiFeedbackDto(
    Guid AiMessageId,
    bool Helpful,
    string? Note
);

public sealed record DeadlineReminderDto(
    Guid DeadlineReminderId,
    Guid CommissionId,
    Guid? MilestoneId,
    DateTimeOffset RemindAt,
    string Channel,
    DateTimeOffset? SentAt,
    decimal RiskScore,
    bool IsManual
);

public sealed record DeadlineRiskDto(
    Guid CommissionId,
    decimal RiskScore,
    string RiskLevel,
    DateTimeOffset? Deadline,
    int CurrentStage,
    DateTimeOffset? PredictedAt,
    DateTimeOffset? NextRemindAt,
    string? ModelVersion,
    IReadOnlyList<DeadlineReminderDto> Reminders
);

public sealed record ReminderSettingDto(
    bool EmailEnabled,
    bool PushEnabled,
    int LeadHours
);

// =====================================================================
// Creator Revenue Analytics (UC51)
// =====================================================================

public sealed record RevenueSummaryDto(
    decimal GrossAmount,
    decimal FeeAmount,
    decimal NetAmount,
    int CompletedOrderCount,
    decimal AverageOrderValue,
    /// <summary>
    /// Trong <paramref name="FeeAmount"/>, bao nhiêu là PHỤ PHÍ do vi phạm giao hàng
    /// (thang phạt 5 mức). Tách ra để người bán hiểu vì sao phí bị trừ nhiều hơn mức 5–15%.
    /// </summary>
    decimal PenaltyFeeAmount = 0m,
    /// <summary>
    /// Tiền người bán ĐANG được sàn giữ trong ký quỹ (chờ giao hàng / đang khiếu nại).
    /// Đây KHÔNG phải doanh thu — chỉ để người bán biết tiền của mình đang ở đâu.
    /// </summary>
    decimal EscrowHeldAmount = 0m,
    /// <summary>Phần ký quỹ đang bị đóng băng do khiếu nại (nằm trong <paramref name="EscrowHeldAmount"/>).</summary>
    decimal EscrowDisputedAmount = 0m
);

public sealed record RevenueTimeseriesPointDto(
    string PeriodLabel,
    decimal GrossAmount,
    decimal FeeAmount,
    decimal NetAmount
);

public sealed record RevenueBreakdownItemDto(
    string Key,
    string Label,
    decimal GrossAmount,
    decimal FeeAmount,
    decimal NetAmount,
    int OrderCount
);

public sealed record RevenueSnapshotDto(
    Guid RevenueSnapshotId,
    string Scope,
    DateOnly SnapshotDate,
    decimal GrossAmount,
    decimal FeeAmount,
    decimal NetAmount,
    int CompletedOrderCount,
    DateTimeOffset? RebuiltAt,
    int RebuildCount,
    /// <summary>Phần doanh thu gộp đến từ đơn đặt vẽ trong kỳ (đã lưu sẵn ở bảng snapshot).</summary>
    decimal CommissionGrossAmount = 0m,
    /// <summary>Phần doanh thu gộp đến từ phiên đấu giá trong kỳ.</summary>
    decimal AuctionGrossAmount = 0m
);

// =====================================================================
// Provenance, Collection & Commercial Rights (VIP Winner Perks)
// =====================================================================

public sealed record MyCollectionItemDto(
    Guid ArtworkId,
    string Title,
    string? ThumbnailUrl,
    string ImageUrl,
    string? Style,
    Guid CreatorId,
    string CreatorName,
    DateTimeOffset AcquiredAt,
    Guid? AuctionId,
    decimal? FinalPrice,
    string? CertificateNumber,
    bool HasMasterFile,
    string ExclusiveBadge = "Exclusive Owner"
);

public sealed record ArtworkProvenanceHistoryItemDto(
    Guid OwnerId,
    string OwnerName,
    DateTimeOffset AcquiredAt,
    DateTimeOffset? ReleasedAt,
    string TransferReason,
    Guid? AuctionId,
    decimal? Price,
    bool IsCurrent
);

public sealed record ArtworkProvenanceDto(
    Guid ArtworkId,
    string ArtworkTitle,
    string? ImageUrl,
    Guid CreatorId,
    string CreatorName,
    DateTimeOffset CreatedAt,
    Guid? CurrentOwnerId,
    string? CurrentOwnerName,
    bool IsCurrentOwnerCollector,
    string ExclusiveBadge,
    IReadOnlyList<ArtworkProvenanceHistoryItemDto> History
);

public sealed record CommercialRightsDeedDto(
    Guid AuctionId,
    Guid ArtworkId,
    string ArtworkTitle,
    string? ArtworkImageUrl,
    string CertificateNumber,
    string VerificationCode,
    string DigitalSignature,
    Guid CreatorId,
    string CreatorName,
    Guid OwnerId,
    string OwnerName,
    decimal FinalPrice,
    DateTimeOffset SettledAt,
    string ScopeOfRights,
    bool CommercialExploitationAllowed,
    bool VtuberAndGameDevAllowed,
    bool ResellAllowed,
    bool MoralRightsRetainedByArtist,
    string TermsAndConditions
);


// =====================================================================
// Seller penalty ladder — màn quản trị (xem + thu hồi)
// =====================================================================

/// <summary>Một án phạt giao hàng nhìn từ phía Ban quản trị.</summary>
public sealed record AuctionPenaltyAdminDto(
    Guid PenaltyId,
    Guid SellerId,
    string? SellerName,
    string? SellerEmail,
    int StrikeLevel,
    string Status,
    decimal? SurchargePercent,
    int SessionsTotal,
    int SessionsUsed,
    DateTimeOffset? BanUntil,
    bool EscrowReleasedAtStrike,
    Guid SourceAuctionId,
    Guid? SourceDeliveryId,
    string? Reason,
    DateTimeOffset? RevokedAt,
    string? RevokedByAdminName,
    string? RevokeReason,
    DateTimeOffset CreatedAt
);

/// <summary>Kết quả thu hồi án phạt.</summary>
public sealed record AuctionPenaltyRevokeResultDto(
    Guid PenaltyId,
    Guid SellerId,
    int StrikeLevel,
    string Status,
    DateTimeOffset RevokedAt,
    string? RevokeReason
);

// =====================================================================
// Seller penalty ladder — màn của CHÍNH người bán ("Tôi bị báo cáo")
// =====================================================================

/// <summary>
/// Một lần bị báo cáo / bị phạt nhìn từ phía người bán: đủ ngữ cảnh để họ hiểu
/// "vì sao tôi bị phạt" mà không cần hỏi lại Ban quản trị.
/// </summary>
public sealed record MyAuctionPenaltyDto(
    Guid PenaltyId,
    int StrikeLevel,
    string Status,
    decimal? SurchargePercent,
    int SessionsTotal,
    int SessionsUsed,
    DateTimeOffset? BanUntil,
    bool EscrowReleasedAtStrike,
    /// <summary>Kết luận của Ban quản trị cho án phạt này (câu chữ đọc được).</summary>
    string? Reason,
    /// <summary>Lý do người mua nêu khi gửi khiếu nại.</summary>
    string? BuyerComplaint,
    /// <summary>Ghi chú phân xử của Ban quản trị (nếu có).</summary>
    string? AdminNote,
    /// <summary>refund = người mua được hoàn tiền; paid-out = tiền đã về ví người bán; null = chưa chốt.</summary>
    string? DisputeResolution,
    int EvidenceImageCount,
    bool HasEvidenceVideo,
    Guid SourceAuctionId,
    Guid? SourceDeliveryId,
    string? ArtworkTitle,
    string? ArtworkThumbnailUrl,
    DateTimeOffset? RevokedAt,
    string? RevokeReason,
    DateTimeOffset CreatedAt
);

/// <summary>
/// Tổng hợp tình trạng bán của người bán: mức phạt đang đứng, phụ phí đang áp,
/// số phiên còn bị trừ và thời hạn bị khoá bán.
/// </summary>
public sealed record MyPenaltySummaryDto(
    int CurrentLevel,
    decimal ActiveSurchargePercent,
    int SurchargeSessionsRemaining,
    DateTimeOffset? BannedUntil,
    /// <summary>Án đang phải chịu ngay lúc này (còn phụ phí hoặc còn khoá bán).</summary>
    int ActivePenaltyCount,
    /// <summary>Án đã trừ hết số phiên phụ phí — không còn hiệu lực nhưng không bị thu hồi.</summary>
    int ConsumedPenaltyCount,
    int RevokedPenaltyCount
);
