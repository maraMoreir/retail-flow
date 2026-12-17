using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.StoreCatalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class CatalogReadingOrder : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "source_at",
                schema: "store_catalog",
                table: "products",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "source_at",
                schema: "store_catalog",
                table: "price_rules",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "source_at",
                schema: "store_catalog",
                table: "products");

            migrationBuilder.DropColumn(
                name: "source_at",
                schema: "store_catalog",
                table: "price_rules");
        }
    }
}
