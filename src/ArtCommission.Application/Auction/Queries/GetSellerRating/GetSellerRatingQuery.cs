using ArtCommission.Application.Common.Interfaces;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.Auction.Queries.GetSellerRating;

/// <summary>
/// Điểm đánh giá công khai của một người bán (popover khi rê chuột ở trang đấu giá).
/// Gom cả đánh giá theo hồ sơ nghệ sĩ lẫn đánh giá theo tài khoản người bán — chủ tranh
/// không phải họa sĩ (CreatorReview.CreatorProfileId null, SellerUserId = người bán).
/// </summary>
public sealed record GetSellerRatingQuery(Guid SellerId)
    : IRequest<(bool Success, SellerRatingDto? Data, string[] Errors)>;

public sealed record SellerRatingDto(Guid SellerId, decimal AverageRating, int ReviewCount);

public sealed class GetSellerRatingQueryHandler
    : IRequestHandler<GetSellerRatingQuery, (bool, SellerRatingDto?, string[])>
{
    private readonly IApplicationDbContext _db;

    public GetSellerRatingQueryHandler(IApplicationDbContext db) => _db = db;

    public async Task<(bool, SellerRatingDto?, string[])> Handle(
        GetSellerRatingQuery request,
        CancellationToken cancellationToken)
    {
        if (request.SellerId == Guid.Empty)
        {
            return (false, null, ["Thiếu mã người bán."]);
        }

        var profileId = await _db.CreatorProfiles.AsNoTracking()
            .Where(p => p.UserId == request.SellerId && !p.IsDeleted)
            .Select(p => (Guid?)p.Id)
            .FirstOrDefaultAsync(cancellationToken);

        var ratings = await _db.CreatorReviews.AsNoTracking()
            .Where(r => !r.IsDeleted
                        && ((profileId != null && r.CreatorProfileId == profileId)
                            || r.SellerUserId == request.SellerId))
            .Select(r => r.Rating)
            .ToListAsync(cancellationToken);

        var average = ratings.Count == 0
            ? 0m
            : Math.Round((decimal)ratings.Average(), 2);

        return (true, new SellerRatingDto(request.SellerId, average, ratings.Count), []);
    }
}
