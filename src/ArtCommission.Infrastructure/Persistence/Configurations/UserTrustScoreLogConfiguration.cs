using ArtCommission.Domain.Entities.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace ArtCommission.Infrastructure.Persistence.Configurations;

public class UserTrustScoreLogConfiguration : IEntityTypeConfiguration<UserTrustScoreLog>
{
    public void Configure(EntityTypeBuilder<UserTrustScoreLog> builder)
    {
        builder.ToTable("UserTrustScoreLogs");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.ReasonCode)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.Reason)
            .IsRequired()
            .HasMaxLength(1000);

        builder.Property(x => x.SourceType)
            .HasMaxLength(64);

        builder.Property(x => x.AutoPenaltyAction)
            .HasMaxLength(64);

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(x => new { x.UserId, x.CreatedAt });
        builder.HasIndex(x => x.ReasonCode);
    }
}
