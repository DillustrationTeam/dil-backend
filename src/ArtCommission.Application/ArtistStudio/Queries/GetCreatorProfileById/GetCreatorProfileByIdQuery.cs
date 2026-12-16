using ArtCommission.Application.ArtistStudio.DTOs;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Entities.Identity;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.ArtistStudio.Queries.GetCreatorProfileById;

public record GetCreatorProfileByIdQuery(Guid ProfileId) : IRequest<(bool Success, CreatorProfileDto? Data, string[] Errors)>;

public class GetCreatorProfileByIdQueryHandler : IRequestHandler<GetCreatorProfileByIdQuery, (bool Success, CreatorProfileDto? Data, string[] Errors)>
{
    private readonly IApplicationDbContext _db;

    public GetCreatorProfileByIdQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<(bool Success, CreatorProfileDto? Data, string[] Errors)> Handle(GetCreatorProfileByIdQuery request, CancellationToken cancellationToken)
    {
        var profile = await _db.Set<ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.Id == request.ProfileId && !x.IsDeleted, cancellationToken);

        if (profile is null)
        {
            return (false, null, new[] { "Creator profile not found." });
        }

        var rating = (await CreatorRatingStats.LoadAsync(_db, cancellationToken)).GetValueOrDefault(profile.Id);
        var userMedia = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == profile.UserId)
            .Select(u => new { u.AvatarUrl, u.CoverUrl, u.TrustScore })
            .FirstOrDefaultAsync(cancellationToken);
        var trustScore = userMedia?.TrustScore ?? 100;
        return (true, new CreatorProfileDto(
            profile.Id,
            profile.UserId,
            profile.DisplayName,
            profile.Headline,
            profile.Bio,
            profile.Specialties,
            profile.Location,
            profile.WebsiteUrl,
            profile.BannerUrl ?? userMedia?.CoverUrl,
            profile.IsAcceptingOrders,
            profile.IsApproved,
            rating.Average,
            rating.Count,
            profile.FollowerCount,
            profile.CreatedAt,
            profile.AvailableSlots,
            userMedia?.AvatarUrl,
            trustScore,
            TrustScoreTiers.GetTier(trustScore),
            TrustScoreTiers.GetTierLabel(trustScore),
            profile.CommissionSlots
        ), Array.Empty<string>());
    }
}
