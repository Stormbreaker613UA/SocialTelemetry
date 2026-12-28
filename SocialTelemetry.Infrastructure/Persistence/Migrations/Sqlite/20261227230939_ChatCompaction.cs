using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations.Sqlite
{
    /// <inheritdoc />
    public partial class ChatCompaction : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_Interactions_InteractionId",
                table: "AnalysisConversationMessages");

            migrationBuilder.RenameColumn(
                name: "InteractionId",
                table: "AnalysisConversationMessages",
                newName: "ChatId");

            migrationBuilder.RenameIndex(
                name: "IX_AnalysisConversationMessages_InteractionId_CreatedAt_Id",
                table: "AnalysisConversationMessages",
                newName: "IX_AnalysisConversationMessages_ChatId_CreatedAt_Id");

            migrationBuilder.CreateTable(
                name: "Chats",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Chats", x => x.Id);
                    table.ForeignKey(
                        name: "FK_Chats_Interactions_Id",
                        column: x => x.Id,
                        principalTable: "Interactions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.Sql("""INSERT INTO "Chats" ("Id") SELECT "Id" FROM "Interactions";""");

            migrationBuilder.CreateTable(
                name: "ChatSummaries",
                columns: table => new
                {
                    ChatId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Version = table.Column<Guid>(type: "TEXT", nullable: false),
                    ThroughMessageId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ThroughCreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    Provider = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    Model = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ChatSummaries", x => x.ChatId);
                    table.CheckConstraint("CK_ChatSummaries_Model_Length", "length(\"Model\") <= 200");
                    table.CheckConstraint("CK_ChatSummaries_Provider_Length", "length(\"Provider\") <= 200");
                    table.ForeignKey(
                        name: "FK_ChatSummaries_Chats_ChatId",
                        column: x => x.ChatId,
                        principalTable: "Chats",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_Chats_ChatId",
                table: "AnalysisConversationMessages",
                column: "ChatId",
                principalTable: "Chats",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_AnalysisConversationMessages_Chats_ChatId",
                table: "AnalysisConversationMessages");

            migrationBuilder.DropTable(
                name: "ChatSummaries");

            migrationBuilder.DropTable(
                name: "Chats");

            migrationBuilder.RenameColumn(
                name: "ChatId",
                table: "AnalysisConversationMessages",
                newName: "InteractionId");

            migrationBuilder.RenameIndex(
                name: "IX_AnalysisConversationMessages_ChatId_CreatedAt_Id",
                table: "AnalysisConversationMessages",
                newName: "IX_AnalysisConversationMessages_InteractionId_CreatedAt_Id");

            migrationBuilder.AddForeignKey(
                name: "FK_AnalysisConversationMessages_Interactions_InteractionId",
                table: "AnalysisConversationMessages",
                column: "InteractionId",
                principalTable: "Interactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
