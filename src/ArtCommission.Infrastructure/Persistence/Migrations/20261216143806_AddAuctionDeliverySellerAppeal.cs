using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace ArtCommission.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAuctionDeliverySellerAppeal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SellerAppealAt",
                table: "AuctionDeliveries",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAppealImageUrls",
                table: "AuctionDeliveries",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAppealReason",
                table: "AuctionDeliveries",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "SellerAppealResolvedAt",
                table: "AuctionDeliveries",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SellerAppealResolvedBy",
                table: "AuctionDeliveries",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAppealResolvedNote",
                table: "AuctionDeliveries",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAppealStatus",
                table: "AuctionDeliveries",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SellerAppealVideoUrl",
                table: "AuctionDeliveries",
                type: "nvarchar(max)",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "SellerAppealAt",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealImageUrls",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealReason",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealResolvedAt",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealResolvedBy",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealResolvedNote",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealStatus",
                table: "AuctionDeliveries");

            migrationBuilder.DropColumn(
                name: "SellerAppealVideoUrl",
                table: "AuctionDeliveries");
        }
    }
}
