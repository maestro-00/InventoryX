using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InventoryX.Infrastructure.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261128121000_BillingLedgerConcurrencyVersions")]
public sealed class BillingLedgerConcurrencyVersions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Existing bytea columns are unchanged. Billing versions are now generated on every application write.
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // No physical schema change.
    }
}
