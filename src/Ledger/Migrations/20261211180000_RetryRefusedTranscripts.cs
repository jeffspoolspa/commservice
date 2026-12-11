using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Migrations
{
    /// <summary>Recordings the transcriber refused before long ones were sent in pieces are given their tries back.</summary>
    [DbContext(typeof(LedgerDb))]
    [Migration("20261211180000_RetryRefusedTranscripts")]
    public partial class RetryRefusedTranscripts : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("delete from comms.transcripts where text is null and failure like 'transcriber 4%';");

        protected override void Down(MigrationBuilder migrationBuilder) { }
    }
}
