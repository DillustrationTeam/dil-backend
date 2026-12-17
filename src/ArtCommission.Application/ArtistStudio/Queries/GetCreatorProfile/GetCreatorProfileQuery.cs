using ArtCommission.Application.ArtistStudio.DTOs;
using ArtCommission.Application.Common.Interfaces;
using ArtCommission.Domain.Entities.Identity;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.ArtistStudio.Queries.GetCreatorProfile;

public record GetCreatorProfileQuery(Guid UserId) : IRequest<(bool Success, CreatorProfileDto? Data, string[] Errors)>;

public class GetCreatorProfileQueryHandler : IRequestHandler<GetCreatorProfileQuery, (bool Success, CreatorProfileDto? Data, string[] Errors)>
{
    private readonly IApplicationDbContext _db;

    public GetCreatorProfileQueryHandler(IApplicationDbContext db)
    {
        _db = db;
    }

    public async Task<(bool Success, CreatorProfileDto? Data, string[] Errors)> Handle(GetCreatorProfileQuery request, CancellationToken cancellationToken)
    {
        var profile = await _db.Set<ArtCommission.Domain.Entities.ArtistStudio.CreatorProfile>()
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.UserId == request.UserId && !x.IsDeleted, cancellationToken);

        if (profile is null)
        {
            return (false, null, new[] { "Creator profile not found." });
        }

        var rating = (await CreatorRatingStats.LoadAsync(_db, cancellationToken)).GetValueOrDefault(profile.Id);
        var userTrust = await _db.Users
            .AsNoTracking()
            .Where(u => u.Id == profile.UserId)
            .Select(u => u.TrustScore)
            .FirstOrDefaultAsync(cancellationToken);
        return (true, new CreatorProfileDto(
            profile.Id,
            profile.UserId,
            profile.DisplayName,
            profile.Headline,
            profile.Bio,
            profile.Specialties,
            profile.Location,
            profile.WebsiteUrl,
            profile.BannerUrl,
            profile.IsAcceptingOrders,
            profile.IsApproved,
            rating.Average,
            rating.Count,
            profile.FollowerCount,
            profile.CreatedAt,
            profile.AvailableSlots,
            null,
            userTrust,
            TrustScoreTiers.GetTier(userTrust),
            TrustScoreTiers.GetTierLabel(userTrust),
            profile.CommissionSlots
        ), Array.Empty<string>());
    }
}
