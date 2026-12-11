using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace InventoryX.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class UxReportingLifecycleAndNotificationTargets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TimeZoneId",
                table: "ReportSchedules",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<long>(
                name: "Version",
                table: "ReportSchedules",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAt",
                table: "ReportExportJobs",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified));

            migrationBuilder.AddColumn<int>(
                name: "Severity",
                table: "Notifications",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "TargetId",
                table: "Notifications",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "TargetKind",
                table: "Notifications",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TargetLocationId",
                table: "Notifications",
                type: "uuid",
                nullable: true);

            migrationBuilder.Sql("UPDATE \"ReportSchedules\" SET \"TimeZoneId\" = 'UTC', \"Version\" = 1 WHERE \"Version\" = 0;");
            migrationBuilder.Sql("UPDATE \"ReportExportJobs\" SET \"ExpiresAt\" = COALESCE(\"CompletedAt\", \"RequestedAt\") + INTERVAL '7 days';");
            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"Severity\" = CASE WHEN \"Type\" IN (1, 10, 11, 12) THEN 2 WHEN \"Type\" IN (0, 2, 5, 8, 9) THEN 1 ELSE 0 END;");
            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"TargetKind\" = 0, \"TargetId\" = split_part(\"ConsolidationKey\", ':', 2), \"TargetLocationId\" = split_part(\"ConsolidationKey\", ':', 3)::uuid WHERE \"ConsolidationKey\" ~ '^(low-stock|out-of-stock):[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$';");
            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"TargetKind\" = 2, \"TargetId\" = split_part(\"ConsolidationKey\", ':', 2) WHERE \"ConsolidationKey\" ~ '^expiry:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$';");
            migrationBuilder.Sql("UPDATE \"Notifications\" SET \"TargetKind\" = 4, \"TargetId\" = split_part(\"ConsolidationKey\", ':', 2) WHERE \"ConsolidationKey\" ~ '^(till-variance|unusual-voids):[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$';");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TimeZoneId",
                table: "ReportSchedules");

            migrationBuilder.DropColumn(
                name: "Version",
                table: "ReportSchedules");

            migrationBuilder.DropColumn(
                name: "ExpiresAt",
                table: "ReportExportJobs");

            migrationBuilder.DropColumn(
                name: "Severity",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "TargetId",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "TargetKind",
                table: "Notifications");

            migrationBuilder.DropColumn(
                name: "TargetLocationId",
                table: "Notifications");
        }
    }
}
