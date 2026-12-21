using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class InteractionOutcome : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "OutcomeConclusions",
                table: "Interactions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "OutcomeSavedAt",
                table: "Interactions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OutcomeSummary",
                table: "Interactions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "OutcomeVersion",
                table: "Interactions",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OutcomeConclusions",
                table: "Interactions");

            migrationBuilder.DropColumn(
                name: "OutcomeSavedAt",
                table: "Interactions");

            migrationBuilder.DropColumn(
                name: "OutcomeSummary",
                table: "Interactions");

            migrationBuilder.DropColumn(
                name: "OutcomeVersion",
                table: "Interactions");
        }
    }
}
