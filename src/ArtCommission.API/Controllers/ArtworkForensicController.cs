using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using ArtCommission.API.Helpers;
using ArtCommission.Application.ArtistStudio.Commands.CreateArtworkViewReceipt;
using ArtCommission.Application.ArtistStudio.Queries.TraceArtworkForensic;
using ArtCommission.Application.Commission.Interfaces;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Application.Common.Services;
using ArtCommission.Domain.Entities.ArtistStudio;
using ArtCommission.Domain.Entities.Identity;
using ArtCommission.Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;

namespace ArtCommission.API.Controllers;

[ApiController]
[Route("api/v1")]
public class ArtworkForensicController : ApiControllerBase
{
    private readonly IArtworkWatermarkService _watermarkService;
    private readonly IC2paProvenanceService _c2paProvenance;
    private readonly IApplicationDbContext _db;
    private readonly IStorageService _storageService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IWebHostEnvironment _env;
    private readonly IConfiguration _config;
    private readonly ITrustScoreService _trustScoreService;
    private readonly IMemoryCache _cache;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    };

    private static readonly HashSet<string> AllowedSecurityEventTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "print_screen",
        "snipping_shortcut",
        "context_menu",
        "save_or_inspect",
        "window_blur",
        "drag_attempt"
    };

    public sealed record LogSecurityEventRequest(
        string EventType,
        string? ReceiptToken = null,
        string? Source = null,
        string? Details = null);

    public ArtworkForensicController(
        IArtworkWatermarkService watermarkService,
        IC2paProvenanceService c2paProvenance,
        IApplicationDbContext db,
        IStorageService storageService,
        IHttpClientFactory httpClientFactory,
        IWebHostEnvironment env,
        IConfiguration config,
        ITrustScoreService trustScoreService,
        IMemoryCache cache)
    {
        _watermarkService = watermarkService;
        _c2paProvenance = c2paProvenance;
        _db = db;
        _storageService = storageService;
        _httpClientFactory = httpClientFactory;
        _env = env;
        _config = config;
        _trustScoreService = trustScoreService;
        _cache = cache;
    }

    /// <summary>
    /// Tạo phiên xem tranh và sinh "Biên lai thuỷ vân số" (Forensic Watermark Receipt).
    /// Được gọi bởi Frontend (SCR-12 Viewer) để lấy URL ảnh đã nhúng DWT theo đúng phiên xem và lớp overlay.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("forensic-view")]
    [HttpPost("artworks/{id:guid}/view-session")]
    public async Task<IActionResult> CreateViewSession(Guid id, CancellationToken ct)
    {
        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        var userAgent = Request.Headers.UserAgent.ToString();
        var sessionId = Request.Headers["X-Session-Id"].ToString();

        Guid? userId = CurrentUserId != Guid.Empty ? CurrentUserId : null;
        string? email = User.FindFirst(ClaimTypes.Email)?.Value;
        string? name = User.FindFirst(ClaimTypes.Name)?.Value;

        if (!userId.HasValue)
        {
            var guestViolations = await GetGuestRecentViolationCountAsync(ip, ct);
            if (guestViolations >= 3)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new
                {
                    error = new
                    {
                        code = "GUEST_VIEW_BLOCKED",
                        title = $"IP của bạn tạm thời bị hạn chế xem tác phẩm ở chế độ khách do vi phạm bảo mật {guestViolations} lần trong 24 giờ. Vui lòng đăng nhập để tiếp tục."
                    }
                });
            }
        }
        else
        {
            var viewer = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == userId.Value && !u.IsDeleted)
                .Select(u => new { u.TrustScore, u.LockoutEnd })
                .FirstOrDefaultAsync(ct);

            if (viewer is not null)
            {
                if (viewer.LockoutEnd.HasValue && viewer.LockoutEnd > DateTimeOffset.UtcNow)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        error = new
                        {
                            code = "ACCOUNT_LOCKED",
                            title = "Tài khoản của bạn đang bị tạm đình chỉ nên không thể xem tác phẩm bảo vệ."
                        }
                    });
                }

                if (viewer.TrustScore < 50)
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new
                    {
                        error = new
                        {
                            code = "TRUST_SCORE_RESTRICTED",
                            title = $"Tài khoản đang bị hạn chế quyền xem tác phẩm bảo vệ do điểm uy tín dưới ngưỡng 50 ({viewer.TrustScore}/100)."
                        }
                    });
                }
            }
        }

        var command = new CreateArtworkViewReceiptCommand(
            ArtworkId: id,
            ViewerUserId: userId,
            ViewerEmail: email,
            ViewerName: name,
            IpAddress: ip,
            UserAgent: userAgent,
            SessionId: sessionId
        );

        var result = await Mediator.Send(command, ct);
        return OkEnvelope(result);
    }

    /// <summary>
    /// Trả về ảnh hiển thị công khai đã giảm độ phân giải (tối đa 1200px) và nhúng DWT payload của phiên xem.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting("forensic-view")]
    [HttpGet("artworks/{id:guid}/protected-image")]
    public async Task<IActionResult> GetProtectedImage(Guid id, [FromQuery] string? token, [FromQuery] bool visible = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return Unauthorized(new { message = "View session token is required." });
        }

        var artwork = await _db.Artworks
            .AsNoTracking()
            .Include(a => a.CreatorProfile)
            .FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, ct);
        if (artwork is null)
        {
            return NotFound();
        }

        var receipt = await _db.ArtworkWatermarkReceipts
            .AsNoTracking()
            .FirstOrDefaultAsync(
                r => r.ArtworkId == id && r.ReceiptToken == token.Trim() && r.Status == "Active",
                ct);
        if (receipt is null)
        {
            return Unauthorized(new { message = "Invalid or inactive view session token." });
        }

        if (string.Equals(receipt.WatermarkType, "DwtForensic", StringComparison.OrdinalIgnoreCase)
            && receipt.CreatedAt < DateTimeOffset.UtcNow.AddMinutes(-60))
        {
            return Unauthorized(new { message = "View session token has expired." });
        }

        ulong payload = receipt.NumericPayload is long np && np != 0
            ? (ulong)np
            : BitConverter.ToUInt64(id.ToByteArray(), 0);
        if (payload == 0) payload = 0x44494C5F50524F54UL;
        var receiptToken = receipt.ReceiptToken;

        var candidates = new (string? Url, bool AlreadyReduced)[]
        {
            (artwork.WatermarkedUrl, true),
            (artwork.ImageUrl, false),
            (artwork.ThumbnailUrl, true)
        };

        Stream? sourceStream = null;
        string? resolvedUrl = null;
        var alreadyReduced = false;

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Url))
            {
                continue;
            }

            sourceStream = await LoadSourceImageStreamAsync(candidate.Url, ct);
            if (sourceStream is not null)
            {
                resolvedUrl = candidate.Url;
                alreadyReduced = candidate.AlreadyReduced;
                break;
            }
        }

        if (sourceStream is null || resolvedUrl is null)
        {
            return NotFound();
        }

        var latestAuction = await _db.Auctions
            .AsNoTracking()
            .Where(a => a.ArtworkId == id && !a.IsDeleted)
            .OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.Id, a.SellerId, a.WinnerId })
            .FirstOrDefaultAsync(ct);

        var isAuctionArtwork = visible || latestAuction is not null;
        string? visibleWatermarkLabel = null;
        if (isAuctionArtwork && !resolvedUrl.EndsWith(".gif", StringComparison.OrdinalIgnoreCase))
        {
            if (latestAuction is not null)
            {
                var userIds = latestAuction.WinnerId.HasValue
                    ? new[] { latestAuction.SellerId, latestAuction.WinnerId.Value }
                    : new[] { latestAuction.SellerId };
                var names = await _db.Users
                    .AsNoTracking()
                    .Where(u => userIds.Contains(u.Id))
                    .Select(u => new { u.Id, u.FullName })
                    .ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

                var authorName = names.GetValueOrDefault(latestAuction.SellerId)
                    ?? artwork.CreatorProfile?.DisplayName
                    ?? "Họa sĩ";
                var currentOwnerName = latestAuction.WinnerId.HasValue
                    ? (names.GetValueOrDefault(latestAuction.WinnerId.Value) ?? "Người thắng đấu giá")
                    : authorName;
                var auctionShortId = latestAuction.Id.ToString()[..8].ToUpperInvariant();
                visibleWatermarkLabel = $"Dillustration • Đấu giá • Tác giả: {authorName} • Chủ sở hữu: {currentOwnerName} • {auctionShortId}";
            }
            else
            {
                var creatorLabel = artwork.CreatorProfile?.DisplayName ?? "Họa sĩ";
                visibleWatermarkLabel = $"Dillustration • © {creatorLabel}";
            }
        }

        await using (sourceStream)
        {
            try
            {
                var provenance = new ArtworkProvenanceInfo(
                    Title: artwork.Title,
                    CreatorName: artwork.CreatorProfile?.DisplayName,
                    ArtworkId: artwork.Id.ToString(),
                    ProhibitAiTraining: true);

                Stream workingStream = sourceStream;
                Stream? visibleOverlayStream = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(visibleWatermarkLabel))
                    {
                        // Nướng watermark chìm trực tiếp vào pixel phía server cho tranh đấu giá
                        // để mở trực tiếp trong Network Tab vẫn dính watermark (không chỉ dựa vào Canvas client).
                        visibleOverlayStream = await _watermarkService.ApplyVisibleSecurityOverlayAsync(
                            sourceStream,
                            visibleWatermarkLabel,
                            receiptToken,
                            applyMoirePattern: false,
                            ct: ct);
                        workingStream = visibleOverlayStream;
                    }

                    var result = alreadyReduced
                        ? await _watermarkService.EmbedInvisibleWatermarkAsync(workingStream, payload, receiptToken, ct, provenance)
                        : await _watermarkService.CreateReducedMarketplacePreviewAsync(workingStream, payload, receiptToken, 1200, ct, provenance);

                    await using var processed = result.ProcessedStream;
                    processed.Position = 0;
                    using var ms = new MemoryStream();
                    await processed.CopyToAsync(ms, ct);
                    Response.Headers.CacheControl = "private, no-store";
                    Response.Headers["X-Robots-Tag"] = "noindex, nofollow, noai, noimageai";
                    return File(ms.ToArray(), result.ContentType);
                }
                finally
                {
                    if (visibleOverlayStream is not null)
                    {
                        await visibleOverlayStream.DisposeAsync();
                    }
                }
            }
            catch
            {
                return StatusCode(StatusCodes.Status500InternalServerError, new
                {
                    message = "Failed to generate protected artwork image."
                });
            }
        }
    }

    /// <summary>
    /// Tra cứu lịch sử biên lai để truy vết nguồn gốc tranh hoặc file bàn giao rò rỉ.
    /// </summary>
    [Authorize]
    [HttpGet("artworks/forensic/trace")]
    public async Task<IActionResult> TraceReceipt(
        [FromQuery] string? receiptToken,
        [FromQuery] long? numericPayload,
        [FromQuery] string? artworkId,
        [FromQuery] string? commissionId,
        [FromQuery] string? fileSha256,
        CancellationToken ct)
    {
        Guid? parsedArtworkId = null;
        string? artworkPrefix = null;
        if (!string.IsNullOrWhiteSpace(artworkId))
        {
            var raw = artworkId.Trim();
            if (Guid.TryParse(raw, out var aId))
            {
                parsedArtworkId = aId;
            }
            else
            {
                var clean = raw.StartsWith("#") ? raw[1..].Trim() : raw;
                clean = clean.Replace("-", "").ToUpperInvariant();
                artworkPrefix = clean;
            }
        }

        Guid? parsedCommissionId = null;
        string? commissionPrefix = null;
        if (!string.IsNullOrWhiteSpace(commissionId))
        {
            var raw = commissionId.Trim();
            if (Guid.TryParse(raw, out var cId))
            {
                parsedCommissionId = cId;
            }
            else
            {
                var clean = raw.StartsWith("#") ? raw[1..].Trim() : raw;
                if (clean.StartsWith("CMD-", StringComparison.OrdinalIgnoreCase))
                {
                    clean = clean[4..].Trim();
                }
                clean = clean.Replace("-", "").ToUpperInvariant();
                commissionPrefix = clean;
            }
        }

        // Hỗ trợ tìm kiếm thông minh: nếu receiptToken thực chất là mã đơn (#CMD-...)
        if (!string.IsNullOrWhiteSpace(receiptToken) && string.IsNullOrWhiteSpace(commissionPrefix) && !parsedCommissionId.HasValue)
        {
            var rawToken = receiptToken.Trim();
            if (rawToken.StartsWith("#CMD-", StringComparison.OrdinalIgnoreCase) || rawToken.StartsWith("CMD-", StringComparison.OrdinalIgnoreCase))
            {
                var clean = rawToken.StartsWith("#") ? rawToken[1..].Trim() : rawToken;
                commissionPrefix = clean[4..].Trim().Replace("-", "").ToUpperInvariant();
                receiptToken = null;
            }
        }

        var isAdmin = User.IsInRole(UserRoleNames.Administrator) || User.IsInRole(UserRoleNames.Moderator);
        var query = new TraceArtworkForensicQuery(
            receiptToken,
            numericPayload,
            parsedArtworkId,
            parsedCommissionId,
            fileSha256,
            ArtworkPrefix: artworkPrefix,
            CommissionPrefix: commissionPrefix,
            RequestingUserId: CurrentUserId,
            IsAdmin: isAdmin);

        var results = await Mediator.Send(query, ct);
        return OkEnvelope(results);
    }

    /// <summary>
    /// Lấy danh sách biên lai thuỷ vân gần đây của tác phẩm/đơn hàng thuộc người dùng (hoặc toàn hệ thống nếu là Admin/Moderator).
    /// </summary>
    [Authorize]
    [HttpGet("artworks/forensic/recent")]
    public async Task<IActionResult> GetRecentReceipts(CancellationToken ct)
    {
        var isAdmin = User.IsInRole(UserRoleNames.Administrator) || User.IsInRole(UserRoleNames.Moderator);
        var list = await Mediator.Send(new GetRecentForensicReceiptsQuery(CurrentUserId, isAdmin), ct);
        return OkEnvelope(list);
    }

    /// <summary>
    /// Admin/Moderator tạo hàng loạt bản hiển thị giảm độ phân giải (tối đa 1200px) kèm DWT cho toàn bộ tranh cũ chưa có WatermarkedUrl.
    /// </summary>
    [Authorize(Roles = UserRoleNames.Administrator + "," + UserRoleNames.Moderator)]
    [HttpPost("artworks/forensic/backfill-previews")]
    public async Task<IActionResult> BackfillArtworkPreviews([FromQuery] bool refreshVisualHashes = false, CancellationToken ct = default)
    {
        var targets = await _db.Artworks
            .Include(a => a.CreatorProfile)
            .Where(a => !a.IsDeleted && string.IsNullOrEmpty(a.WatermarkedUrl))
            .OrderBy(a => a.CreatedAt)
            .ToListAsync(ct);

        int processed = 0;
        int visualUpdated = 0;
        var skipped = new List<object>();

        foreach (var artwork in targets)
        {
            try
            {
                await using var sourceStream = await LoadSourceImageStreamAsync(artwork.ImageUrl, ct);
                if (sourceStream is null)
                {
                    skipped.Add(new { artwork.Id, artwork.Title, Reason = "Không đọc được file ảnh nguồn" });
                    continue;
                }

                ulong payload;
                do
                {
                    payload = BitConverter.ToUInt64(RandomNumberGenerator.GetBytes(8));
                } while (payload == 0);

                var suffix = Guid.NewGuid().ToString("N")[..4].ToUpperInvariant();
                var receiptToken = $"PUB-{artwork.Id.ToString("N")[..8].ToUpperInvariant()}-{suffix}";
                var provenance = new ArtworkProvenanceInfo(
                    Title: artwork.Title,
                    CreatorName: artwork.CreatorProfile?.DisplayName,
                    ArtworkId: artwork.Id.ToString(),
                    ProhibitAiTraining: true);

                var preview = await _watermarkService.CreateReducedMarketplacePreviewAsync(
                    sourceStream, payload, receiptToken, 1200, ct, provenance);

                await using var previewStream = preview.ProcessedStream;
                previewStream.Position = 0;
                var previewSha = Convert.ToHexString(await SHA256.HashDataAsync(previewStream, ct)).ToLowerInvariant();
                previewStream.Position = 0;
                var visualHash = await _watermarkService.ComputeVisualHashAsync(previewStream, trimBorders: false, ct);
                previewStream.Position = 0;

                var previewExt = preview.ContentType == "image/gif" ? ".gif" : ".png";
                var key = $"artworks/backfill/{artwork.Id:N}-{suffix.ToLowerInvariant()}-preview{previewExt}";
                var watermarkedUrl = await _storageService.UploadPublicAsync(previewStream, key, preview.ContentType, ct);

                if (string.IsNullOrWhiteSpace(artwork.ThumbnailUrl)
                    || string.Equals(artwork.ThumbnailUrl, artwork.ImageUrl, StringComparison.Ordinal))
                {
                    artwork.ThumbnailUrl = watermarkedUrl;
                }

                artwork.WatermarkedUrl = watermarkedUrl;
                artwork.UpdatedAt = DateTimeOffset.UtcNow;

                _db.ArtworkWatermarkReceipts.Add(new ArtworkWatermarkReceipt
                {
                    ArtworkId = artwork.Id,
                    ReceiptToken = receiptToken,
                    NumericPayload = (long)payload,
                    VisualHash = visualHash,
                    FileSha256 = previewSha,
                    FileName = Path.GetFileName(key),
                    ViewerUserId = artwork.CreatorProfile?.UserId ?? (CurrentUserId != Guid.Empty ? CurrentUserId : null),
                    IpAddress = "backfill",
                    WatermarkType = "DwtPublish",
                    Status = "Active",
                    Notes = $"{artwork.ImageUrl}\n{watermarkedUrl}"
                });

                processed++;
            }
            catch (Exception ex)
            {
                skipped.Add(new { artwork.Id, artwork.Title, Reason = ex.Message });
            }
        }

        // Bổ sung / cập nhật VisualHash cho các biên lai DwtPublish và DwtCommissionWip
        var missingVisualReceipts = await _db.ArtworkWatermarkReceipts
            .Include(r => r.Artwork)
            .Where(r => (r.WatermarkType == "DwtPublish" || r.WatermarkType == "DwtCommissionWip")
                && (refreshVisualHashes || r.VisualHash == null))
            .ToListAsync(ct);

        var milestoneIdsForWip = missingVisualReceipts
            .Where(r => r.WatermarkType == "DwtCommissionWip" && r.MilestoneId.HasValue)
            .Select(r => r.MilestoneId!.Value)
            .Distinct()
            .ToList();

        var milestoneWipUrls = milestoneIdsForWip.Count > 0
            ? await _db.Milestones
                .AsNoTracking()
                .Where(m => milestoneIdsForWip.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, m => !string.IsNullOrWhiteSpace(m.WatermarkedUrl) ? m.WatermarkedUrl : m.WipPreviewUrl, ct)
            : new Dictionary<Guid, string?>();

        foreach (var rec in missingVisualReceipts)
        {
            string? srcUrl = null;
            if (rec.WatermarkType == "DwtPublish" && rec.Artwork != null && !rec.Artwork.IsDeleted)
            {
                srcUrl = !string.IsNullOrWhiteSpace(rec.Artwork.WatermarkedUrl) ? rec.Artwork.WatermarkedUrl : rec.Artwork.ImageUrl;
            }
            else if (rec.WatermarkType == "DwtCommissionWip" && rec.MilestoneId.HasValue)
            {
                milestoneWipUrls.TryGetValue(rec.MilestoneId.Value, out srcUrl);
            }

            if (string.IsNullOrWhiteSpace(srcUrl)) continue;
            try
            {
                await using var s = await LoadSourceImageStreamAsync(srcUrl, ct);
                if (s is null) continue;
                var vh = await _watermarkService.ComputeVisualHashAsync(s, trimBorders: false, ct);
                if (vh.HasValue && rec.VisualHash != vh.Value)
                {
                    rec.VisualHash = vh.Value;
                    visualUpdated++;
                }
            }
            catch
            {
                // skip unreadable image
            }
        }

        if (processed > 0 || visualUpdated > 0)
        {
            await _db.SaveChangesAsync(ct);
        }

        return OkEnvelope(new
        {
            TotalPending = targets.Count,
            Processed = processed,
            VisualHashesUpdated = visualUpdated,
            SkippedCount = skipped.Count,
            Skipped = skipped
        });
    }

    /// <summary>
    /// Tải lên ảnh, file kỹ thuật số (.psd/.clip/.pdf...) hoặc file .zip nghi rò rỉ để trích xuất DWT / đối chiếu SHA-256 và truy vết danh tính.
    /// </summary>
    [Authorize]
    [HttpPost("artworks/forensic/decode-image")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(100 * 1024 * 1024)]
    public async Task<IActionResult> DecodeSuspectImage(IFormFile? file, CancellationToken ct)
    {
        if (file is null || file.Length <= 0)
        {
            return BadRequestEnvelope("Vui lòng tải lên tệp ảnh, file kỹ thuật số hoặc .zip cần kiểm tra.");
        }

        await using var uploadStream = file.OpenReadStream();
        using var buffered = new MemoryStream();
        await uploadStream.CopyToAsync(buffered, ct);
        buffered.Position = 0;

        var fileSha256 = Convert.ToHexString(await SHA256.HashDataAsync(buffered, ct)).ToLowerInvariant();
        buffered.Position = 0;

        var allMatches = new List<ArtworkForensicTraceDto>();
        var methods = new List<string>();

        var shaMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, null, null, null, fileSha256), ct);
        if (shaMatches.Count > 0)
        {
            allMatches.AddRange(shaMatches);
            methods.Add("SHA-256");
        }

        ulong? extractedPayload = null;
        var ext = Path.GetExtension(file.FileName).ToLowerInvariant();

        ArtworkProvenanceReadResult? provenanceResult = null;
        if (ext == ".zip")
        {
            try
            {
                buffered.Position = 0;
                using var zip = new ZipArchive(buffered, ZipArchiveMode.Read, leaveOpen: true);
                foreach (var entry in zip.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).Take(25))
                {
                    await using var entryStream = entry.Open();
                    using var entryMem = new MemoryStream();
                    await entryStream.CopyToAsync(entryMem, ct);
                    entryMem.Position = 0;

                    if (string.Equals(entry.Name, "DIL-FORENSIC-RECEIPT.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        using var reader = new StreamReader(entryMem, leaveOpen: true);
                        while (await reader.ReadLineAsync(ct) is { } line)
                        {
                            if (line.StartsWith("ReceiptToken", StringComparison.OrdinalIgnoreCase))
                            {
                                var colonIdx = line.IndexOf(':');
                                if (colonIdx >= 0)
                                {
                                    var tokenVal = line[(colonIdx + 1)..].Trim();
                                    if (!string.IsNullOrWhiteSpace(tokenVal))
                                    {
                                        var tokenMatches = await Mediator.Send(new TraceArtworkForensicQuery(tokenVal, null, null), ct);
                                        if (tokenMatches.Count > 0)
                                        {
                                            allMatches.AddRange(tokenMatches);
                                            if (!methods.Contains("ReceiptFile")) methods.Add("ReceiptFile");
                                        }
                                    }
                                }
                            }
                        }
                        continue;
                    }

                    var entrySha = Convert.ToHexString(await SHA256.HashDataAsync(entryMem, ct)).ToLowerInvariant();
                    var entryShaMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, null, null, null, entrySha), ct);
                    if (entryShaMatches.Count > 0)
                    {
                        allMatches.AddRange(entryShaMatches);
                        if (!methods.Contains("ZipInnerSHA-256")) methods.Add("ZipInnerSHA-256");
                    }

                    var innerExt = Path.GetExtension(entry.Name).ToLowerInvariant();
                    if (!extractedPayload.HasValue && ImageExtensions.Contains(innerExt))
                    {
                        entryMem.Position = 0;
                        var innerCandidates = await _watermarkService.ExtractInvisibleWatermarkCandidatesAsync(entryMem, ct);
                        foreach (var innerDwt in innerCandidates)
                        {
                            extractedPayload ??= innerDwt;
                            var dwtMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, (long)innerDwt, null, AllowFuzzyDwtMatch: true), ct);
                            if (dwtMatches.Count > 0)
                            {
                                extractedPayload = innerDwt;
                                allMatches.AddRange(dwtMatches);
                                if (!methods.Contains("ZipInnerDWT")) methods.Add("ZipInnerDWT");
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Bỏ qua nếu ZIP lỗi định dạng
            }
        }
        else if (ImageExtensions.Contains(ext) || string.IsNullOrEmpty(ext))
        {
            try
            {
                buffered.Position = 0;
                provenanceResult = await _c2paProvenance.ReadProvenanceAsync(buffered, ext, ct);
                if (!string.IsNullOrWhiteSpace(provenanceResult.ReceiptToken))
                {
                    var metaMatches = await Mediator.Send(new TraceArtworkForensicQuery(provenanceResult.ReceiptToken, null, null), ct);
                    if (metaMatches.Count > 0)
                    {
                        allMatches.AddRange(metaMatches);
                        methods.Add(provenanceResult.HasC2paManifest ? "C2PA Content Credentials" : "XMP/IPTC Metadata");
                    }
                }

                buffered.Position = 0;
                var dwtCandidates = await _watermarkService.ExtractInvisibleWatermarkCandidatesAsync(buffered, ct);
                if (dwtCandidates.Count > 0)
                {
                    extractedPayload = dwtCandidates[0];
                    foreach (var cand in dwtCandidates)
                    {
                        var dwtMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, (long)cand, null, AllowFuzzyDwtMatch: true), ct);
                        if (dwtMatches.Count > 0)
                        {
                            extractedPayload = cand;
                            allMatches.AddRange(dwtMatches);
                            methods.Add("DWT");
                            break;
                        }
                    }
                }

                // Nếu là ảnh chụp màn hình dính viền UI tối / bị crop: thử tự cắt viền đọc lại DWT và đối chiếu VisualHash (dHash)
                if (allMatches.Count == 0)
                {
                    buffered.Position = 0;
                    var (trimmedDwt, visualHashes) = await _watermarkService.AnalyzeScreenshotVariantsAsync(buffered, ct);
                    if (trimmedDwt.HasValue && trimmedDwt.Value != 0)
                    {
                        var trimmedMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, (long)trimmedDwt.Value, null, AllowFuzzyDwtMatch: true), ct);
                        if (trimmedMatches.Count > 0)
                        {
                            extractedPayload = trimmedDwt;
                            allMatches.AddRange(trimmedMatches);
                            methods.Add("TrimmedDWT");
                        }
                    }

                    if (allMatches.Count == 0)
                    {
                        foreach (var vh in visualHashes)
                        {
                            var visualMatches = await Mediator.Send(new TraceArtworkForensicQuery(null, null, null, VisualHash: vh), ct);
                            if (visualMatches.Count > 0)
                            {
                                allMatches.AddRange(visualMatches);
                                methods.Add("VisualHash (Screenshot)");
                                break;
                            }
                        }
                    }

                    // Tầng 3: So khớp đặc trưng điểm cục bộ SIFT + RANSAC (bất biến chụp nghiêng qua điện thoại, cắt xén & vẽ đè)
                    if (allMatches.Count == 0)
                    {
                        buffered.Position = 0;
                        var orbMatches = await FindOrbFeatureMatchesAsync(buffered, ct);
                        if (orbMatches.Count == 0)
                        {
                            buffered.Position = 0;
                            await using var invertedStream = await CreateInvertedImageStreamAsync(buffered, ct);
                            if (invertedStream is not null)
                            {
                                orbMatches = await FindOrbFeatureMatchesAsync(invertedStream, ct);
                            }
                        }
                        if (orbMatches.Count > 0)
                        {
                            allMatches.AddRange(orbMatches);
                            methods.Add("SIFT Keypoint Match");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Ghi log để dễ chẩn đoán nếu lỗi native OpenCV/ImageSharp trên môi trường deploy
                Serilog.Log.Warning(ex, "[Forensic] DecodeSuspectImage failed during image/SIFT inspection for {FileName}", file.FileName);
            }
        }

        var distinctMatches = allMatches
            .GroupBy(m => m.ReceiptId)
            .Select(g => g.First())
            .OrderByDescending(m => m.ViewedAt)
            .ToList();

        var hasDwt = extractedPayload.HasValue && extractedPayload.Value != 0;
        long? payloadLong = hasDwt ? (long)extractedPayload!.Value : null;
        var found = distinctMatches.Count > 0;

        if (!found)
        {
            return OkEnvelope(new
            {
                Found = false,
                MatchMethod = "None",
                ExtractedPayload = hasDwt ? $"0x{extractedPayload!.Value:X16}" : null,
                NumericPayload = payloadLong,
                FileSha256 = fileSha256,
                Provenance = provenanceResult,
                Message = "Không tìm thấy biên lai khớp. Ảnh chụp màn hình dính viền hoặc co giãn làm lệch lưới toạ độ DWT; bạn có thể bật 'Soi chữ chìm ảnh chụp màn hình' hoặc dùng trực tiếp file tải từ hệ thống.",
                TotalMatches = 0,
                Matches = Array.Empty<ArtworkForensicTraceDto>()
            });
        }

        var matchMessage = methods.Contains("SIFT Keypoint Match")
            ? "Khớp theo đặc trưng điểm cục bộ SIFT + RANSAC (chịu được chụp nghiêng qua màn hình, cắt xén hoặc vẽ đè). Kết quả xác định tác phẩm gốc và các biên lai liên quan."
            : methods.Contains("VisualHash (Screenshot)")
                ? "Khớp theo hình ảnh sau khi cắt bỏ viền tối xung quanh. Cách này xác định tác phẩm gốc; muốn truy vết đúng tài khoản người xem theo phiên, cần file ảnh tải từ hệ thống hoặc đọc mã chữ chìm trên ảnh chụp."
                : null;

        return OkEnvelope(new
        {
            Found = true,
            MatchMethod = methods.Count > 0 ? string.Join(" + ", methods) : "DWT",
            ExtractedPayload = hasDwt ? $"0x{extractedPayload!.Value:X16}" : null,
            NumericPayload = payloadLong,
            FileSha256 = fileSha256,
            Provenance = provenanceResult,
            Message = matchMessage,
            TotalMatches = distinctMatches.Count,
            Matches = distinctMatches
        });
    }

    /// <summary>
    /// Ghi nhận nhật ký sự kiện bảo mật tách riêng (nghi vấn chụp màn hình, chuột phải, phím tắt sao chép/DevTools).
    /// </summary>
    [AllowAnonymous]
    [HttpPost("artworks/{id:guid}/security-events")]
    public async Task<IActionResult> LogSecurityEvent(
        Guid id,
        [FromBody] LogSecurityEventRequest request,
        CancellationToken ct)
    {
        var eventType = request.EventType?.Trim().ToLowerInvariant() ?? string.Empty;
        if (!AllowedSecurityEventTypes.Contains(eventType))
        {
            return BadRequest(new { message = "Loại sự kiện bảo mật không hợp lệ." });
        }

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "127.0.0.1";
        var userAgent = Request.Headers.UserAgent.ToString();
        Guid? userId = CurrentUserId != Guid.Empty ? CurrentUserId : null;
        string? email = User.FindFirst(ClaimTypes.Email)?.Value ?? User.FindFirst("email")?.Value;
        string? name = User.FindFirst(ClaimTypes.Name)?.Value ?? User.FindFirst("name")?.Value;

        if (userId.HasValue && (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(email)))
        {
            var userInfo = await _db.Users
                .AsNoTracking()
                .Where(u => u.Id == userId.Value)
                .Select(u => new { u.FullName, u.UserName, u.Email })
                .FirstOrDefaultAsync(ct);

            if (userInfo is not null)
            {
                name ??= !string.IsNullOrWhiteSpace(userInfo.FullName) ? userInfo.FullName : userInfo.UserName;
                email ??= userInfo.Email;
            }
        }

        if (!userId.HasValue && !string.IsNullOrWhiteSpace(request.ReceiptToken))
        {
            var receiptOwner = await _db.ArtworkWatermarkReceipts
                .AsNoTracking()
                .Where(r => r.ReceiptToken == request.ReceiptToken.Trim())
                .Select(r => new { r.ViewerUserId, r.ViewerName, r.ViewerEmail })
                .FirstOrDefaultAsync(ct);

            if (receiptOwner is not null)
            {
                userId = receiptOwner.ViewerUserId;
                name ??= receiptOwner.ViewerName;
                email ??= receiptOwner.ViewerEmail;
            }
        }

        var artworkExists = await _db.Artworks
            .AsNoTracking()
            .AnyAsync(a => a.Id == id && !a.IsDeleted, ct);

        var entry = new ArtworkSecurityEvent
        {
            ArtworkId = artworkExists ? id : null,
            TargetId = id,
            ReceiptToken = string.IsNullOrWhiteSpace(request.ReceiptToken)
                ? null
                : request.ReceiptToken.Trim()[..Math.Min(request.ReceiptToken.Trim().Length, 64)],
            UserId = userId,
            UserEmail = email,
            UserName = name,
            EventType = eventType,
            Source = string.IsNullOrWhiteSpace(request.Source)
                ? "marketplace"
                : request.Source.Trim()[..Math.Min(request.Source.Trim().Length, 64)],
            IpAddress = ip[..Math.Min(ip.Length, 64)],
            UserAgent = string.IsNullOrWhiteSpace(userAgent)
                ? null
                : userAgent[..Math.Min(userAgent.Length, 500)],
            Details = string.IsNullOrWhiteSpace(request.Details)
                ? null
                : request.Details.Trim()[..Math.Min(request.Details.Trim().Length, 500)],
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _db.ArtworkSecurityEvents.Add(entry);
        await _db.SaveChangesAsync(ct);

        TrustScoreChangeResult? trustScoreResult = null;
        object? guestRestriction = null;
        if (userId.HasValue)
        {
            trustScoreResult = await _trustScoreService.ApplySecurityEventPenaltyAsync(
                userId.Value,
                eventType,
                id,
                entry.Id,
                ct);
        }
        else if (eventType != "window_blur")
        {
            var guestViolations = await GetGuestRecentViolationCountAsync(ip, ct);
            var guestWarning = guestViolations <= 1
                ? "Cảnh báo lần 1 (Khách): Hành vi chụp/lưu tác phẩm đã được ghi nhận theo địa chỉ IP. Tái phạm từ 3 lần trong 24h sẽ bị khóa xem ở chế độ khách."
                : guestViolations == 2
                    ? "Cảnh báo lần 2 (Khách): Tái phạm thêm 1 lần nữa trong 24h, IP của bạn sẽ bị chặn xem tác phẩm cho đến khi đăng nhập!"
                    : $"IP của bạn đã vi phạm bảo mật lần thứ {guestViolations} trong 24h và bị hạn chế xem tác phẩm ở chế độ khách. Vui lòng đăng nhập để tiếp tục.";

            guestRestriction = new
            {
                violationCount = guestViolations,
                blocked = guestViolations >= 3,
                warningMessage = guestWarning
            };
        }

        return OkEnvelope(new
        {
            logged = true,
            eventId = entry.Id,
            trustScore = trustScoreResult,
            guestRestriction
        });
    }

    private Task<int> GetGuestRecentViolationCountAsync(string ip, CancellationToken ct)
    {
        var normalizedIp = ip[..Math.Min(ip.Length, 64)];
        var since = DateTime.UtcNow.AddHours(-24);
        return _db.ArtworkSecurityEvents
            .AsNoTracking()
            .CountAsync(e =>
                e.UserId == null &&
                e.IpAddress == normalizedIp &&
                e.EventType != "window_blur" &&
                e.CreatedAt >= since,
                ct);
    }

    /// <summary>
    /// Lấy danh sách nhật ký sự kiện bảo mật tách riêng cho Admin/Moderator theo dõi hành vi chụp/lưu ảnh.
    /// </summary>
    [Authorize(Roles = UserRoleNames.Administrator + "," + UserRoleNames.Moderator)]
    [HttpGet("artworks/forensic/security-events")]
    public async Task<IActionResult> GetSecurityEvents(
        [FromQuery] string? eventType = null,
        [FromQuery] int limit = 50,
        CancellationToken ct = default)
    {
        var take = Math.Clamp(limit, 1, 200);
        var query = _db.ArtworkSecurityEvents
            .AsNoTracking()
            .Include(e => e.Artwork)
            .AsQueryable();

        if (!string.IsNullOrWhiteSpace(eventType))
        {
            var filter = eventType.Trim().ToLowerInvariant();
            query = query.Where(e => e.EventType == filter);
        }
        else
        {
            // Mặc định chỉ hiển thị các hành vi nghi vấn thực sự, loại bỏ mất focus thông thường.
            query = query.Where(e => e.EventType != "window_blur");
        }

        var items = await query
            .OrderByDescending(e => e.CreatedAt)
            .Take(take)
            .Select(e => new
            {
                e.Id,
                e.ArtworkId,
                e.TargetId,
                ArtworkTitle = e.Artwork != null ? e.Artwork.Title : null,
                e.ReceiptToken,
                e.UserId,
                e.UserEmail,
                e.UserName,
                e.EventType,
                e.Source,
                e.IpAddress,
                e.UserAgent,
                e.Details,
                e.CreatedAt
            })
            .ToListAsync(ct);

        var userIds = items
            .Where(x => x.UserId.HasValue)
            .Select(x => x.UserId!.Value)
            .Distinct()
            .ToList();

        var userScores = userIds.Count > 0
            ? await _db.Users
                .AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.TrustScore, ct)
            : new Dictionary<Guid, int>();

        var enriched = items.Select(e =>
        {
            int? score = e.UserId.HasValue && userScores.TryGetValue(e.UserId.Value, out var s) ? s : null;
            return new
            {
                e.Id,
                e.ArtworkId,
                e.TargetId,
                e.ArtworkTitle,
                e.ReceiptToken,
                e.UserId,
                e.UserEmail,
                e.UserName,
                e.EventType,
                e.Source,
                e.IpAddress,
                e.UserAgent,
                e.Details,
                e.CreatedAt,
                PenaltyDelta = TrustScoreService.GetSecurityEventPenaltyDelta(e.EventType),
                UserTrustScore = score,
                UserTrustTier = score.HasValue ? TrustScoreTiers.GetTier(score.Value) : null,
                UserTrustTierLabel = score.HasValue ? TrustScoreTiers.GetTierLabel(score.Value) : null
            };
        });

        return OkEnvelope(enriched);
    }

    /// <summary>
    /// Lấy điểm uy tín hiện tại, phân hạng, bảng quy tắc xử phạt và lịch sử biến động điểm của người dùng đang đăng nhập.
    /// </summary>
    [Authorize]
    [HttpGet("forensic/my-trust-score")]
    public async Task<IActionResult> GetMyTrustScore(CancellationToken ct)
    {
        if (CurrentUserId == Guid.Empty)
        {
            return UnauthorizedEnvelope();
        }

        var user = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == CurrentUserId && !u.IsDeleted)
            .Select(u => new { u.Id, u.TrustScore, u.TrustScoreUpdatedAt, u.LockoutEnd })
            .FirstOrDefaultAsync(ct);

        if (user is null)
        {
            return NotFoundEnvelope("Không tìm thấy người dùng.");
        }

        var logs = await _db.UserTrustScoreLogs
            .AsNoTracking()
            .Where(l => l.UserId == CurrentUserId && !l.IsDeleted)
            .OrderByDescending(l => l.CreatedAt)
            .Take(30)
            .Select(l => new
            {
                l.Id,
                l.Delta,
                l.ScoreBefore,
                l.ScoreAfter,
                l.ReasonCode,
                l.Reason,
                l.SourceType,
                l.AutoPenaltyAction,
                l.CreatedAt
            })
            .ToListAsync(ct);

        return OkEnvelope(new
        {
            userId = user.Id,
            trustScore = user.TrustScore,
            tier = TrustScoreTiers.GetTier(user.TrustScore),
            tierLabel = TrustScoreTiers.GetTierLabel(user.TrustScore),
            updatedAt = user.TrustScoreUpdatedAt,
            isLockedOut = user.LockoutEnd.HasValue && user.LockoutEnd > DateTimeOffset.UtcNow,
            lockoutEnd = user.LockoutEnd,
            logs
        });
    }

    private async Task<List<ArtworkForensicTraceDto>> FindOrbFeatureMatchesAsync(Stream imageStream, CancellationToken ct)
    {
        var queryProfile = await _watermarkService.ExtractOrbProfileAsync(imageStream, ct);
        if (queryProfile is null)
            return new List<ArtworkForensicTraceDto>();

        Guid? bestArtworkId = null;
        Guid? bestCommissionId = null;
        string? bestTitle = null;
        string? bestCreatorName = null;
        int bestInliers = 0;
        int bestGoodMatches = 0;

        var artworks = await _db.Artworks
            .AsNoTracking()
            .Include(a => a.CreatorProfile)
            .Where(a => !a.IsDeleted && !a.Title.StartsWith("[DEMO]"))
            .OrderByDescending(a => a.CreatedAt)
            .Take(150)
            .Select(a => new
            {
                a.Id,
                a.Title,
                CreatorName = a.CreatorProfile != null ? a.CreatorProfile.DisplayName : "Creator",
                a.WatermarkedUrl,
                a.ImageUrl,
                a.ThumbnailUrl
            })
            .ToListAsync(ct);

        int artworksLoaded = 0;
        foreach (var art in artworks)
        {
            var candidateUrls = new[] { art.WatermarkedUrl, art.ImageUrl, art.ThumbnailUrl };
            if (candidateUrls.All(string.IsNullOrWhiteSpace)) continue;

            var cacheKey = $"forensic:orb:v2:art:{art.Id}";
            if (!_cache.TryGetValue(cacheKey, out OrbFeatureProfile? candidate))
            {
                foreach (var url in candidateUrls)
                {
                    if (string.IsNullOrWhiteSpace(url)) continue;
                    try
                    {
                        await using var s = await LoadSourceImageStreamAsync(url, ct);
                        if (s is not null)
                        {
                            candidate = await _watermarkService.ExtractOrbProfileAsync(s, ct);
                            if (candidate is not null) break;
                        }
                    }
                    catch
                    {
                        candidate = null;
                    }
                }
                if (candidate is not null)
                {
                    _cache.Set(cacheKey, candidate, TimeSpan.FromMinutes(30));
                }
            }

            if (candidate is null) continue;
            artworksLoaded++;
            var (isMatch, inliers, goodMatches) = _watermarkService.MatchOrbProfiles(queryProfile, candidate);
            if (isMatch && (inliers > bestInliers || (inliers == bestInliers && goodMatches > bestGoodMatches)))
            {
                bestInliers = inliers;
                bestGoodMatches = goodMatches;
                bestArtworkId = art.Id;
                bestCommissionId = null;
                bestTitle = art.Title;
                bestCreatorName = art.CreatorName;
            }
        }

        Serilog.Log.Information(
            "[Forensic SIFT] QueryKp={QueryKp} Artworks={Total} Loaded={Loaded} BestArt={BestArt} BestInliers={Inliers} BestGood={Good}",
            queryProfile.KeypointCount, artworks.Count, artworksLoaded, bestArtworkId, bestInliers, bestGoodMatches);

        var milestones = await _db.Milestones
            .AsNoTracking()
            .Include(m => m.Commission)
            .Where(m => !m.IsDeleted && m.Commission != null && (
                !string.IsNullOrWhiteSpace(m.WatermarkedUrl)
                || !string.IsNullOrWhiteSpace(m.WipPreviewUrl)
                || !string.IsNullOrWhiteSpace(m.FinalDeliverableUrl)))
            .OrderByDescending(m => m.UpdatedAt ?? m.CreatedAt)
            .Take(50)
            .Select(m => new
            {
                m.Id,
                m.CommissionId,
                Title = m.Commission!.Title,
                CreatorName = "Creator",
                Url = !string.IsNullOrWhiteSpace(m.WatermarkedUrl) ? m.WatermarkedUrl : m.WipPreviewUrl,
                m.FinalDeliverableUrl
            })
            .ToListAsync(ct);

        foreach (var ms in milestones)
        {
            if (!string.IsNullOrWhiteSpace(ms.Url))
            {
                var cacheKey = $"forensic:orb:v2:ms:{ms.Id}";
                if (!_cache.TryGetValue(cacheKey, out OrbFeatureProfile? candidate))
                {
                    try
                    {
                        await using var s = await LoadSourceImageStreamAsync(ms.Url, ct);
                        if (s is not null)
                        {
                            candidate = await _watermarkService.ExtractOrbProfileAsync(s, ct);
                        }
                    }
                    catch
                    {
                        candidate = null;
                    }
                    _cache.Set(cacheKey, candidate, TimeSpan.FromMinutes(30));
                }

                if (candidate is not null)
                {
                    var (isMatch, inliers, goodMatches) = _watermarkService.MatchOrbProfiles(queryProfile, candidate);
                    if (isMatch && (inliers > bestInliers || (inliers == bestInliers && goodMatches > bestGoodMatches)))
                    {
                        bestInliers = inliers;
                        bestGoodMatches = goodMatches;
                        bestArtworkId = null;
                        bestCommissionId = ms.CommissionId;
                        bestTitle = ms.Title;
                        bestCreatorName = ms.CreatorName;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(ms.FinalDeliverableUrl))
            {
                var finalCacheKey = $"forensic:orb:v2:msfinal:{ms.Id}";
                if (!_cache.TryGetValue(finalCacheKey, out OrbFeatureProfile? finalCandidate))
                {
                    try
                    {
                        await using var fs = await LoadFinalDeliverableImageStreamAsync(ms.FinalDeliverableUrl, ct);
                        if (fs is not null)
                        {
                            finalCandidate = await _watermarkService.ExtractOrbProfileAsync(fs, ct);
                        }
                    }
                    catch
                    {
                        finalCandidate = null;
                    }
                    _cache.Set(finalCacheKey, finalCandidate, TimeSpan.FromMinutes(30));
                }

                if (finalCandidate is not null)
                {
                    var (isMatch, inliers, goodMatches) = _watermarkService.MatchOrbProfiles(queryProfile, finalCandidate);
                    if (isMatch && (inliers > bestInliers || (inliers == bestInliers && goodMatches > bestGoodMatches)))
                    {
                        bestInliers = inliers;
                        bestGoodMatches = goodMatches;
                        bestArtworkId = null;
                        bestCommissionId = ms.CommissionId;
                        bestTitle = ms.Title;
                        bestCreatorName = ms.CreatorName;
                    }
                }
            }
        }

        if (bestArtworkId.HasValue)
        {
            var matches = await Mediator.Send(new TraceArtworkForensicQuery(null, null, bestArtworkId.Value), ct);
            if (matches.Count > 0) return matches;

            return new List<ArtworkForensicTraceDto>
            {
                new(
                    Guid.Empty,
                    $"ART-{bestArtworkId.Value.ToString("N")[..8].ToUpperInvariant()}",
                    null,
                    bestArtworkId.Value,
                    bestTitle ?? "Tác phẩm",
                    bestCreatorName ?? "Creator",
                    null,
                    null,
                    null,
                    "sift-keypoint-match",
                    null,
                    DateTimeOffset.UtcNow,
                    "Active",
                    WatermarkType: $"SIFT Keypoint (inliers={bestInliers})"
                )
            };
        }

        if (bestCommissionId.HasValue)
        {
            bool isAdminOrMod = User.IsInRole("Administrator") || User.IsInRole("Moderator");
            var matches = await Mediator.Send(new TraceArtworkForensicQuery(
                null,
                null,
                null,
                bestCommissionId.Value,
                RequestingUserId: CurrentUserId != Guid.Empty ? CurrentUserId : null,
                IsAdmin: isAdminOrMod), ct);
            if (matches.Count > 0) return matches;

            var commInfo = await _db.Commissions
                .AsNoTracking()
                .Where(c => c.Id == bestCommissionId.Value)
                .Select(c => new
                {
                    c.Title,
                    c.ClientId,
                    c.CreatorId
                })
                .FirstOrDefaultAsync(ct);

            string? resolvedCreator = bestCreatorName;
            Guid? creatorUserId = null;
            if (commInfo is not null)
            {
                var creatorInfo = await _db.CreatorProfiles
                    .AsNoTracking()
                    .Where(p => p.Id == commInfo.CreatorId)
                    .Select(p => new { p.DisplayName, p.UserId })
                    .FirstOrDefaultAsync(ct);
                resolvedCreator = creatorInfo?.DisplayName ?? resolvedCreator;
                creatorUserId = creatorInfo?.UserId;
            }

            bool isParticipant = commInfo is not null && CurrentUserId != Guid.Empty &&
                (commInfo.ClientId == CurrentUserId || creatorUserId == CurrentUserId);
            bool canSeeClientIdentity = isAdminOrMod || isParticipant;

            Guid? clientUserId = null;
            string? clientName = null;
            string? clientEmail = null;

            if (commInfo is not null && canSeeClientIdentity)
            {
                clientUserId = commInfo.ClientId;
                var clientUser = await _db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == commInfo.ClientId)
                    .Select(u => new { u.FullName, u.Email })
                    .FirstOrDefaultAsync(ct);
                clientName = clientUser?.FullName;
                clientEmail = clientUser?.Email;
            }

            return new List<ArtworkForensicTraceDto>
            {
                new(
                    Guid.Empty,
                    canSeeClientIdentity
                        ? $"WIP-{bestCommissionId.Value.ToString("N")[..8].ToUpperInvariant()}"
                        : $"PRV-{bestCommissionId.Value.ToString("N")[..8].ToUpperInvariant()}",
                    null,
                    null,
                    canSeeClientIdentity
                        ? (commInfo?.Title ?? bestTitle ?? "Commission WIP")
                        : "Tác phẩm đặt vẽ riêng (Private Commission)",
                    resolvedCreator ?? "Creator",
                    clientUserId,
                    clientEmail,
                    clientName,
                    "sift-keypoint-match",
                    null,
                    DateTimeOffset.UtcNow,
                    "Active",
                    CommissionId: canSeeClientIdentity ? bestCommissionId.Value : null,
                    WatermarkType: $"SIFT Keypoint (inliers={bestInliers})"
                )
            };
        }

        return new List<ArtworkForensicTraceDto>();
    }

    private static async Task<Stream?> CreateInvertedImageStreamAsync(Stream source, CancellationToken ct)
    {
        try
        {
            source.Position = 0;
            using var img = await SixLabors.ImageSharp.Image.LoadAsync<SixLabors.ImageSharp.PixelFormats.Rgba32>(source, ct);
            img.ProcessPixelRows(accessor =>
            {
                for (int y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (int x = 0; x < row.Length; x++)
                    {
                        ref var p = ref row[x];
                        p.R = (byte)(255 - p.R);
                        p.G = (byte)(255 - p.G);
                        p.B = (byte)(255 - p.B);
                    }
                }
            });
            var ms = new MemoryStream();
            await SixLabors.ImageSharp.ImageExtensions.SaveAsPngAsync(img, ms, ct);
            ms.Position = 0;
            return ms;
        }
        catch
        {
            return null;
        }
    }

    private async Task<Stream?> LoadFinalDeliverableImageStreamAsync(string finalUrlOrKey, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(finalUrlOrKey)) return null;

        static bool IsImgName(string? name) =>
            !string.IsNullOrWhiteSpace(name) && (
                name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                || name.EndsWith(".gif", StringComparison.OrdinalIgnoreCase));

        if (finalUrlOrKey.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            await using var manifestStream = finalUrlOrKey.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? await LoadSourceImageStreamAsync(finalUrlOrKey, ct)
                : await _storageService.OpenPrivateReadAsync(finalUrlOrKey, ct);
            if (manifestStream is null) return null;

            using var doc = await System.Text.Json.JsonDocument.ParseAsync(manifestStream, cancellationToken: ct);
            if (!doc.RootElement.TryGetProperty("files", out var filesEl) &&
                !doc.RootElement.TryGetProperty("Files", out filesEl))
            {
                return null;
            }

            foreach (var item in filesEl.EnumerateArray())
            {
                string? name = item.TryGetProperty("name", out var nEl) ? nEl.GetString()
                    : item.TryGetProperty("Name", out var nEl2) ? nEl2.GetString() : null;
                if (!IsImgName(name)) continue;

                string? key = item.TryGetProperty("storageKey", out var kEl) ? kEl.GetString()
                    : item.TryGetProperty("StorageKey", out var kEl2) ? kEl2.GetString() : null;
                if (string.IsNullOrWhiteSpace(key)) continue;

                var imgStream = await _storageService.OpenPrivateReadAsync(key, ct);
                if (imgStream is not null) return imgStream;
            }
            return null;
        }

        if (!IsImgName(finalUrlOrKey.Split('?')[0])) return null;
        return finalUrlOrKey.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? await LoadSourceImageStreamAsync(finalUrlOrKey, ct)
            : await _storageService.OpenPrivateReadAsync(finalUrlOrKey, ct);
    }

    private Task<Stream?> LoadSourceImageStreamAsync(string sourceUrl, CancellationToken ct) =>
        ArtworkSourceStreamHelper.LoadSourceImageStreamAsync(sourceUrl, _httpClientFactory, _env, _config, ct);

    private static string GuessContentType(string url)
    {
        if (url.EndsWith(".gif", StringComparison.OrdinalIgnoreCase)) return "image/gif";
        if (url.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)) return "image/webp";
        if (url.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || url.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)) return "image/jpeg";
        return "image/png";
    }
}
