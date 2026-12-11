using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Migrations
{
    /// <inheritdoc />
    public partial class Digests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "turns",
                schema: "comms",
                table: "transcripts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "digests",
                schema: "comms",
                columns: table => new
                {
                    communication_id = table.Column<Guid>(type: "uuid", nullable: false),
                    digest = table.Column<string>(type: "jsonb", nullable: true),
                    model = table.Column<string>(type: "text", nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    digested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failure = table.Column<string>(type: "text", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_digests", x => x.communication_id);
                });

            // Transcripts made before turns and their times were kept are made again, so every call has them.
            migrationBuilder.Sql("delete from comms.transcripts where text is not null and turns is null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "digests",
                schema: "comms");

            migrationBuilder.DropColumn(
                name: "turns",
                schema: "comms",
                table: "transcripts");
        }
    }
}
