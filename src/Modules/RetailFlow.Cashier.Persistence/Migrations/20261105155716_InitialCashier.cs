using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Cashier.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InitialCashier : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "cashier");

            migrationBuilder.CreateTable(
                name: "sessions",
                schema: "cashier",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    store_id = table.Column<Guid>(type: "uuid", nullable: false),
                    register_id = table.Column<string>(type: "text", nullable: false),
                    operator_id = table.Column<Guid>(type: "uuid", nullable: false),
                    business_date = table.Column<DateOnly>(type: "date", nullable: false),
                    opening_float = table.Column<decimal>(type: "numeric(15,2)", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    opened_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    auto_closed = table.Column<bool>(type: "boolean", nullable: false),
                    justification = table.Column<string>(type: "text", nullable: true),
                    counted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false),
                    expected_by_method = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("sessions_closed_ck", "(status in ('closed', 'reconciled')) = (closed_at is not null)");
                    table.CheckConstraint("sessions_status_ck", "status in ('open', 'closing', 'closed', 'reconciled')");
                });

            migrationBuilder.CreateTable(
                name: "closing_counts",
                schema: "cashier",
                columns: table => new
                {
                    payment_method = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false),
                    declared_amount = table.Column<decimal>(type: "numeric(15,2)", nullable: false),
                    expected_amount = table.Column<decimal>(type: "numeric(15,2)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_closing_counts", x => new { x.tenant_id, x.session_id, x.payment_method });
                    table.ForeignKey(
                        name: "FK_closing_counts_sessions_tenant_id_session_id",
                        columns: x => new { x.tenant_id, x.session_id },
                        principalSchema: "cashier",
                        principalTable: "sessions",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "movements",
                schema: "cashier",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    amount = table.Column<decimal>(type: "numeric(15,2)", nullable: false),
                    currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    authorized_by = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    session_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_movements", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("movements_amount_ck", "amount > 0");
                    table.CheckConstraint("movements_kind_ck", "kind in ('withdrawal', 'supply')");
                    table.ForeignKey(
                        name: "FK_movements_sessions_tenant_id_session_id",
                        columns: x => new { x.tenant_id, x.session_id },
                        principalSchema: "cashier",
                        principalTable: "sessions",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_movements_tenant_id_session_id",
                schema: "cashier",
                table: "movements",
                columns: new[] { "tenant_id", "session_id" });

            migrationBuilder.CreateIndex(
                name: "sessions_one_active_per_register_uk",
                schema: "cashier",
                table: "sessions",
                columns: new[] { "tenant_id", "store_id", "register_id" },
                unique: true,
                filter: "status in ('open', 'closing')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "closing_counts",
                schema: "cashier");

            migrationBuilder.DropTable(
                name: "movements",
                schema: "cashier");

            migrationBuilder.DropTable(
                name: "sessions",
                schema: "cashier");
        }
    }
}
