using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ledger.Migrations
{
    /// <summary>Texts were read from one extension only. Forgetting how far they were read makes the next read go
    /// back the full three months over every extension; what is already held is recognised and not held twice.</summary>
    [DbContext(typeof(LedgerDb))]
    [Migration("20261211160000_RereadTexts")]
    public partial class RereadTexts : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder) =>
            migrationBuilder.Sql("delete from comms.sources where key = 'ringcentral:texts';");

        protected override void Down(MigrationBuilder migrationBuilder) { }
    }
}
