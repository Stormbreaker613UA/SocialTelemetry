using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class InteractionChat : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Add before EF rebuilds the table so the backfill can read every original row.
            migrationBuilder.Sql("ALTER TABLE \"AnalysisConversationMessages\" ADD COLUMN \"InteractionId\" TEXT NULL;");
            migrationBuilder.Sql("""
                UPDATE "AnalysisConversationMessages"
                SET "InteractionId" = (
                    SELECT a."InteractionId" FROM "InteractionAnalyses" a
                    JOIN "Interactions" i ON i."Id" = a."InteractionId"
                    WHERE a."Id" = "AnalysisConversationMessages"."InteractionAnalysisId"
                )
                """);
            migrationBuilder.AlterColumn<Guid>(
                name: "InteractionId",
                table: "AnalysisConversationMessages",
                type: "TEXT",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "TEXT",
                oldNullable: true);

            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_InteractionAnalyses_InteractionAnalysisId",
                table: "AnalysisConversationMessages");

            migrationBuilder.AlterColumn<Guid>(
                name: "InteractionAnalysisId",
                table: "AnalysisConversationMessages",
                type: "TEXT",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "TEXT");

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisConversationMessages_InteractionId_CreatedAt_Id",
                table: "AnalysisConversationMessages",
                columns: new[] { "InteractionId", "CreatedAt", "Id" });

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_InteractionAnalyses_InteractionAnalysisId",
                table: "AnalysisConversationMessages",
                column: "InteractionAnalysisId",
                principalTable: "InteractionAnalyses",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_Interactions_InteractionId",
                table: "AnalysisConversationMessages",
                column: "InteractionId",
                principalTable: "Interactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_InteractionAnalyses_InteractionAnalysisId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_Interactions_InteractionId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropIndex(
                name: "IX_AnalysisConversationMessages_InteractionId_CreatedAt_Id",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropColumn(
                name: "InteractionId",
                table: "AnalysisConversationMessages");

            migrationBuilder.AlterColumn<Guid>(
                name: "InteractionAnalysisId",
                table: "AnalysisConversationMessages",
                type: "TEXT",
                nullable: false,
                oldClrType: typeof(Guid),
                oldType: "TEXT",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_InteractionAnalyses_InteractionAnalysisId",
                table: "AnalysisConversationMessages",
                column: "InteractionAnalysisId",
                principalTable: "InteractionAnalyses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
