using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryX.Infrastructure.Data.Migrations;

/// <inheritdoc />
public partial class UxOperationIdentity : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "OperationIdentities",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ActorId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: false),
                OperationKind = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                PayloadHash = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                AggregateIds = table.Column<string>(type: "text", nullable: true),
                State = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                ResultReferenceType = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                ResultReferenceId = table.Column<string>(type: "character varying(450)", maxLength: 450, nullable: true),
                ResultJson = table.Column<string>(type: "text", nullable: true),
                ResultStatusCode = table.Column<int>(type: "integer", nullable: true),
                SafeErrorCode = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                NextPollDelayMs = table.Column<int>(type: "integer", nullable: true),
                UpdatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                CreatedBy = table.Column<string>(type: "text", nullable: true),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                UpdatedBy = table.Column<string>(type: "text", nullable: true),
                RowVersion = table.Column<byte[]>(type: "bytea", rowVersion: true, nullable: true),
                TenantId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table => table.PrimaryKey("PK_OperationIdentities", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "UX_OperationIdentities_Tenant_Actor_Kind_Key",
            table: "OperationIdentities",
            columns: new[] { "TenantId", "ActorId", "OperationKind", "Key" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "OperationIdentities");
}
