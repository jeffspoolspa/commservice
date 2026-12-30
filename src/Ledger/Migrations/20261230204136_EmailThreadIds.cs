using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Migrations
{
    /// <inheritdoc />
    public partial class EmailThreadIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "thread_id",
                schema: "comms",
                table: "communications",
                type: "uuid",
                nullable: true);

            // Emails already held: those that began from the same email are one thread, named by its first; any other
            // is a thread of its own.
            migrationBuilder.Sql("""
                update comms.communications c set thread_id = t.first
                from (
                    select id, first_value(id) over (
                        partition by coalesce(answers[1], message_id, id::text) order by occurred_at, seq) as first
                    from comms.communications where channel = 'Email') t
                where t.id = c.id;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_communications_answers",
                schema: "comms",
                table: "communications",
                column: "answers")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_communications_message_id",
                schema: "comms",
                table: "communications",
                column: "message_id",
                filter: "message_id is not null");

            migrationBuilder.CreateIndex(
                name: "IX_communications_thread_id_occurred_at",
                schema: "comms",
                table: "communications",
                columns: new[] { "thread_id", "occurred_at" },
                filter: "thread_id is not null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_communications_answers",
                schema: "comms",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_message_id",
                schema: "comms",
                table: "communications");

            migrationBuilder.DropIndex(
                name: "IX_communications_thread_id_occurred_at",
                schema: "comms",
                table: "communications");

            migrationBuilder.DropColumn(
                name: "thread_id",
                schema: "comms",
                table: "communications");
        }
    }
}
