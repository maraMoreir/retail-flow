using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Sales.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDayAudits : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "day_audits",
                schema: "sales",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    store_count = table.Column<int>(type: "integer", nullable: false),
                    store_total = table.Column<decimal>(type: "numeric(15,2)", nullable: false),
                    cloud_count = table.Column<int>(type: "integer", nullable: false),
                    cloud_total = table.Column<decimal>(type: "numeric(15,2)", nullable: false),
                    status = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    findings = table.Column<string>(type: "jsonb", nullable: false),
                    audited_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_day_audits", x => new { x.tenant_id, x.store_id, x.business_date });
                    table.CheckConstraint("day_audits_status_ck", "status in ('matched', 'diverged')");
                });

            migrationBuilder.CreateIndex(
                name: "day_audits_diverged_ix",
                schema: "sales",
                table: "day_audits",
                columns: new[] { "tenant_id", "business_date" },
                filter: "status = 'diverged'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "day_audits",
                schema: "sales");
        }
    }
}
