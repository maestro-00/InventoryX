using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InventoryX.Infrastructure.Data.Migrations;

/// <summary>Remove legacy raw provider bodies while retaining the signed digest and routing evidence.</summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261128120000_RedactLegacyBillingInbox")]
public sealed class RedactLegacyBillingInbox : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("UPDATE \"PaystackEventInbox\" SET \"Payload\" = '{}';");

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Deliberately irreversible: rollback must never restore payment credentials or customer payloads.
    }
}
