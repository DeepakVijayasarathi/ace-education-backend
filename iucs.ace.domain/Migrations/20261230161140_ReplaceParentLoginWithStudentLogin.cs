using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace iucs.ace.domain.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceParentLoginWithStudentLogin : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "student_profiles",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    referral_code = table.Column<string>(type: "character varying(12)", maxLength: 12, nullable: true),
                    address = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    guardian_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    guardian_email = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    guardian_phone = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    enrollment_form_completed = table.Column<bool>(type: "boolean", nullable: false),
                    terms_accepted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    payment_account_id = table.Column<Guid>(type: "uuid", nullable: true),
                    created_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    updated_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    is_deleted = table.Column<bool>(type: "boolean", nullable: false),
                    deleted_at_utc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_student_profiles", x => x.id);
                    table.ForeignKey(
                        name: "fk_student_profiles_payment_accounts_payment_account_id",
                        column: x => x.payment_account_id,
                        principalTable: "payment_accounts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_student_profiles_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddColumn<string>(
                name: "guardian_email",
                table: "enrollment_forms",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "guardian_name",
                table: "enrollment_forms",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "guardian_phone",
                table: "enrollment_forms",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "student_profile_id",
                table: "enrollment_forms",
                type: "uuid",
                nullable: true);

            migrationBuilder.DropForeignKey(
                name: "fk_bulk_email_replies_users_parent_user_id",
                table: "bulk_email_replies");

            migrationBuilder.DropForeignKey(
                name: "fk_children_parent_profiles_parent_profile_id",
                table: "children");

            migrationBuilder.DropForeignKey(
                name: "fk_enrollment_forms_parent_profiles_parent_profile_id",
                table: "enrollment_forms");

            migrationBuilder.DropForeignKey(
                name: "fk_fee_suspensions_parent_profiles_parent_profile_id",
                table: "fee_suspensions");

            migrationBuilder.DropForeignKey(
                name: "fk_invoices_parent_profiles_parent_profile_id",
                table: "invoices");

            migrationBuilder.DropForeignKey(
                name: "fk_parent_feedbacks_users_parent_user_id",
                table: "parent_feedbacks");

            migrationBuilder.DropForeignKey(
                name: "fk_resource_accesses_parent_profiles_parent_profile_id",
                table: "resource_accesses");

            migrationBuilder.DropForeignKey(
                name: "fk_resource_folder_accesses_parent_profiles_parent_profile_id",
                table: "resource_folder_accesses");

            migrationBuilder.DropForeignKey(
                name: "fk_subscriptions_parent_profiles_parent_profile_id",
                table: "subscriptions");

            migrationBuilder.DropForeignKey(
                name: "fk_support_tickets_users_parent_user_id",
                table: "support_tickets");

            migrationBuilder.DropIndex(
                name: "ix_enrollment_forms_parent_profile_id",
                table: "enrollment_forms");

            migrationBuilder.DropIndex(
                name: "ix_children_parent_profile_id",
                table: "children");

            // One login per child. The generated PINs are random and shown to nobody: a student can
            // sign in only after staff send credentials. Old parent logins are retired, not deleted,
            // because audit and notification rows still reference them.
            migrationBuilder.Sql(@"
CREATE EXTENSION IF NOT EXISTS pgcrypto;

CREATE TEMP TABLE student_map ON COMMIT DROP AS
SELECT c.id AS child_id, pp.id AS parent_profile_id, pp.user_id AS parent_user_id,
       gen_random_uuid() AS new_user_id, gen_random_uuid() AS new_profile_id,
       row_number() OVER w = 1 AS is_primary,
       count(*) OVER (PARTITION BY pp.id) AS siblings
FROM children c
JOIN parent_profiles pp ON pp.id = c.parent_profile_id
WINDOW w AS (PARTITION BY pp.id ORDER BY c.is_deleted, c.created_at_utc, c.id);

-- Cost 4 is enough: the value is 24 random bytes nobody holds, and cost 10 took 16s for 309
-- students, too near the 30s command limit. A real PIN replaces it when the login is sent.
INSERT INTO users (id, email, pin_hash, first_name, last_name, phone, role, status,
                   time_zone_id, created_at_utc, is_deleted, deleted_at_utc, failed_login_attempts)
SELECT m.new_user_id,
       'ace-' || left(replace(gen_random_uuid()::text, '-', ''), 8) || '@no-email.invalid',
       crypt(encode(gen_random_bytes(24), 'hex'), gen_salt('bf', 4)),
       c.first_name, c.last_name, pu.phone, 'Student', pu.status, pu.time_zone_id, now(),
       c.is_deleted OR pu.is_deleted, COALESCE(c.deleted_at_utc, pu.deleted_at_utc), 0
FROM student_map m
JOIN children c ON c.id = m.child_id
JOIN users pu ON pu.id = m.parent_user_id;

INSERT INTO student_profiles (id, user_id, referral_code, address, guardian_name, guardian_email,
                              guardian_phone, enrollment_form_completed, terms_accepted_at_utc,
                              payment_account_id, created_at_utc, updated_at_utc, is_deleted, deleted_at_utc)
SELECT m.new_profile_id, m.new_user_id, CASE WHEN m.is_primary THEN pp.referral_code END, pp.address,
       left(trim(pu.first_name || ' ' || pu.last_name), 200),
       CASE WHEN pu.email NOT ILIKE '%@no-email.invalid' THEN pu.email END,
       pu.phone, pp.enrollment_form_completed, pp.terms_accepted_at_utc, pp.payment_account_id,
       pp.created_at_utc, pp.updated_at_utc,
       c.is_deleted OR pp.is_deleted, COALESCE(c.deleted_at_utc, pp.deleted_at_utc)
FROM student_map m
JOIN children c ON c.id = m.child_id
JOIN parent_profiles pp ON pp.id = m.parent_profile_id
JOIN users pu ON pu.id = m.parent_user_id;

UPDATE children c SET parent_profile_id = m.new_profile_id FROM student_map m WHERE m.child_id = c.id;

UPDATE enrollment_forms f
SET guardian_name = left(trim(pu.first_name || ' ' || pu.last_name), 200),
    guardian_email = CASE WHEN pu.email NOT ILIKE '%@no-email.invalid' THEN pu.email END,
    guardian_phone = pu.phone
FROM parent_profiles pp JOIN users pu ON pu.id = pp.user_id
WHERE pp.id = f.parent_profile_id;
UPDATE enrollment_forms f SET student_profile_id = m.new_profile_id FROM student_map m WHERE m.child_id = f.child_id;

UPDATE leads l SET referrer_parent_profile_id = m.new_profile_id
FROM student_map m WHERE m.parent_profile_id = l.referrer_parent_profile_id AND m.is_primary;

INSERT INTO resource_accesses (id, created_at_utc, deleted_at_utc, granted_by, is_deleted, parent_profile_id, resource_id, updated_at_utc, visible_on_dashboard)
SELECT gen_random_uuid(), r.created_at_utc, r.deleted_at_utc, r.granted_by, r.is_deleted, m.new_profile_id, r.resource_id, r.updated_at_utc, r.visible_on_dashboard FROM resource_accesses r JOIN student_map m ON m.parent_profile_id = r.parent_profile_id;
DELETE FROM resource_accesses r USING parent_profiles pp WHERE pp.id = r.parent_profile_id;
INSERT INTO resource_folder_accesses (id, created_at_utc, deleted_at_utc, folder_id, granted_by, is_deleted, parent_profile_id, updated_at_utc)
SELECT gen_random_uuid(), r.created_at_utc, r.deleted_at_utc, r.folder_id, r.granted_by, r.is_deleted, m.new_profile_id, r.updated_at_utc FROM resource_folder_accesses r JOIN student_map m ON m.parent_profile_id = r.parent_profile_id;
DELETE FROM resource_folder_accesses r USING parent_profiles pp WHERE pp.id = r.parent_profile_id;

UPDATE subscriptions t SET parent_profile_id = m.new_profile_id FROM student_map m WHERE m.child_id = t.child_id;

DO $$
DECLARE t text; n bigint;
BEGIN
    FOREACH t IN ARRAY ARRAY['invoices', 'fee_suspensions'] LOOP
        EXECUTE format('UPDATE %I x SET parent_profile_id = m.new_profile_id FROM student_map m
            WHERE m.parent_profile_id = x.parent_profile_id
              AND (m.child_id = x.child_id OR (x.child_id IS NULL AND m.siblings = 1))', t);
    END LOOP;
    FOREACH t IN ARRAY ARRAY['parent_feedbacks', 'support_tickets'] LOOP
        EXECUTE format('UPDATE %I x SET parent_user_id = m.new_user_id FROM student_map m
            WHERE m.parent_user_id = x.parent_user_id
              AND (m.child_id = x.child_id OR (x.child_id IS NULL AND m.siblings = 1))', t);
    END LOOP;
    UPDATE bulk_email_replies x SET parent_user_id = m.new_user_id FROM student_map m
        WHERE m.parent_user_id = x.parent_user_id AND m.siblings = 1;

    FOREACH t IN ARRAY ARRAY['children', 'invoices', 'fee_suspensions', 'subscriptions'] LOOP
        EXECUTE format('SELECT count(*) FROM %I x WHERE NOT EXISTS
            (SELECT 1 FROM student_profiles sp WHERE sp.id = x.parent_profile_id)', t) INTO n;
        IF n > 0 THEN
            RAISE EXCEPTION '% rows in % cannot be matched to one student; assign them to a child first.', n, t;
        END IF;
    END LOOP;
    FOREACH t IN ARRAY ARRAY['parent_feedbacks', 'support_tickets', 'bulk_email_replies'] LOOP
        EXECUTE format('SELECT count(*) FROM %I x JOIN users u ON u.id = x.parent_user_id
            WHERE u.role = ''Parent''', t) INTO n;
        IF n > 0 THEN
            RAISE EXCEPTION '% rows in % cannot be matched to one student; assign them to a child first.', n, t;
        END IF;
    END LOOP;
END $$;

UPDATE users SET role = 'Student', status = 'Inactive', is_deleted = TRUE,
                 deleted_at_utc = COALESCE(deleted_at_utc, now()), pin_encrypted = NULL
WHERE role = 'Parent';
");

            migrationBuilder.DropTable(
                name: "parent_profiles");

            migrationBuilder.DropColumn(
                name: "parent_profile_id",
                table: "enrollment_forms");

            migrationBuilder.RenameColumn(
                name: "parent_user_id",
                table: "support_tickets",
                newName: "student_user_id");

            migrationBuilder.RenameIndex(
                name: "ix_support_tickets_parent_user_id_last_activity_at_utc",
                table: "support_tickets",
                newName: "ix_support_tickets_student_user_id_last_activity_at_utc");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "subscriptions",
                newName: "student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_subscriptions_parent_profile_id",
                table: "subscriptions",
                newName: "ix_subscriptions_student_profile_id");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "resource_folder_accesses",
                newName: "student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_resource_folder_accesses_parent_profile_id",
                table: "resource_folder_accesses",
                newName: "ix_resource_folder_accesses_student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_resource_folder_accesses_folder_id_parent_profile_id",
                table: "resource_folder_accesses",
                newName: "ix_resource_folder_accesses_folder_id_student_profile_id");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "resource_accesses",
                newName: "student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_resource_accesses_resource_id_parent_profile_id",
                table: "resource_accesses",
                newName: "ix_resource_accesses_resource_id_student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_resource_accesses_parent_profile_id",
                table: "resource_accesses",
                newName: "ix_resource_accesses_student_profile_id");

            migrationBuilder.RenameColumn(
                name: "parent_user_id",
                table: "parent_feedbacks",
                newName: "student_user_id");

            migrationBuilder.RenameIndex(
                name: "ix_parent_feedbacks_parent_user_id",
                table: "parent_feedbacks",
                newName: "ix_parent_feedbacks_student_user_id");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "invoices",
                newName: "student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_invoices_parent_profile_id",
                table: "invoices",
                newName: "ix_invoices_student_profile_id");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "fee_suspensions",
                newName: "student_profile_id");

            migrationBuilder.RenameIndex(
                name: "ix_fee_suspensions_parent_profile_id_status",
                table: "fee_suspensions",
                newName: "ix_fee_suspensions_student_profile_id_status");

            migrationBuilder.RenameColumn(
                name: "parent_profile_id",
                table: "children",
                newName: "student_profile_id");

            migrationBuilder.RenameColumn(
                name: "parent_user_id",
                table: "bulk_email_replies",
                newName: "student_user_id");

            migrationBuilder.RenameIndex(
                name: "ix_bulk_email_replies_parent_user_id",
                table: "bulk_email_replies",
                newName: "ix_bulk_email_replies_student_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_forms_student_profile_id",
                table: "enrollment_forms",
                column: "student_profile_id");

            migrationBuilder.CreateIndex(
                name: "ix_children_student_profile_id",
                table: "children",
                column: "student_profile_id",
                unique: true,
                filter: "\"is_deleted\" = FALSE");

            migrationBuilder.CreateIndex(
                name: "ix_student_profiles_payment_account_id",
                table: "student_profiles",
                column: "payment_account_id");

            migrationBuilder.CreateIndex(
                name: "ix_student_profiles_user_id",
                table: "student_profiles",
                column: "user_id",
                unique: true,
                filter: "\"is_deleted\" = FALSE");

            migrationBuilder.AddForeignKey(
                name: "fk_bulk_email_replies_users_student_user_id",
                table: "bulk_email_replies",
                column: "student_user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_children_student_profiles_student_profile_id",
                table: "children",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_enrollment_forms_student_profiles_student_profile_id",
                table: "enrollment_forms",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_fee_suspensions_student_profiles_student_profile_id",
                table: "fee_suspensions",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_invoices_student_profiles_student_profile_id",
                table: "invoices",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_parent_feedbacks_users_student_user_id",
                table: "parent_feedbacks",
                column: "student_user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_resource_accesses_student_profiles_student_profile_id",
                table: "resource_accesses",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_resource_folder_accesses_student_profiles_student_profile_id",
                table: "resource_folder_accesses",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_subscriptions_student_profiles_student_profile_id",
                table: "subscriptions",
                column: "student_profile_id",
                principalTable: "student_profiles",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_support_tickets_users_student_user_id",
                table: "support_tickets",
                column: "student_user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Parent logins were converted to student logins; restore a database backup to go back.");
        }
    }
}
