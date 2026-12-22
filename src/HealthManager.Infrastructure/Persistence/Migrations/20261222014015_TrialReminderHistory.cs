using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HealthManager.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TrialReminderHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrialReminderDeliveries_SubscriptionId_TrialEndsAt_DaysBefo~",
                table: "TrialReminderDeliveries");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "FailedAt",
                table: "TrialReminderDeliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "LastAttemptAt",
                table: "TrialReminderDeliveries",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "RequestedBy",
                table: "TrialReminderDeliveries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Sequence",
                table: "TrialReminderDeliveries",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_TrialReminderDeliveries_SubscriptionId_CreatedAt_Id",
                table: "TrialReminderDeliveries",
                columns: new[] { "SubscriptionId", "CreatedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "UX_TrialReminderDelivery_Sequence",
                table: "TrialReminderDeliveries",
                columns: new[] { "SubscriptionId", "TrialEndsAt", "DaysBefore", "UserId", "Sequence" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TrialReminderDeliveries_SubscriptionId_CreatedAt_Id",
                table: "TrialReminderDeliveries");

            migrationBuilder.DropIndex(
                name: "UX_TrialReminderDelivery_Sequence",
                table: "TrialReminderDeliveries");

            migrationBuilder.DropColumn(
                name: "FailedAt",
                table: "TrialReminderDeliveries");

            migrationBuilder.DropColumn(
                name: "LastAttemptAt",
                table: "TrialReminderDeliveries");

            migrationBuilder.DropColumn(
                name: "RequestedBy",
                table: "TrialReminderDeliveries");

            migrationBuilder.DropColumn(
                name: "Sequence",
                table: "TrialReminderDeliveries");

            migrationBuilder.CreateIndex(
                name: "IX_TrialReminderDeliveries_SubscriptionId_TrialEndsAt_DaysBefo~",
                table: "TrialReminderDeliveries",
                columns: new[] { "SubscriptionId", "TrialEndsAt", "DaysBefore", "UserId" },
                unique: true);
        }
    }
}
