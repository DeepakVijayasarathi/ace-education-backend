using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace iucs.ace.domain.Migrations
{
    /// <inheritdoc />
    public partial class AddInvoiceCurrencyRate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "inr_rate",
                table: "invoices",
                type: "numeric(14,6)",
                precision: 14,
                scale: 6,
                nullable: false,
                defaultValue: 1m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "inr_rate",
                table: "invoices");
        }
    }
}
