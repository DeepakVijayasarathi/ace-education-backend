using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace iucs.ace.domain.Migrations
{
    /// <inheritdoc />
    public partial class AddBatchOwnerAndTeacherDetails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "owner_name",
                table: "batches",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "payment_alert_session_count",
                table: "batches",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "teacher_details",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    teacher_profile_id = table.Column<Guid>(type: "uuid", nullable: true),
                    full_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    guardian_name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: true),
                    city = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    postal_address = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    aadhaar_cipher = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    aadhaar_file_key = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    aadhaar_file_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    aadhaar_content_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    working_hours_json = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    consent_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    updated_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_teacher_details", x => x.id);
                    table.ForeignKey(
                        name: "fk_teacher_details_teacher_profiles_teacher_profile_id",
                        column: x => x.teacher_profile_id,
                        principalTable: "teacher_profiles",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_teacher_details_phone",
                table: "teacher_details",
                column: "phone");

            migrationBuilder.CreateIndex(
                name: "ix_teacher_details_teacher_profile_id",
                table: "teacher_details",
                column: "teacher_profile_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "teacher_details");

            migrationBuilder.DropColumn(
                name: "owner_name",
                table: "batches");

            migrationBuilder.DropColumn(
                name: "payment_alert_session_count",
                table: "batches");
        }
    }
}
