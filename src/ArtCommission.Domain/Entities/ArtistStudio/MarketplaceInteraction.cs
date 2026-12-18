using ArtCommission.Domain.Common;

namespace ArtCommission.Domain.Entities.ArtistStudio;

public class ArtworkFavorite
{
    public Guid UserId { get; set; }
    public Guid ArtworkId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public Artwork? Artwork { get; set; }
}

public class ArtworkComment : BaseEntity
{
    public Guid ArtworkId { get; set; }
    public Guid UserId { get; set; }
    public string Body { get; set; } = string.Empty;
    public Artwork? Artwork { get; set; }
}

public class PersonalCollection : BaseEntity
{
    public Guid OwnerUserId { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsPublic { get; set; }
    public ICollection<CollectionArtwork> CollectionArtworks { get; set; } = new List<CollectionArtwork>();
}

public class CollectionArtwork
{
    public Guid CollectionId { get; set; }
    public Guid ArtworkId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public PersonalCollection? Collection { get; set; }
    public Artwork? Artwork { get; set; }
}

public class CommissionService : BaseEntity
{
    public Guid CreatorProfileId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public decimal StartingPrice { get; set; }
    public int DeliveryDays { get; set; }
    public int MaxRevisions { get; set; }
    public bool IsActive { get; set; } = true;
    public CreatorProfile? CreatorProfile { get; set; }
}

public class CreatorReview : BaseEntity
{
    /// <summary>
    /// Hồ sơ nghệ sĩ được đánh giá. Null khi đánh giá một người bán đấu giá không phải họa sĩ
    /// (chủ tranh bình thường bán lại tranh) — khi đó đánh giá gắn với <see cref="SellerUserId"/>.
    /// </summary>
    public Guid? CreatorProfileId { get; set; }

    /// <summary>Người bán được đánh giá khi họ không có hồ sơ nghệ sĩ (null nếu đánh giá theo hồ sơ).</summary>
    public Guid? SellerUserId { get; set; }

    public Guid ReviewerUserId { get; set; }
    public int Rating { get; set; }
    public string? Comment { get; set; }

    /// <summary>
    /// Phiên đấu giá phát sinh đánh giá (nếu có). Đánh giá sau khiếu nại giao nhận được gắn với
    /// phiên để chặn việc một người mua spam nhiều đánh giá cho cùng một giao dịch.
    /// </summary>
    public Guid? AuctionId { get; set; }

    /// <summary>Nguồn đánh giá: <c>auction</c> | <c>commission</c> | <c>manual</c>.</summary>
    public string? Source { get; set; }

    public CreatorProfile? CreatorProfile { get; set; }
}
