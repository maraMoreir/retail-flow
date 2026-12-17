using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RetailFlow.Payments.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class OwedRefundResolution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "resolution",
                schema: "payments",
                table: "transactions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "resolved_by",
                schema: "payments",
                table: "transactions",
                type: "character varying(120)",
                maxLength: 120,
                nullable: true);

            // A concluded refund always says who and how.
            migrationBuilder.Sql("alter table payments.transactions add constraint transactions_resolution_ck check ((resolved_by is null) = (resolution is null));");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("alter table payments.transactions drop constraint if exists transactions_resolution_ck;");

            migrationBuilder.DropColumn(
                name: "resolution",
                schema: "payments",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "resolved_by",
                schema: "payments",
                table: "transactions");
        }
    }
}
