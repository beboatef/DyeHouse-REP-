using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace DyeHouseERP.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReversibleTransferAndAdjustmentCancellation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CancellationReason",
                table: "StockAdjustments",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAtUtc",
                table: "StockAdjustments",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelledBy",
                table: "StockAdjustments",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCancelled",
                table: "StockAdjustments",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CancellationReason",
                table: "CustomerTransfers",
                type: "nvarchar(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAtUtc",
                table: "CustomerTransfers",
                type: "datetime2",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelledBy",
                table: "CustomerTransfers",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsCancelled",
                table: "CustomerTransfers",
                type: "bit",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CancellationReason",
                table: "StockAdjustments");

            migrationBuilder.DropColumn(
                name: "CancelledAtUtc",
                table: "StockAdjustments");

            migrationBuilder.DropColumn(
                name: "CancelledBy",
                table: "StockAdjustments");

            migrationBuilder.DropColumn(
                name: "IsCancelled",
                table: "StockAdjustments");

            migrationBuilder.DropColumn(
                name: "CancellationReason",
                table: "CustomerTransfers");

            migrationBuilder.DropColumn(
                name: "CancelledAtUtc",
                table: "CustomerTransfers");

            migrationBuilder.DropColumn(
                name: "CancelledBy",
                table: "CustomerTransfers");

            migrationBuilder.DropColumn(
                name: "IsCancelled",
                table: "CustomerTransfers");
        }
    }
}
