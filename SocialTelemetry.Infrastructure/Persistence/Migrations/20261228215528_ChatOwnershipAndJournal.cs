using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SocialTelemetry.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ChatOwnershipAndJournal : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Chats_Interactions_Id",
                table: "Chats");

            migrationBuilder.AlterColumn<Guid>(
                name: "InteractionId",
                table: "InteractionAttachments",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<Guid>(
                name: "ChatId",
                table: "InteractionAttachments",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "CreatedAt",
                table: "Chats",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<Guid>(
                name: "InteractionId",
                table: "Chats",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PersonId",
                table: "Chats",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "Chats",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "UserProfileId",
                table: "Chats",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Chats" SET "InteractionId" = "Id",
                    "CreatedAt" = (SELECT i."CreatedAt" FROM "Interactions" i WHERE i."Id" = "Chats"."Id");
                """);

            migrationBuilder.CreateTable(
                name: "JournalEntries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    UserProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    PersonId = table.Column<Guid>(type: "uuid", nullable: true),
                    Title = table.Column<string>(type: "text", nullable: false),
                    Content = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JournalEntries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_JournalEntries_People_PersonId",
                        column: x => x.PersonId,
                        principalTable: "People",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_JournalEntries_UserProfiles_UserProfileId",
                        column: x => x.UserProfileId,
                        principalTable: "UserProfiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "JournalSources",
                columns: table => new
                {
                    JournalEntryId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SourceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TitleSnapshot = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_JournalSources", x => new { x.JournalEntryId, x.Kind, x.SourceId });
                    table.ForeignKey(
                        name: "FK_JournalSources_JournalEntries_JournalEntryId",
                        column: x => x.JournalEntryId,
                        principalTable: "JournalEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InteractionAttachments_ChatId",
                table: "InteractionAttachments",
                column: "ChatId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Attachments_OneParent",
                table: "InteractionAttachments",
                sql: "(\"InteractionId\" IS NULL) <> (\"ChatId\" IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_Chats_InteractionId",
                table: "Chats",
                column: "InteractionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Chats_PersonId",
                table: "Chats",
                column: "PersonId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Chats_UserProfileId",
                table: "Chats",
                column: "UserProfileId");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Chats_OneParent",
                table: "Chats",
                sql: "(CASE WHEN \"InteractionId\" IS NULL THEN 0 ELSE 1 END +\n CASE WHEN \"PersonId\" IS NULL THEN 0 ELSE 1 END +\n CASE WHEN \"UserProfileId\" IS NULL THEN 0 ELSE 1 END) = 1");

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntries_PersonId",
                table: "JournalEntries",
                column: "PersonId");

            migrationBuilder.CreateIndex(
                name: "IX_JournalEntries_UserProfileId",
                table: "JournalEntries",
                column: "UserProfileId");

            migrationBuilder.AddForeignKey(
                name: "FK_Chats_Interactions_InteractionId",
                table: "Chats",
                column: "InteractionId",
                principalTable: "Interactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Chats_People_PersonId",
                table: "Chats",
                column: "PersonId",
                principalTable: "People",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_Chats_UserProfiles_UserProfileId",
                table: "Chats",
                column: "UserProfileId",
                principalTable: "UserProfiles",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "FK_InteractionAttachments_Chats_ChatId",
                table: "InteractionAttachments",
                column: "ChatId",
                principalTable: "Chats",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Chats_Interactions_InteractionId",
                table: "Chats");

            migrationBuilder.DropForeignKey(
                name: "FK_Chats_People_PersonId",
                table: "Chats");

            migrationBuilder.DropForeignKey(
                name: "FK_Chats_UserProfiles_UserProfileId",
                table: "Chats");

            migrationBuilder.DropForeignKey(
                name: "FK_InteractionAttachments_Chats_ChatId",
                table: "InteractionAttachments");

            migrationBuilder.DropTable(
                name: "JournalSources");

            migrationBuilder.DropTable(
                name: "JournalEntries");

            migrationBuilder.DropIndex(
                name: "IX_InteractionAttachments_ChatId",
                table: "InteractionAttachments");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Attachments_OneParent",
                table: "InteractionAttachments");

            migrationBuilder.DropIndex(
                name: "IX_Chats_InteractionId",
                table: "Chats");

            migrationBuilder.DropIndex(
                name: "IX_Chats_PersonId",
                table: "Chats");

            migrationBuilder.DropIndex(
                name: "IX_Chats_UserProfileId",
                table: "Chats");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Chats_OneParent",
                table: "Chats");

            migrationBuilder.DropColumn(
                name: "ChatId",
                table: "InteractionAttachments");

            migrationBuilder.DropColumn(
                name: "CreatedAt",
                table: "Chats");

            migrationBuilder.DropColumn(
                name: "InteractionId",
                table: "Chats");

            migrationBuilder.DropColumn(
                name: "PersonId",
                table: "Chats");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "Chats");

            migrationBuilder.DropColumn(
                name: "UserProfileId",
                table: "Chats");

            migrationBuilder.AlterColumn<Guid>(
                name: "InteractionId",
                table: "InteractionAttachments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Chats_Interactions_Id",
                table: "Chats",
                column: "Id",
                principalTable: "Interactions",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
