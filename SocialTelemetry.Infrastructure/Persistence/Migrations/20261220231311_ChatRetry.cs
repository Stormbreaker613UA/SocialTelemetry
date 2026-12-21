using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ChatRetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LastFailureCode",
                table: "AnalysisConversationMessages",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplyToMessageId",
                table: "AnalysisConversationMessages",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SelectedAttachmentIdsJson",
                table: "AnalysisConversationMessages",
                type: "text",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages",
                column: "ReplyToMessageId",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_AnalysisConversationMessages_R~",
                table: "AnalysisConversationMessages",
                column: "ReplyToMessageId",
                principalTable: "AnalysisConversationMessages",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_AnalysisConversationMessages_R~",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropIndex(
                name: "IX_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropColumn(
                name: "LastFailureCode",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropColumn(
                name: "ReplyToMessageId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropColumn(
                name: "SelectedAttachmentIdsJson",
                table: "AnalysisConversationMessages");
        }
    }
}
