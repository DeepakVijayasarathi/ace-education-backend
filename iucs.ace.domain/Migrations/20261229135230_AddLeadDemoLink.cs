using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace iucs.ace.domain.Migrations
{
    /// <inheritdoc />
    public partial class AddLeadDemoLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "child_name",
                table: "leads",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "demo_booking_id",
                table: "leads",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_leads_demo_booking_id",
                table: "leads",
                column: "demo_booking_id");

            migrationBuilder.AddForeignKey(
                name: "fk_leads_demo_bookings_demo_booking_id",
                table: "leads",
                column: "demo_booking_id",
                principalTable: "demo_bookings",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_leads_demo_bookings_demo_booking_id",
                table: "leads");

            migrationBuilder.DropIndex(
                name: "ix_leads_demo_booking_id",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "child_name",
                table: "leads");

            migrationBuilder.DropColumn(
                name: "demo_booking_id",
                table: "leads");
        }
    }
}
