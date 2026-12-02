using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Sales.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddExchangeId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "exchange_id",
                schema: "sales",
                table: "sales",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "sales_exchange_ix",
                schema: "sales",
                table: "sales",
                columns: new[] { "tenant_id", "exchange_id" },
                filter: "exchange_id is not null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "sales_exchange_ix",
                schema: "sales",
                table: "sales");

            migrationBuilder.DropColumn(
                name: "exchange_id",
                schema: "sales",
                table: "sales");
        }
    }
}
