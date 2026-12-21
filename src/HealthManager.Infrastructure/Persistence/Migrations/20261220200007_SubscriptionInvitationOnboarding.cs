using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HealthManager.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SubscriptionInvitationOnboarding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_AdminEmail",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "AdminName",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "ClinicName",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "AdminPasswordHash",
                table: "PendingSubscriptionSignups");

            migrationBuilder.AddColumn<string>(
                name: "StripeSubscriptionId",
                table: "PendingSubscriptionSignups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ClosedAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "InvitationAttempts",
                table: "PendingSubscriptionSignups",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvitationExpiresAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvitationLastRequestedAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvitationLeaseUntil",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvitationNextAttemptAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "InvitationSentAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "InvitationVersion",
                table: "PendingSubscriptionSignups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PaidAt",
                table: "PendingSubscriptionSignups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResumeAttemptDigest",
                table: "PendingSubscriptionSignups",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripeCheckoutSessionId",
                table: "PendingSubscriptionSignups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripeCustomerId",
                table: "PendingSubscriptionSignups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StripeStatus",
                table: "PendingSubscriptionSignups",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            // Preserve completed history while releasing obsolete pre-invitation checkout references.
            migrationBuilder.Sql("""
                UPDATE "PendingSubscriptionSignups"
                SET "ClosedAt" = COALESCE("ConsumedAt", CURRENT_TIMESTAMP),
                    "PaidAt" = "ConsumedAt"
                WHERE "ClosedAt" IS NULL;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_AdminEmail",
                table: "PendingSubscriptionSignups",
                column: "AdminEmail",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_InvitationNextAttemptAt",
                table: "PendingSubscriptionSignups",
                column: "InvitationNextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_StripeCheckoutSessionId",
                table: "PendingSubscriptionSignups",
                column: "StripeCheckoutSessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_StripeCustomerId",
                table: "PendingSubscriptionSignups",
                column: "StripeCustomerId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_StripeSubscriptionId",
                table: "PendingSubscriptionSignups",
                column: "StripeSubscriptionId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_AdminEmail",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_InvitationNextAttemptAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_StripeCheckoutSessionId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_StripeCustomerId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropIndex(
                name: "IX_PendingSubscriptionSignups_StripeSubscriptionId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "ClosedAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationAttempts",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationExpiresAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationLastRequestedAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationLeaseUntil",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationNextAttemptAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationSentAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "InvitationVersion",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "PaidAt",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "ResumeAttemptDigest",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "StripeCheckoutSessionId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "StripeCustomerId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "StripeStatus",
                table: "PendingSubscriptionSignups");

            migrationBuilder.DropColumn(
                name: "StripeSubscriptionId",
                table: "PendingSubscriptionSignups");

            migrationBuilder.AddColumn<string>(
                name: "AdminPasswordHash",
                table: "PendingSubscriptionSignups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AdminName",
                table: "PendingSubscriptionSignups",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ClinicName",
                table: "PendingSubscriptionSignups",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateIndex(
                name: "IX_PendingSubscriptionSignups_AdminEmail",
                table: "PendingSubscriptionSignups",
                column: "AdminEmail",
                unique: true,
                filter: "\"AdminPasswordHash\" IS NOT NULL");
        }
    }
}
