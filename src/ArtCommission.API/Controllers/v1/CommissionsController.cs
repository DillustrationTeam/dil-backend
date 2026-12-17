using ArtCommission.Application.Common.Interfaces;
using Microsoft.AspNetCore.SignalR;
using ArtCommission.API.Hubs;
using ArtCommission.Application.Auction.DTOs;
using ArtCommission.Domain.Enums;
using System.Security.Claims;
using ArtCommission.API.Common;
using ArtCommission.Application.Commission.DTOs;
using ArtCommission.Application.Commission.Interfaces;
using ArtCommission.Application.Dispute.CommissionDispute.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace ArtCommission.API.Controllers.v1;

[ApiController]
[Authorize]
[Route("api/v1/commissions")]
[ProducesResponseType(StatusCodes.Status400BadRequest)]
[ProducesResponseType(StatusCodes.Status401Unauthorized)]
[ProducesResponseType(StatusCodes.Status403Forbidden)]
[ProducesResponseType(StatusCodes.Status404NotFound)]
[ProducesResponseType(StatusCodes.Status409Conflict)]
[ProducesResponseType(StatusCodes.Status500InternalServerError)]
public class CommissionsController : ControllerBase
{
    private const long MaxWipFileSize = 25 * 1024 * 1024;
    private const long MaxFinalFileSize = 1024L * 1024 * 1024; // 1 GB
    private static readonly string[] WipContentTypes = ["image/jpeg", "image/png", "image/webp"];
    private readonly ICommissionService _commissionService;
    private readonly IHubContext<ChatHub> _chatHub;
    private readonly IFileStorageService _fileStorage;

    public CommissionsController(ICommissionService commissionService, IHubContext<ChatHub> chatHub, IFileStorageService fileStorage)
    {
        _commissionService = commissionService;
        _chatHub = chatHub;
        _fileStorage = fileStorage;
    }

    private Guid GetCurrentUserId()
    {
        var userIdStr = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (Guid.TryParse(userIdStr, out var id) && id != Guid.Empty) return id;
        throw new UnauthorizedAccessException("A valid user identity is required.");
    }

