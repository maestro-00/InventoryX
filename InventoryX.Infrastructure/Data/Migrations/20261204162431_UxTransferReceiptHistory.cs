using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryX.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class UxTransferReceiptHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "FinalShortage",
                table: "StockTransfers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "FinalizedAt",
                table: "StockTransfers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "LegacySummary",
                table: "StockTransfers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "ProtocolVersion",
                table: "StockTransfers",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<decimal>(
                name: "CumulativeQtyReceived",
                table: "StockTransferLines",
                type: "numeric(18,3)",
                precision: 18,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.Sql("""
                UPDATE "StockTransferLines"
                SET "CumulativeQtyReceived" = COALESCE("QtyReceived", 0);

                UPDATE "StockTransfers"
                SET "ProtocolVersion" = 1,
                    "LegacySummary" = CASE WHEN "Status" IN (2, 3) THEN TRUE ELSE FALSE END,
                    "RowVersion" = COALESCE("RowVersion", decode(md5(random()::text || clock_timestamp()::text), 'hex'));
                """);

            migrationBuilder.CreateTable(
                name: "StockTransferReceipts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StockTransferId = table.Column<Guid>(type: "uuid", nullable: false),
                    OperationId = table.Column<Guid>(type: "uuid", nullable: false),
                    ClientOperationId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ReceivedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ReceivedBy = table.Column<string>(type: "text", nullable: true),
                    DiscrepancyReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    IsFinal = table.Column<bool>(type: "boolean", nullable: false),
                    FinalShortage = table.Column<bool>(type: "boolean", nullable: false),
                    ExpectedTransferVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    ResultingTransferVersion = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    AuditLogId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "bytea", rowVersion: true, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockTransferReceipts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StockTransferReceipts_OperationIdentities_OperationId",
                        column: x => x.OperationId,
                        principalTable: "OperationIdentities",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockTransferReceipts_AuditLogEntries_AuditLogId",
                        column: x => x.AuditLogId,
                        principalTable: "AuditLogEntries",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_StockTransferReceipts_StockTransfers_StockTransferId",
                        column: x => x.StockTransferId,
                        principalTable: "StockTransfers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "StockTransferReceiptLines",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    StockTransferReceiptId = table.Column<Guid>(type: "uuid", nullable: false),
                    StockTransferLineId = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    VariantId = table.Column<Guid>(type: "uuid", nullable: true),
                    BatchId = table.Column<Guid>(type: "uuid", nullable: true),
                    QuantityReceived = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    OutstandingQuantityAfter = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    DiscrepancyReason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "text", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedBy = table.Column<string>(type: "text", nullable: true),
                    RowVersion = table.Column<byte[]>(type: "bytea", rowVersion: true, nullable: true),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StockTransferReceiptLines", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StockTransferReceiptLines_StockTransferLines_StockTransferL~",
                        column: x => x.StockTransferLineId,
                        principalTable: "StockTransferLines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_StockTransferReceiptLines_StockTransferReceipts_StockTransf~",
                        column: x => x.StockTransferReceiptId,
                        principalTable: "StockTransferReceipts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StockTransferReceiptLines_StockTransferLineId",
                table: "StockTransferReceiptLines",
                column: "StockTransferLineId");

            migrationBuilder.CreateIndex(
                name: "IX_StockTransferReceiptLines_StockTransferReceiptId",
                table: "StockTransferReceiptLines",
                column: "StockTransferReceiptId");

            migrationBuilder.CreateIndex(
                name: "IX_StockTransferReceipts_StockTransferId",
                table: "StockTransferReceipts",
                column: "StockTransferId");

            migrationBuilder.CreateIndex(
                name: "IX_StockTransferReceipts_AuditLogId",
                table: "StockTransferReceipts",
                column: "AuditLogId");

            migrationBuilder.CreateIndex(
                name: "UX_StockTransferReceipts_Operation",
                table: "StockTransferReceipts",
                column: "OperationId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "UX_StockTransferReceipts_Tenant_Transfer_ClientOperation",
                table: "StockTransferReceipts",
                columns: new[] { "TenantId", "StockTransferId", "ClientOperationId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StockTransferReceiptLines");

            migrationBuilder.DropTable(
                name: "StockTransferReceipts");

            migrationBuilder.DropColumn(
                name: "FinalShortage",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "FinalizedAt",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "LegacySummary",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "ProtocolVersion",
                table: "StockTransfers");

            migrationBuilder.DropColumn(
                name: "CumulativeQtyReceived",
                table: "StockTransferLines");
        }
    }
}
