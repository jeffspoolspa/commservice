using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Migrations
{
    /// <inheritdoc />
    public partial class EmailThreads : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "answers",
                schema: "comms",
                table: "communications",
                type: "text[]",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "message_id",
                schema: "comms",
                table: "communications",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "answers",
                schema: "comms",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "message_id",
                schema: "comms",
                table: "communications");
        }
    }
}