    /// <summary>
    /// POST /api/v1/commissions/attachments
    /// Upload ảnh / tài liệu tham khảo cho Yêu cầu Đặt vẽ (Reference Material)
    /// </summary>
    [HttpPost("attachments")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(10 * 1024 * 1024)]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> UploadReferenceAttachment(IFormFile? file, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        if (file is null || file.Length == 0 || file.Length > 10 * 1024 * 1024)
            return BadRequest(ApiErrors.Create(400, "Bad Request", "File tham khảo tối đa 10MB.", HttpContext.TraceIdentifier));

        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
        var allowedExts = new[] { ".jpg", ".jpeg", ".png", ".webp", ".gif", ".pdf" };
        if (!allowedExts.Contains(ext))
            return BadRequest(ApiErrors.Create(400, "Bad Request", "Chỉ hỗ trợ tệp định dạng JPG, PNG, WebP, GIF hoặc PDF.", HttpContext.TraceIdentifier));

        var uniqueName = $"{Guid.NewGuid():N}{ext}";
        await using var stream = file.OpenReadStream();
        var url = await _fileStorage.SaveAsync(stream, uniqueName, file.ContentType, $"commissions/references/{userId}", ct);

        var absoluteUrl = Uri.TryCreate(url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"
            ? url : $"{Request.Scheme}://{Request.Host}{url}";

        return Ok(new ApiResponse<object>(new { url = absoluteUrl, fileName = file.FileName, fileSize = file.Length }));
    }

    /// <summary>
    /// POST /api/v1/commissions
    /// Client tạo và gửi Yêu cầu Đặt vẽ (Brief) mới
    /// </summary>
    [HttpPost]
    [Authorize]
    public async Task<IActionResult> CreateCommission([FromBody] CreateCommissionRequest request, CancellationToken ct)
    {
        var clientId = GetCurrentUserId();
        if (request.CreatorId == Guid.Empty)
            throw new ArgumentException("CreatorId is required.");
        var result = await _commissionService.CreateCommissionAsync(request, clientId, ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// GET /api/v1/commissions
    /// Lấy danh sách các đơn Commission đặt vẽ
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetCommissions([FromQuery] string? status, [FromQuery] string? role, [FromQuery] int page = 1, [FromQuery] int pageSize = 10, CancellationToken ct = default)
    {
        if (page < 1 || pageSize < 1 || pageSize > 100)
            throw new ArgumentException("Page must be at least 1 and pageSize must be between 1 and 100.");
        if (role is not null && !string.Equals(role, "Client", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(role, "Creator", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Role must be Client or Creator.");
        var userId = GetCurrentUserId();
        var (items, totalItems) = await _commissionService.GetCommissionsAsync(status, role, userId, page, pageSize, ct);
        var meta = new { page, pageSize, totalItems, totalPages = (int)Math.Ceiling(totalItems / (double)pageSize) };
        return Ok(new ApiResponse<List<CommissionDto>>(items, meta));
    }

    /// <summary>
    /// GET /api/v1/commissions/{id}
    /// Xem chi tiết nội dung Commission Brief & Milestones
    /// </summary>
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetCommissionById(Guid id, CancellationToken ct)
    {
        var result = await _commissionService.GetCommissionByIdAsync(id, GetCurrentUserId(), ct);
        if (result == null) return NotFound(ApiErrors.Create(404, "Not Found", "Không tìm thấy đơn vẽ.", HttpContext.TraceIdentifier));
        return Ok(new ApiResponse<CommissionDetailDto>(result));
    }

    /// <summary>
    /// PATCH /api/v1/commissions/{id}/respond
    /// Creator tiếp nhận Yêu cầu Đặt vẽ (Accept/Reject/Negotiate)
    /// </summary>
    [HttpPatch("{id:guid}/respond")]
    [Authorize(Roles = "Creator")]
    public async Task<IActionResult> RespondCommission(Guid id, [FromBody] RespondCommissionRequest request, CancellationToken ct)
    {
        var creatorId = GetCurrentUserId();
        var result = await _commissionService.RespondCommissionAsync(id, request, creatorId, ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// Client chấp nhận hoặc từ chối đề xuất giá đang chờ từ Creator.
    /// </summary>
    [HttpPatch("{id:guid}/counteroffer")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> RespondToCounteroffer(Guid id, [FromBody] RespondToCounterofferRequest request, CancellationToken ct)
    {
        var result = await _commissionService.RespondToCounterofferAsync(id, request.Accept, GetCurrentUserId(), ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/escrow/deposit
    /// Client đặt cọc nạp tiền ký quỹ Escrow
    /// </summary>
    [HttpPost("{id:guid}/escrow/deposit")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> DepositEscrow(Guid id, [FromQuery] string paymentMethod = "Wallet", CancellationToken ct = default)
    {
        var clientId = GetCurrentUserId();
        var result = await _commissionService.DepositEscrowAsync(id, clientId, paymentMethod, ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// Ghi nhận người tham gia đã đồng ý phiên bản điều khoản Workroom hiện hành.
    /// </summary>
    [HttpPost("{id:guid}/workroom-terms/accept")]
    public async Task<IActionResult> AcceptWorkroomTerms(Guid id, CancellationToken ct)
    {
        var result = await _commissionService.AcceptWorkroomTermsAsync(id, GetCurrentUserId(), ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{commissionId}/milestones/{milestoneId}/submit
    /// Creator nộp sản phẩm bản phác thảo/lineart (WIP)
    /// </summary>
    [HttpPost("{commissionId:guid}/milestones/{milestoneId:guid}/submit")]
    [Authorize(Roles = "Creator")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxWipFileSize)]
    public async Task<IActionResult> SubmitMilestoneWip(
        Guid commissionId,
        Guid milestoneId,
        IFormFile file,
        [FromForm] string? creatorNote,
        CancellationToken ct)
    {
        ValidateUpload(file, MaxWipFileSize, WipContentTypes, "WIP");
        if (creatorNote?.Length > 2000) throw new ArgumentException("Creator note must be 2000 characters or fewer.");
        var creatorId = GetCurrentUserId();
        var stream = file?.OpenReadStream();
        var contentType = file?.ContentType;
        var result = await _commissionService.SubmitMilestoneWipAsync(commissionId, milestoneId, creatorNote, stream, contentType, creatorId, ct);
        return Ok(new ApiResponse<MilestoneDto>(result));
    }

    /// <summary>
    /// GET /api/v1/commissions/{commissionId}/milestones/{milestoneId}/preview
    /// Xem trước bản thảo (Watermarked) của cột mốc
    /// </summary>
    [HttpGet("{commissionId:guid}/milestones/{milestoneId:guid}/preview")]
    public async Task<IActionResult> GetMilestoneWipPreview(Guid commissionId, Guid milestoneId, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        var result = await _commissionService.GetMilestoneWipPreviewUrlAsync(commissionId, milestoneId, userId, ct);
        return Ok(new ApiResponse<object>(new { previewUrl = result }));
    }

    /// <summary>
    /// PATCH /api/v1/commissions/{commissionId}/milestones/{milestoneId}/approve
    /// Client phê duyệt cột mốc sản phẩm đã nộp & giải ngân
    /// </summary>
    [HttpPatch("{commissionId:guid}/milestones/{milestoneId:guid}/approve")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> ApproveMilestone(Guid commissionId, Guid milestoneId, CancellationToken ct)
    {
        var clientId = GetCurrentUserId();
        var result = await _commissionService.ApproveMilestoneAsync(commissionId, milestoneId, clientId, ct);
        return Ok(new ApiResponse<MilestoneDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{commissionId}/milestones/{milestoneId}/request-revision
    /// Client gửi yêu cầu sửa đổi (Revision) cho cột mốc tiến độ
    /// </summary>
    [HttpPost("{commissionId:guid}/milestones/{milestoneId:guid}/request-revision")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> RequestMilestoneRevision(Guid commissionId, Guid milestoneId, [FromBody] RequestRevisionRequest request, CancellationToken ct)
    {
        var clientId = GetCurrentUserId();
        var result = await _commissionService.RequestMilestoneRevisionAsync(commissionId, milestoneId, request, clientId, ct);
        return Ok(new ApiResponse<MilestoneDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/deliver
    /// Creator bàn giao sản phẩm gốc hoàn chỉnh file HD lên Cloud Storage
    /// </summary>
    [HttpPost("{id:guid}/deliver")]
    [Authorize(Roles = "Creator")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(MaxFinalFileSize)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxFinalFileSize)]
    public async Task<IActionResult> DeliverFinalWork(Guid id, CancellationToken ct)
    {
        var formFiles = Request.Form.Files;
        if (formFiles.Count == 0)
            throw new ArgumentException("Final deliverable file is required.");

        long totalBytes = 0;
        var items = new List<DeliverableUploadItem>(formFiles.Count);
        var openedStreams = new List<Stream>(formFiles.Count);
        try
        {
            foreach (var formFile in formFiles)
            {
                if (formFile.Length <= 0)
                    throw new ArgumentException($"File '{Path.GetFileName(formFile.FileName)}' is empty.");
                totalBytes += formFile.Length;
                if (totalBytes > MaxFinalFileSize)
                    throw new ArgumentException("Total final deliverable size exceeds the 1 GB limit.");

                var stream = formFile.OpenReadStream();
                openedStreams.Add(stream);
                items.Add(new DeliverableUploadItem(
                    stream,
                    formFile.ContentType ?? "application/octet-stream",
                    Path.GetFileName(formFile.FileName),
                    formFile.Length));
            }

            var creatorId = GetCurrentUserId();
            var result = await _commissionService.DeliverFinalWorkAsync(id, items, creatorId, ct);
            return Ok(new ApiResponse<CommissionDto>(result));
        }
        finally
        {
            foreach (var stream in openedStreams)
                await stream.DisposeAsync();
        }
    }

    /// <summary>
    /// PATCH /api/v1/commissions/{id}/complete
    /// Client nghiệm thu sản phẩm cuối cùng, hoàn tất đơn hàng
    /// </summary>
    [HttpGet("{id:guid}/deliverables")]
    public async Task<IActionResult> GetDeliverablesManifest(Guid id, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        var manifest = await _commissionService.GetDeliverablesManifestAsync(id, userId, ct);
        return Ok(new ApiResponse<DeliverablesManifestDto>(manifest));
    }

    [HttpGet("{id:guid}/deliverables/{fileId}/stream")]
    public async Task<IActionResult> StreamDeliverableFile(Guid id, string fileId, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        var (stream, fileName) = await _commissionService.OpenDeliverableStreamAsync(id, fileId, userId, ct);
        return File(stream, "application/octet-stream", fileName);
    }

    [HttpDelete("{id:guid}/deliverables/{fileId}")]
    [Authorize(Roles = "Creator")]
    public async Task<IActionResult> DeleteDeliverableFile(Guid id, string fileId, CancellationToken ct)
    {
        var creatorId = GetCurrentUserId();
        var manifest = await _commissionService.DeleteDeliverableFileAsync(id, fileId, creatorId, ct);
        return Ok(new ApiResponse<DeliverablesManifestDto>(manifest));
    }

    [HttpPatch("{id:guid}/complete")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> CompleteCommission(Guid id, [FromQuery] string? expectedManifestVersion, CancellationToken ct)
    {
        var clientId = GetCurrentUserId();
        var commission = await _commissionService.CompleteCommissionAsync(id, clientId, expectedManifestVersion, ct);
        return Ok(new ApiResponse<CommissionDto>(commission));
    }

    /// <summary>
    /// GET /api/v1/commissions/{id}/final/download
    /// Client lấy link tải file lẻ hoặc gói toàn bộ (Presigned URL)
    /// </summary>
    [HttpGet("{id:guid}/final/download")]
    public async Task<IActionResult> GetFinalDownloadUrl(Guid id, [FromQuery] string? fileId, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        var download = await _commissionService.GetFinalDownloadUrlAsync(id, userId, fileId, ct);
        return Ok(new ApiResponse<FinalDownloadDto>(download));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/cancel
    /// Hủy đơn hàng Commission
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> CancelCommission(Guid id, [FromBody] CancelWithPolicyRequest request, CancellationToken ct)
    {
        var userId = GetCurrentUserId();
        var result = await _commissionService.CancelCommissionAsync(id, request, userId, ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// PATCH /api/v1/commissions/{id}/cancellation-request
    /// Bên còn lại chấp thuận hoặc từ chối yêu cầu hủy đang chờ.
    /// </summary>
    [HttpPatch("{id:guid}/cancellation-request")]
    public async Task<IActionResult> RespondCancellationRequest(
        Guid id, [FromBody] RespondCancellationRequest request, CancellationToken ct)
    {
        var result = await _commissionService.RespondCancellationRequestAsync(
            id, request.Approve, GetCurrentUserId(), ct);
        return Ok(new ApiResponse<CommissionDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/disputes
    /// Mở tranh chấp/khiếu nại đơn hàng
    /// </summary>
    [HttpPost("{id:guid}/disputes")]
    public async Task<IActionResult> CreateDispute(Guid id, [FromBody] CreateDisputeRequest request, CancellationToken ct)
    {
        var raisedById = GetCurrentUserId();
        var result = await _commissionService.CreateDisputeAsync(id, request, raisedById, ct);
        return Ok(new ApiResponse<CommissionDisputeDto>(result));
    }

    /// <summary>
    /// GET /api/v1/commissions/{id}/disputes
    /// Xem thông tin chi tiết tranh chấp của đơn hàng
    /// </summary>
    [HttpGet("{id:guid}/disputes")]
    public async Task<IActionResult> GetDisputeByCommissionId(Guid id, CancellationToken ct)
    {
        var result = await _commissionService.GetDisputeByCommissionIdAsync(id, GetCurrentUserId(), ct);
        if (result == null) return NotFound(ApiErrors.Create(404, "Not Found", "Chưa có tranh chấp cho đơn hàng này.", HttpContext.TraceIdentifier));
        return Ok(new ApiResponse<CommissionDisputeDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/reviews
    /// Client đánh giá số sao (1-5★) và nhận xét dịch vụ
    /// </summary>
    [HttpPost("{id:guid}/reviews")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> CreateReview(Guid id, [FromBody] CreateReviewRequest request, CancellationToken ct)
    {
        var reviewerId = GetCurrentUserId();
        var result = await _commissionService.CreateReviewAsync(id, request, reviewerId, ct);
        return Ok(new ApiResponse<ReviewDto>(result));
    }

    /// <summary>
    /// POST /api/v1/commissions/{id}/tip
    /// </summary>
    [HttpPost("{id:guid}/tip")]
    [Authorize(Roles = "Client")]
    public async Task<IActionResult> SendTip(Guid id, [FromBody] SendTipRequest request, CancellationToken ct)
    {
        var clientId = GetCurrentUserId();
        var result = await _commissionService.SendTipAsync(id, request, clientId, ct);
        return Ok(new ApiResponse<TipResultDto>(result));
    }


    /// <summary>
    /// POST /api/v1/commissions/{id}/reviews/reply
    /// Creator đăng phản hồi đối với đánh giá của Client
    /// </summary>
    [HttpPost("{id:guid}/reviews/reply")]
    [Authorize(Roles = "Creator")]
    public async Task<IActionResult> ReplyReview(Guid id, [FromBody] ReplyReviewRequest request, CancellationToken ct)
    {
        var creatorId = GetCurrentUserId();
        var result = await _commissionService.ReplyReviewAsync(id, request.ReplyComment, creatorId, ct);
        return Ok(new ApiResponse<ReviewDto>(result));
    }

    private static void ValidateUpload(IFormFile? file, long maxSize, string[] allowedContentTypes, string label)
    {
        if (file is null || file.Length == 0) throw new ArgumentException($"{label} file is required.");
        if (file.Length > maxSize) throw new ArgumentException($"{label} file exceeds the size limit.");
        if (!allowedContentTypes.Contains(file.ContentType, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException($"Unsupported {label} file type.");
    }

    /// <summary>
    /// PATCH /api/v1/commissions/{id}/rename
    /// Đổi tên dự án / phòng workroom (Client hoặc Creator)
    /// </summary>
    [HttpPatch("{id:guid}/rename")]
    [ProducesResponseType(typeof(ApiResponse<RenameCommissionResultDto>), StatusCodes.Status200OK)]
    public async Task<IActionResult> RenameCommission(
        Guid id,
        [FromBody] RenameCommissionRequest request,
        CancellationToken cancellationToken)
    {
        var userId = GetCurrentUserId();
        var result = await _commissionService.RenameCommissionAsync(id, request.Title, userId, cancellationToken);

        // Broadcast realtime qua SignalR nếu có phòng chat
        if (result.RoomId.HasValue && result.MessageId.HasValue)
        {
            try
            {
                var chatMsgDto = new ChatMessageDto(
                    MessageId: result.MessageId.Value,
                    RoomId: result.RoomId.Value,
                    SenderId: userId,
                    SenderFullName: result.UpdatedBy,
                    Body: result.MessageBody ?? string.Empty,
                    TranslatedBody: null,
                    SourceLang: null,
                    TargetLang: null,
                    TranslationStatus: "Completed",
                    MessageType: MessageTypes.SystemEvent,
                    SentAt: result.SentAt ?? DateTimeOffset.UtcNow,
                    IsRead: false,
                    Attachments: []
                );

                await _chatHub.Clients.Group(ChatHub.RoomGroup(result.RoomId.Value))
                    .SendAsync("ReceiveMessage", chatMsgDto, cancellationToken);
            }
            catch
            {
                // Realtime broadcast failure does not block rename success
            }
        }

        return Ok(new ApiResponse<RenameCommissionResultDto>(result));
    }
}
