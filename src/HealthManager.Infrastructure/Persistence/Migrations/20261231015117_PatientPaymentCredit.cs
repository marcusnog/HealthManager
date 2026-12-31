using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HealthManager.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PatientPaymentCredit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "CreditApplied",
                table: "Payments",
                type: "numeric",
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<decimal>(
                name: "CreditRemaining",
                table: "Payments",
                type: "numeric",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "CreditSourcePaymentId",
                table: "Payments",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Payments_CreditSourcePaymentId",
                table: "Payments",
                column: "CreditSourcePaymentId");

            migrationBuilder.AddForeignKey(
                name: "FK_Payments_Payments_CreditSourcePaymentId",
                table: "Payments",
                column: "CreditSourcePaymentId",
                principalTable: "Payments",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Payments_Payments_CreditSourcePaymentId",
                table: "Payments");

            migrationBuilder.DropIndex(
                name: "IX_Payments_CreditSourcePaymentId",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CreditApplied",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CreditRemaining",
                table: "Payments");

            migrationBuilder.DropColumn(
                name: "CreditSourcePaymentId",
                table: "Payments");
        }
    }
}
