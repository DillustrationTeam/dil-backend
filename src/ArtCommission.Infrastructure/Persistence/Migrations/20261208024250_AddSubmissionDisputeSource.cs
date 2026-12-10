using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArtCommission.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSubmissionDisputeSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "SubmissionDisputes",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "User");

            // Backfill: các hồ sơ do hệ thống tự sinh trước đây chỉ nhận diện được qua tiền tố
            // "[Tự động]" trong Reason (được SubmitJuryScoreCommand ghi khi phát hiện chênh lệch điểm).
            // Dùng LEFT() + ESCAPE vì dấu "[" là ký tự đại diện trong mẫu LIKE của SQL Server.
            migrationBuilder.Sql(@"
UPDATE [SubmissionDisputes]
SET [Source] = N'System'
WHERE [Reason] IS NOT NULL
  AND LEFT(LTRIM([Reason]), 8) = N'[Tự động]';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Source",
                table: "SubmissionDisputes");
        }
    }
}
