using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace iucs.ace.domain.Migrations
{
    /// <inheritdoc />
    public partial class AddLeadGroups : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "lead_group",
                table: "whats_app_campaigns",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "groups",
                table: "leads",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            // Leads imported from WhatsApp groups kept the group names only in their message.
            migrationBuilder.Sql("""
                UPDATE leads SET groups = substring(message from 23)
                WHERE source = 'whatsapp_group' AND groups IS NULL AND message LIKE 'From WhatsApp groups: %' AND length(message) <= 522
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "lead_group",
                table: "whats_app_campaigns");

            migrationBuilder.DropColumn(
                name: "groups",
                table: "leads");
        }
    }
}
