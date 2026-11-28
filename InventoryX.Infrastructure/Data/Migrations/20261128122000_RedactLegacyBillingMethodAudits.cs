using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InventoryX.Infrastructure.Data.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261128122000_RedactLegacyBillingMethodAudits")]
public sealed class RedactLegacyBillingMethodAudits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql(
        "UPDATE \"AuditLogEntries\" SET \"BeforeJson\" = NULL, \"AfterJson\" = '{\"outcome\":\"legacy_method_details_redacted\"}' WHERE \"Action\" = 'billing.payment-method.initialize';");

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Privacy cleanup is intentionally irreversible; actor, action, entity and time remain intact.
    }
}
