using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Sales.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPricingContext : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "pricing_context",
                schema: "sales",
                table: "sale_items",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "pricing_context",
                schema: "sales",
                table: "sale_items");
        }
    }
}
