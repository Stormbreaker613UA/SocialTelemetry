using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations.Sqlite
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
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "ReplyToMessageId",
                table: "AnalysisConversationMessages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SelectedAttachmentIdsJson",
                table: "AnalysisConversationMessages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages",
                column: "ReplyToMessageId",
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AnalysisConversationMessages_LastFailureCode_Length",
                table: "AnalysisConversationMessages",
                sql: "length(\"LastFailureCode\") <= 64");

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages",
                column: "ReplyToMessageId",
                principalTable: "AnalysisConversationMessages",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropIndex(
                name: "IX_AnalysisConversationMessages_ReplyToMessageId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AnalysisConversationMessages_LastFailureCode_Length",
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
