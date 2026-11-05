using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.StoreCatalog.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialStoreCatalog : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "store_catalog");

            migrationBuilder.CreateSequence(
                name: "change_seq",
                schema: "store_catalog");

            migrationBuilder.CreateTable(
                name: "price_rules",
                schema: "store_catalog",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<string>(type: "text", nullable: false),
                    product_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    price = table.Column<decimal>(type: "numeric(21,10)", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    valid_to = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    source = table.Column<string>(type: "text", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    change_seq = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_price_rules", x => new { x.tenant_id, x.id });
                });

            migrationBuilder.CreateTable(
                name: "products",
                schema: "store_catalog",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    product_id = table.Column<Guid>(type: "uuid", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    gtin = table.Column<string>(type: "text", nullable: true),
                    ncm = table.Column<string>(type: "text", nullable: true),
                    cest = table.Column<string>(type: "text", nullable: true),
                    unit = table.Column<string>(type: "text", nullable: false),
                    tax = table.Column<string>(type: "jsonb", nullable: true),
                    source = table.Column<string>(type: "text", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    change_seq = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_products", x => new { x.tenant_id, x.code });
                });

            migrationBuilder.CreateIndex(
                name: "price_rules_feed_ix",
                schema: "store_catalog",
                table: "price_rules",
                columns: new[] { "tenant_id", "change_seq" });

            migrationBuilder.CreateIndex(
                name: "products_feed_ix",
                schema: "store_catalog",
                table: "products",
                columns: new[] { "tenant_id", "change_seq" });

            migrationBuilder.CreateIndex(
                name: "products_id_uk",
                schema: "store_catalog",
                table: "products",
                columns: new[] { "tenant_id", "product_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "price_rules",
                schema: "store_catalog");

            migrationBuilder.DropTable(
                name: "products",
                schema: "store_catalog");

            migrationBuilder.DropSequence(
                name: "change_seq",
                schema: "store_catalog");
        }
    }
}
