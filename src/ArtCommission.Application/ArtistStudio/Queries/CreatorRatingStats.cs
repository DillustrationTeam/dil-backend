using ArtCommission.Application.Common.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace ArtCommission.Application.ArtistStudio.Queries;

public static class CreatorRatingStats
{
    public static async Task<Dictionary<Guid, (decimal Average, int Count)>> LoadAsync(IApplicationDbContext db, CancellationToken ct)
    {
        // CreatorProfileId null = đánh giá người bán không có hồ sơ nghệ sĩ → không tính vào điểm hồ sơ.
        var direct = await db.CreatorReviews.AsNoTracking()
            .Where(r => !r.IsDeleted && r.CreatorProfileId != null)
            .Select(r => new { CreatorId = r.CreatorProfileId!.Value, r.Rating }).ToListAsync(ct);
        var commissions = await db.Reviews.AsNoTracking().Where(r => !r.IsDeleted && r.IsVisible && !r.Commission.IsDeleted)
            .Select(r => new { CreatorId = r.Commission.CreatorId, r.Rating }).ToListAsync(ct);
        return direct.Concat(commissions).GroupBy(r => r.CreatorId)
            .ToDictionary(g => g.Key, g => (g.Average(r => (decimal)r.Rating), g.Count()));
    }
}
