using ArtCommission.Application.ArtistStudio.DTOs;
using ArtCommission.Application.ArtistStudio.Moderation;
using ArtCommission.Application.Common.Interfaces;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.ArtistStudio.Commands.UploadArtwork;

public record UploadArtworkCommand(
    Guid UserId,
    string Title,
    string? Description,
    string ImageUrl,
    string? ThumbnailUrl,
    bool IsAiGenerated = false,
    decimal? AiDetectionScore = null,
    IReadOnlyList<string>? Tags = null, Guid? CategoryId = null
) : IRequest<(bool Success, ArtworkDto? Data, string[] Errors)>;

public class UploadArtworkCommandValidator : AbstractValidator<UploadArtworkCommand>
{
    public UploadArtworkCommandValidator()
    {
        RuleFor(x => x.Title)
            .NotEmpty().WithMessage("Artwork title is required.")
            .MaximumLength(200).WithMessage("Artwork title must be 200 characters or fewer.");

        RuleFor(x => x.ImageUrl)
            .NotEmpty().WithMessage("Image URL is required.")
            .Must(url => url is not null && !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            .WithMessage("Data URLs are not supported. Upload the image file first.")
            .MaximumLength(500).WithMessage("Image URL must be 500 characters or fewer. Upload the image file first.");

        RuleFor(x => x.ThumbnailUrl)
            .Must(url => url is null || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            .WithMessage("Data URLs are not supported. Upload the thumbnail file first.")
            .MaximumLength(500).WithMessage("Thumbnail URL must be 500 characters or fewer. Upload the image file first.");

        RuleFor(x => x.Tags)
            .Must(tags => tags is null || tags.Count <= 10).WithMessage("You can assign up to 10 tags.");
        RuleForEach(x => x.Tags).NotEmpty().MaximumLength(50);
    }
}

public class UploadArtworkCommandHandler : IRequestHandler<UploadArtworkCommand, (bool Success, ArtworkDto? Data, string[] Errors)>
{
    private readonly IApplicationDbContext _db;
    private readonly IArtworkScanQueue? _scanQueue;

    public UploadArtworkCommandHandler(IApplicationDbContext db, IArtworkScanQueue? scanQueue = null)
    {
        _db = db;
        _scanQueue = scanQueue;
    }

    public async Task<(bool Success, ArtworkDto? Data, string[] Errors)> Handle(UploadArtworkCommand request, CancellationToken cancellationToken)
    {
        var validation = new UploadArtworkCommandValidator().Validate(request);
        if (!validation.IsValid)
        {
            return (false, null, validation.Errors.Select(e => e.ErrorMessage).ToArray());
        }

        ArtCommission.Domain.Entities.ArtistStudio.ArtworkCategory? category = null;
        if (request.CategoryId.HasValue && request.CategoryId.Value != Guid.Empty)
        {
            category = await _db.ArtworkCategories
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == request.CategoryId.Value && !c.IsDeleted && c.IsActive, cancellationToken);

            if (category is null)
            {
                return (false, null, new[] { "Danh mục tác phẩm không tồn tại hoặc đã ngừng hoạt động." });
            }
        }

        var profile = await _db.Set<ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile>()
            .FirstOrDefaultAsync(x => x.UserId == request.UserId && !x.IsDeleted, cancellationToken);

        if (profile is null)
        {
            var user = await _db.Set<ArtCommission.Domain.Entities.Identity.ApplicationUser>()
                .FirstOrDefaultAsync(x => x.Id == request.UserId, cancellationToken);

            profile = new ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile
            {
                UserId = request.UserId,
                DisplayName = string.IsNullOrWhiteSpace(user?.FullName) ? "Creator Studio" : user.FullName,
                Bio = "Digital Artist Studio",
                IsAcceptingOrders = true,
                IsApproved = true
            };

            _db.Set<ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile>().Add(profile);
            await _db.SaveChangesAsync(cancellationToken);
        }

        var previewReceipt = await _db.ArtworkWatermarkReceipts
            .FirstOrDefaultAsync(r =>
                r.ViewerUserId == request.UserId
                && r.WatermarkType == "DwtPublish"
                && r.Notes != null
                && r.Notes.StartsWith(request.ImageUrl + "\n"),
                cancellationToken);

        string masterImageUrl = request.ImageUrl;
        string? watermarkedUrl = null;
        if (previewReceipt?.Notes is { } notes)
        {
            var splitIdx = notes.IndexOf('\n');
            if (splitIdx >= 0 && splitIdx + 1 < notes.Length)
            {
                var pairedValue = notes[(splitIdx + 1)..].Trim();
                var isLegacyHttpUrl = pairedValue.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || pairedValue.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                    || pairedValue.StartsWith("/", StringComparison.Ordinal);

                if (isLegacyHttpUrl)
                {
                    // Định dạng cũ: dòng 1 = file gốc công khai, dòng 2 = URL preview
                    watermarkedUrl = pairedValue;
                }
                else if (!string.IsNullOrWhiteSpace(pairedValue))
                {
                    // Định dạng mới: dòng 1 = URL preview công khai, dòng 2 = private master key
                    masterImageUrl = pairedValue;
                    watermarkedUrl = request.ImageUrl;
                }
            }
        }

        var thumbnailUrl = !string.IsNullOrWhiteSpace(watermarkedUrl)
            && (string.IsNullOrWhiteSpace(request.ThumbnailUrl) || string.Equals(request.ThumbnailUrl, request.ImageUrl, StringComparison.Ordinal))
            ? watermarkedUrl
            : request.ThumbnailUrl;

        var artwork = new ArtCommission.Domain.Entities.ArtistStudio.Artwork
        {
            CreatorProfileId = profile.Id,
            Title = request.Title.Trim(),
            Description = request.Description,
            ImageUrl = masterImageUrl,
            ThumbnailUrl = thumbnailUrl,
            WatermarkedUrl = watermarkedUrl,
            CategoryId = category?.Id,
            Style = category?.Name,
            IsAiGenerated = request.IsAiGenerated,
            AiDetectionScore = null,
            ModerationStatus = "Pending",
            ViewCount = 0
        };

        _db.Set<ArtCommission.Domain.Entities.ArtistStudio.Artwork>().Add(artwork);
        if (previewReceipt is not null)
        {
            previewReceipt.ArtworkId = artwork.Id;
        }
        await _db.SaveChangesAsync(cancellationToken);

        if (request.Tags is { Count: > 0 })
        {
            foreach (var tagName in request.Tags.Select(tag => tag.Trim().TrimStart('#')).Where(tag => tag.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var tag = await _db.Set<ArtCommission.Domain.Entities.ArtistStudio.Tag>()
                    .FirstOrDefaultAsync(x => x.Name == tagName, cancellationToken);

                if (tag is null)
                {
                    tag = new ArtCommission.Domain.Entities.ArtistStudio.Tag
                    {
                        Name = tagName.Trim(),
                        IsAiGenerated = request.IsAiGenerated,
                    };
                    _db.Set<ArtCommission.Domain.Entities.ArtistStudio.Tag>().Add(tag);
                    await _db.SaveChangesAsync(cancellationToken);
                }

                _db.Set<ArtCommission.Domain.Entities.ArtistStudio.ArtworkTag>().Add(new ArtCommission.Domain.Entities.ArtistStudio.ArtworkTag
                {
                    ArtworkId = artwork.Id,
                    TagId = tag.Id
                });
            }

            await _db.SaveChangesAsync(cancellationToken);
        }

        // Đưa tác phẩm vào hàng đợi quét AI bất đồng bộ (SCR-20 / UC28)
        _scanQueue?.Enqueue(artwork.Id);

        return (true, new ArtworkDto(
            artwork.Id,
            artwork.CreatorProfileId,
            artwork.Title,
            artwork.Description,
            artwork.WatermarkedUrl ?? artwork.ImageUrl,
            artwork.WatermarkedUrl ?? artwork.ThumbnailUrl ?? artwork.ImageUrl,
            artwork.IsAiGenerated,
            artwork.AiDetectionScore,
            artwork.ModerationStatus,
            artwork.ViewCount,
            artwork.CreatedAt,
            (request.Tags ?? Array.Empty<string>()).Select(tag => tag.Trim().TrimStart('#')).Where(tag => tag.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        ) { Style = artwork.Style, CategoryId = artwork.CategoryId, CategoryName = category?.Name }, Array.Empty<string>());
    }
}
