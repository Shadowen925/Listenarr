using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Listenarr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddEmbeddedRecordingEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "EmbeddedAbridged",
                table: "AudiobookFiles",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddedLanguage",
                table: "AudiobookFiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmbeddedNarrator",
                table: "AudiobookFiles",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "EmbeddedAbridged",
                table: "AudiobookFiles");

            migrationBuilder.DropColumn(
                name: "EmbeddedLanguage",
                table: "AudiobookFiles");

            migrationBuilder.DropColumn(
                name: "EmbeddedNarrator",
                table: "AudiobookFiles");
        }
    }
}
