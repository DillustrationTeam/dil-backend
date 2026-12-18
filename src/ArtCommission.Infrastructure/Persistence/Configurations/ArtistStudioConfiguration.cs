using ArtCommission.Domain.Entities.ArtistStudio;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArtCommission.Infrastructure.Persistence.Configurations;

public class CreatorProfileConfiguration : IEntityTypeConfiguration<CreatorProfile>
{
    public void Configure(EntityTypeBuilder<CreatorProfile> builder)
    {
        builder.ToTable("CreatorProfiles");
        builder.HasIndex(x => x.UserId).IsUnique();
        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Property(x => x.DisplayName).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Headline).HasMaxLength(200);
        builder.Property(x => x.Specialties).HasMaxLength(500);
        builder.Property(x => x.WebsiteUrl).HasMaxLength(500);
        builder.Property(x => x.BannerUrl).HasMaxLength(500);
        builder.Property(x => x.Location).HasMaxLength(200);
        builder.Property(x => x.IsAiVerified).HasDefaultValue(false);
        builder.Property(x => x.CommissionSlots).HasDefaultValue(0);
        builder.Property(x => x.CompletedOrdersCount).HasDefaultValue(0);
        builder.Property(x => x.RateCardJson);
        builder.Property(x => x.RatingAverage).HasPrecision(18, 2);
    }
}

public class ArtworkConfiguration : IEntityTypeConfiguration<Artwork>
{
    public void Configure(EntityTypeBuilder<Artwork> builder)
    {
        builder.ToTable("Artworks");
        builder.HasIndex(x => x.CreatorProfileId);
        builder.HasIndex(x => x.ModerationStatus);
        builder.HasOne(x => x.CreatorProfile)
            .WithMany(x => x.Artworks)
            .HasForeignKey(x => x.CreatorProfileId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.CategoryId);
        builder.HasOne(x => x.Category).WithMany(x => x.Artworks).HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.SetNull);
        builder.Property(x => x.Title).HasMaxLength(200).IsRequired();
        builder.Property(x => x.ImageUrl).HasMaxLength(500).IsRequired();
        builder.Property(x => x.ThumbnailUrl).HasMaxLength(500);
        builder.Property(x => x.WatermarkedUrl).HasMaxLength(500);
        builder.Property(x => x.Style).HasMaxLength(100);
        builder.Property(x => x.LikeCount).HasDefaultValue(0);
        builder.Property(x => x.ModerationStatus).HasMaxLength(20).HasDefaultValue("Pending");

        builder.Property(x => x.SafeScore).HasPrecision(5, 4);
        builder.Property(x => x.AdultScore).HasPrecision(5, 4);
        builder.Property(x => x.ViolenceScore).HasPrecision(5, 4);
        builder.Property(x => x.FlagReason).HasMaxLength(200);
        builder.Property(x => x.Resolution).HasMaxLength(50);
        builder.Property(x => x.ModerationNote).HasMaxLength(1000);
        builder.Property(x => x.AiDetectionScore).HasPrecision(5, 4);
        builder.Property(x => x.AiScanStatus).HasMaxLength(24).HasDefaultValue("Queued");
        builder.Property(x => x.AiScanImageUrl).HasMaxLength(500);
        builder.Property(x => x.AiScanError).HasMaxLength(300);
        builder.Property(x => x.AiScanProvider).HasMaxLength(50);
        builder.Property(x => x.AiScanModel).HasMaxLength(100);
        builder.Property(x => x.AiScanUpdatedAt).IsConcurrencyToken();
        builder.Property(x => x.StartingPrice).HasPrecision(18, 2);

        builder.Ignore(x => x.AutoWatermarkEnabled);
        builder.Ignore(x => x.AutoTaggingEnabled);
    }
}

public class ArtworkCategoryConfiguration : IEntityTypeConfiguration<ArtworkCategory>
{
    public void Configure(EntityTypeBuilder<ArtworkCategory> builder)
    {
        builder.ToTable("ArtworkCategories");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Name).HasMaxLength(100).IsRequired();
        builder.Property(x => x.Slug).HasMaxLength(120).IsRequired();
        builder.Property(x => x.Description).HasMaxLength(500);
        builder.Property(x => x.DisplayOrder).HasDefaultValue(0);
        builder.Property(x => x.IsActive).HasDefaultValue(true);
        builder.HasIndex(x => x.Name).IsUnique();
        builder.HasIndex(x => x.Slug).IsUnique();
        builder.HasIndex(x => x.DisplayOrder);
    }
}

