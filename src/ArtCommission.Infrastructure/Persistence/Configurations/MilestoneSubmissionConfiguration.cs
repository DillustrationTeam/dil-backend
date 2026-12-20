using ArtCommission.Domain.Entities.Commission;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArtCommission.Infrastructure.Persistence.Configurations;

public class MilestoneSubmissionConfiguration : IEntityTypeConfiguration<MilestoneSubmission>
{
    public void Configure(EntityTypeBuilder<MilestoneSubmission> builder)
    {
        builder.ToTable("MilestoneSubmissions");

        builder.HasKey(s => s.Id);

        builder.Property(s => s.Version)
            .IsRequired();

        builder.Property(s => s.Status)
            .HasConversion<string>()
            .HasMaxLength(50)
            .IsRequired();

        builder.Property(s => s.OriginalWipUrl)
            .HasMaxLength(500);

        builder.Property(s => s.WipPreviewUrl)
            .HasMaxLength(500);

        builder.Property(s => s.WatermarkedUrl)
            .HasMaxLength(500);

        builder.Property(s => s.CreatorNote)
            .HasMaxLength(2000);

        builder.Property(s => s.RevisionFeedback)
            .HasMaxLength(4000);

        builder.Property(s => s.RevisionFeedbackImageUrl)
            .HasMaxLength(500);

        builder.HasIndex(s => new { s.MilestoneId, s.Version })
            .IsUnique();

        builder.HasOne(s => s.Milestone)
            .WithMany(m => m.Submissions)
            .HasForeignKey(s => s.MilestoneId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
