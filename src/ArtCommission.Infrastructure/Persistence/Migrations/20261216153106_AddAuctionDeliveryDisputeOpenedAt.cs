using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArtCommission.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAuctionDeliveryDisputeOpenedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "DisputeOpenedAt",
                table: "AuctionDeliveries",
                type: "datetimeoffset",
                nullable: true);

            // Đơn đang khiếu nại dở từ trước chưa có mốc mở: lấy UpdatedAt (được đặt đúng lúc
            // người mua mở khiếu nại) để hạn 24 giờ và nhắc mỗi giờ vẫn tính đúng.
            migrationBuilder.Sql(
                "UPDATE AuctionDeliveries SET DisputeOpenedAt = UpdatedAt " +
                "WHERE DisputeOpenedAt IS NULL AND DisputeReason IS NOT NULL AND DisputeResolvedAt IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DisputeOpenedAt",
                table: "AuctionDeliveries");
        }
    }
}