public class TagConfiguration : IEntityTypeConfiguration<Tag>
{
    public void Configure(EntityTypeBuilder<Tag> builder)
    {
        builder.ToTable("Tags");
        builder.HasIndex(x => x.Name).IsUnique();
        builder.Property(x => x.Name).HasMaxLength(50).IsRequired();
    }
}

public class ArtworkTagConfiguration : IEntityTypeConfiguration<ArtworkTag>
{
    public void Configure(EntityTypeBuilder<ArtworkTag> builder)
    {
        builder.ToTable("ArtworkTags");
        builder.HasKey(x => new { x.ArtworkId, x.TagId });
        builder.HasOne(x => x.Artwork)
            .WithMany(x => x.ArtworkTags)
            .HasForeignKey(x => x.ArtworkId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(x => x.Tag)
            .WithMany(x => x.ArtworkTags)
            .HasForeignKey(x => x.TagId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class FollowConfiguration : IEntityTypeConfiguration<Follow>
{
    public void Configure(EntityTypeBuilder<Follow> builder)
    {
        builder.ToTable("Follows");
        builder.HasKey(x => new { x.FollowerUserId, x.CreatorProfileId });
        builder.HasOne(x => x.CreatorProfile)
            .WithMany()
            .HasForeignKey(x => x.CreatorProfileId)
            .OnDelete(DeleteBehavior.Cascade);

        // PHẢI là NoAction, KHÔNG được Cascade:
        // Users → CreatorProfiles → Follows và Users → Follows là HAI đường cascade
        // cùng trỏ về bảng Follows ⇒ SQL Server chặn tạo FK
        // ("may cause cycles or multiple cascade paths", lỗi 1785).
        builder.HasOne(x => x.Follower)
            .WithMany()
            .HasForeignKey(x => x.FollowerUserId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public class ArtworkFavoriteConfiguration : IEntityTypeConfiguration<ArtworkFavorite>
{
    public void Configure(EntityTypeBuilder<ArtworkFavorite> builder)
    {
        builder.ToTable("ArtworkFavorites");
        builder.HasKey(x => new { x.UserId, x.ArtworkId });
        builder.HasOne(x => x.Artwork)
            .WithMany()
            .HasForeignKey(x => x.ArtworkId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class ArtworkCommentConfiguration : IEntityTypeConfiguration<ArtworkComment>
{
    public void Configure(EntityTypeBuilder<ArtworkComment> builder)
    {
        builder.ToTable("ArtworkComments");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Body).HasMaxLength(1000).IsRequired();
        builder.HasOne(x => x.Artwork)
            .WithMany()
            .HasForeignKey(x => x.ArtworkId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class PersonalCollectionConfiguration : IEntityTypeConfiguration<PersonalCollection>
{
    public void Configure(EntityTypeBuilder<PersonalCollection> builder)
    {
        builder.ToTable("PersonalCollections");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Name).HasMaxLength(100).IsRequired();
        builder.HasMany(x => x.CollectionArtworks)
            .WithOne(x => x.Collection)
            .HasForeignKey(x => x.CollectionId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class CollectionArtworkConfiguration : IEntityTypeConfiguration<CollectionArtwork>
{
    public void Configure(EntityTypeBuilder<CollectionArtwork> builder)
    {
        builder.ToTable("CollectionArtworks");
        builder.HasKey(x => new { x.CollectionId, x.ArtworkId });
        builder.HasOne(x => x.Collection)
            .WithMany(x => x.CollectionArtworks)
            .HasForeignKey(x => x.CollectionId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.HasOne(x => x.Artwork)
            .WithMany()
            .HasForeignKey(x => x.ArtworkId)
            .OnDelete(DeleteBehavior.NoAction);
    }
}

public class CommissionServiceConfiguration : IEntityTypeConfiguration<CommissionService>
{
    public void Configure(EntityTypeBuilder<CommissionService> builder)
    {
        builder.ToTable("CommissionServices");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Title).HasMaxLength(150).IsRequired();
        builder.Property(x => x.StartingPrice).HasPrecision(18, 2);
        builder.HasOne(x => x.CreatorProfile)
            .WithMany()
            .HasForeignKey(x => x.CreatorProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class CreatorReviewConfiguration : IEntityTypeConfiguration<CreatorReview>
{
    public void Configure(EntityTypeBuilder<CreatorReview> builder)
    {
        builder.ToTable("CreatorReviews");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Comment).HasMaxLength(1000);
        builder.Property(x => x.Source).HasMaxLength(32);
        // Một người mua chỉ được đánh giá người bán MỘT lần cho mỗi phiên đấu giá.
        builder.HasIndex(x => new { x.AuctionId, x.ReviewerUserId })
            .IsUnique()
            .HasFilter("[AuctionId] IS NOT NULL AND [IsDeleted] = 0");
        // Đánh giá người bán không có hồ sơ nghệ sĩ: CreatorProfileId null, gắn theo SellerUserId.
        builder.HasIndex(x => x.SellerUserId);
        builder.HasOne(x => x.CreatorProfile)
            .WithMany()
            .HasForeignKey(x => x.CreatorProfileId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public class CreatorTermsConfiguration : IEntityTypeConfiguration<CreatorTerms>
{
    public void Configure(EntityTypeBuilder<CreatorTerms> builder)
    {
        builder.Property(x => x.CommercialLicenseMultiplier).HasPrecision(18, 2);
        builder.Property(x => x.AllowAiReferenceSketch).HasDefaultValue(false);
    }
}

public class ArtworkWatermarkReceiptConfiguration : IEntityTypeConfiguration<ArtworkWatermarkReceipt>
{
    public void Configure(EntityTypeBuilder<ArtworkWatermarkReceipt> builder)
    {
        builder.ToTable("ArtworkWatermarkReceipts");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.ReceiptToken).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.ReceiptToken).IsUnique();

        builder.HasIndex(x => x.ArtworkId);
        builder.HasIndex(x => x.CommissionId);
        builder.HasIndex(x => x.FileSha256);
        builder.HasIndex(x => x.VisualHash);
        builder.HasIndex(x => x.ViewerUserId);
        builder.HasIndex(x => x.CreatedAt);

        builder.Property(x => x.FileSha256).HasMaxLength(128);
        builder.Property(x => x.FileName).HasMaxLength(256);
        builder.Property(x => x.IpAddress).HasMaxLength(64).IsRequired();
        builder.Property(x => x.ViewerEmail).HasMaxLength(256);
        builder.Property(x => x.ViewerName).HasMaxLength(256);
        builder.Property(x => x.UserAgent).HasMaxLength(500);
        builder.Property(x => x.SessionId).HasMaxLength(128);
        builder.Property(x => x.WatermarkType).HasMaxLength(50).HasDefaultValue("DwtForensic");
        builder.Property(x => x.Status).HasMaxLength(50).HasDefaultValue("Active");
        builder.Property(x => x.Notes).HasMaxLength(1000);

        builder.HasOne(x => x.Artwork)
            .WithMany()
            .HasForeignKey(x => x.ArtworkId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}

public class ArtworkSecurityEventConfiguration : IEntityTypeConfiguration<ArtworkSecurityEvent>
{
    public void Configure(EntityTypeBuilder<ArtworkSecurityEvent> builder)
    {
        builder.ToTable("ArtworkSecurityEvents");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.EventType).HasMaxLength(64).IsRequired();
        builder.Property(x => x.Source).HasMaxLength(64).IsRequired();
        builder.Property(x => x.IpAddress).HasMaxLength(64).IsRequired();

        builder.HasIndex(x => x.TargetId);
        builder.HasIndex(x => x.ArtworkId);
        builder.HasIndex(x => x.UserId);
        builder.HasIndex(x => x.EventType);
        builder.HasIndex(x => x.CreatedAt);

        builder.HasOne(x => x.Artwork)
            .WithMany()
            .HasForeignKey(x => x.ArtworkId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
