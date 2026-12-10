using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Ledger.Migrations
{
    /// <inheritdoc />
    public partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "comms");

            migrationBuilder.CreateTable(
                name: "callers",
                schema: "comms",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    name = table.Column<string>(type: "text", nullable: false),
                    key_hash = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    revoked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_callers", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "communications",
                schema: "comms",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    seq = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    channel = table.Column<string>(type: "text", nullable: false),
                    direction = table.Column<string>(type: "text", nullable: false),
                    purpose = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    from_address = table.Column<string>(type: "text", nullable: false),
                    to_address = table.Column<string>(type: "text", nullable: false),
                    from_name = table.Column<string>(type: "text", nullable: true),
                    reply_to = table.Column<string>(type: "text", nullable: true),
                    subject = table.Column<string>(type: "text", nullable: true),
                    body_html = table.Column<string>(type: "text", nullable: true),
                    body_text = table.Column<string>(type: "text", nullable: true),
                    cc = table.Column<string[]>(type: "text[]", nullable: false),
                    bcc = table.Column<string[]>(type: "text[]", nullable: false),
                    provider = table.Column<string>(type: "text", nullable: false),
                    provider_id = table.Column<string>(type: "text", nullable: true),
                    failure_code = table.Column<string>(type: "text", nullable: true),
                    provider_detail = table.Column<string>(type: "text", nullable: true),
                    caller = table.Column<string>(type: "text", nullable: true),
                    idempotency_key = table.Column<string>(type: "text", nullable: true),
                    body_hash = table.Column<string>(type: "text", nullable: true),
                    actor = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    duration_seconds = table.Column<int>(type: "integer", nullable: true),
                    call_result = table.Column<string>(type: "text", nullable: true),
                    recording_id = table.Column<string>(type: "text", nullable: true),
                    ring_first = table.Column<string>(type: "text", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    attempted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sent_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    delivered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_communications", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sources",
                schema: "comms",
                columns: table => new
                {
                    key = table.Column<string>(type: "text", nullable: false),
                    read_through = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_failure = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sources", x => x.key);
                });

            migrationBuilder.CreateTable(
                name: "suppressions",
                schema: "comms",
                columns: table => new
                {
                    id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    contact_point = table.Column<string>(type: "text", nullable: false),
                    scope = table.Column<string>(type: "text", nullable: false),
                    cause = table.Column<string>(type: "text", nullable: false),
                    communication_id = table.Column<Guid>(type: "uuid", nullable: true),
                    note = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    lifted_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_suppressions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "communication_references",
                schema: "comms",
                columns: table => new
                {
                    communication_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    ref_id = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_communication_references", x => new { x.communication_id, x.kind, x.ref_id });
                    table.ForeignKey(
                        name: "FK_communication_references_communications_communication_id",
                        column: x => x.communication_id,
                        principalSchema: "comms",
                        principalTable: "communications",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_callers_key_hash",
                schema: "comms",
                table: "callers",
                column: "key_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_callers_name",
                schema: "comms",
                table: "callers",
                column: "name",
                unique: true,
                filter: "revoked_at is null");

            migrationBuilder.CreateIndex(
                name: "IX_communication_references_kind_ref_id",
                schema: "comms",
                table: "communication_references",
                columns: new[] { "kind", "ref_id" });

            migrationBuilder.CreateIndex(
                name: "IX_communications_caller_idempotency_key",
                schema: "comms",
                table: "communications",
                columns: new[] { "caller", "idempotency_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_communications_from_address_occurred_at",
                schema: "comms",
                table: "communications",
                columns: new[] { "from_address", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_communications_provider_provider_id",
                schema: "comms",
                table: "communications",
                columns: new[] { "provider", "provider_id" },
                unique: true,
                filter: "provider_id is not null");

            migrationBuilder.CreateIndex(
                name: "IX_communications_seq",
                schema: "comms",
                table: "communications",
                column: "seq",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_communications_to_address_occurred_at",
                schema: "comms",
                table: "communications",
                columns: new[] { "to_address", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "IX_suppressions_contact_point_scope",
                schema: "comms",
                table: "suppressions",
                columns: new[] { "contact_point", "scope" },
                unique: true,
                filter: "lifted_at is null");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "callers",
                schema: "comms");

            migrationBuilder.DropTable(
                name: "communication_references",
                schema: "comms");

            migrationBuilder.DropTable(
                name: "sources",
                schema: "comms");

            migrationBuilder.DropTable(
                name: "suppressions",
                schema: "comms");

            migrationBuilder.DropTable(
                name: "communications",
                schema: "comms");
        }
    }
}
