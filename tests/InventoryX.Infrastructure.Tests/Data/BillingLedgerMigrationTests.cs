using FluentAssertions;
using InventoryX.Domain.Models.Tenancy;
using InventoryX.Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace InventoryX.Infrastructure.Tests.Data;

public sealed class BillingLedgerMigrationTests
{
    [Fact]
    public async Task Legacy_method_command_audits_are_redacted_without_removing_the_audit_event()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        var audit = new InventoryX.Domain.Models.Auditing.AuditLogEntry
        {
            TenantId = Guid.NewGuid(),
            Actor = "owner",
            Action = "billing.payment-method.initialize",
            EntityType = "Subscription",
            EntityId = "current",
            AfterJson = "AUTH_private 0241234567 private-key",
            OccurredAt = DateTime.UtcNow
        };
        context.Add(audit);
        await context.SaveChangesAsync();
        var migrations = context.GetService<IMigrationsAssembly>();
        var type = migrations.Migrations.SingleOrDefault(pair => pair.Key.EndsWith("_RedactLegacyBillingMethodAudits")).Value;
        type.Should().NotBeNull("existing command audit details must not retain raw method phone numbers");
        var migration = migrations.CreateMigration(type!, context.Database.ProviderName!);
        foreach (var command in context.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, context.Model))
        {
            await using var sql = context.Database.GetDbConnection().CreateCommand();
            sql.CommandText = command.CommandText;
            await sql.ExecuteNonQueryAsync();
        }
        context.ChangeTracker.Clear();
        var saved = await context.AuditLogEntries.IgnoreQueryFilters().SingleAsync();
        saved.Id.Should().Be(audit.Id);
        saved.Actor.Should().Be("owner");
        saved.AfterJson.Should().NotContain("AUTH_private").And.NotContain("0241234567").And.NotContain("private-key");
    }

    [Fact]
    public void Billing_versions_are_application_generated_concurrency_tokens_and_snapshot_is_current()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=billing_model_only;Username=unused;Password=unused").Options);
        foreach (var type in new[] { typeof(Subscription), typeof(BillingPeriod), typeof(PaymentIntent),
            typeof(PaymentAttempt), typeof(PaymentMethod), typeof(ScheduledSubscriptionChange) })
        {
            var version = context.Model.FindEntityType(type)!.FindProperty("RowVersion")!;
            version.IsConcurrencyToken.Should().BeTrue();
            version.ValueGenerated.Should().Be(Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never);
        }
        context.Database.HasPendingModelChanges().Should().BeFalse();
    }

    [Fact]
    public async Task Legacy_inbox_data_migration_removes_payload_secrets_and_preserves_reference_evidence()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        await using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await context.Database.EnsureCreatedAsync();
        var inbox = new PaystackEventInbox
        {
            Reference = "legacy-safe-ref",
            EventType = "charge.success",
            PayloadHash = new string('A', 64),
            Payload = "AUTH_legacy 0551234567 owner-private@example.com"
        };
        context.Add(inbox);
        await context.SaveChangesAsync();
        var migrations = context.GetService<IMigrationsAssembly>();
        var type = migrations.Migrations.SingleOrDefault(pair => pair.Key.EndsWith("_RedactLegacyBillingInbox")).Value;
        type.Should().NotBeNull("existing signed payloads must be redacted during deployment, too");
        var migration = migrations.CreateMigration(type!, context.Database.ProviderName!);
        var generator = context.GetService<IMigrationsSqlGenerator>();
        foreach (var command in generator.Generate(migration.UpOperations, context.Model))
        {
            await using var sql = context.Database.GetDbConnection().CreateCommand();
            sql.CommandText = command.CommandText;
            await sql.ExecuteNonQueryAsync();
        }
        context.ChangeTracker.Clear();
        var saved = await context.PaystackEventInbox.SingleAsync();
        saved.Payload.Should().NotContain("AUTH_legacy").And.NotContain("0551234567").And.NotContain("owner-private@example.com");
        saved.Reference.Should().Be("legacy-safe-ref");
        saved.EventType.Should().Be("charge.success");
        saved.PayloadHash.Should().Be(new string('A', 64));
    }

    [Fact]
    public void PostgreSql_migration_backfills_periods_without_charge_or_legacy_method_activation()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=billing_script_only;Username=unused;Password=unused").Options);
        var script = context.GetService<IMigrator>().GenerateScript();
        script.Should().Contain("CREATE TABLE \"PaystackEventInbox\"");
        script.Should().Contain("legacy-migration-no-charge");
        script.Should().Contain("INSERT INTO \"BillingPeriods\"");
        script.Should().Contain("UPDATE \"Subscriptions\"");
        script.Should().NotContain("INSERT INTO \"PaymentMethods\"");
        script.Should().NotContain("DELETE FROM \"BillingInvoices\"");
        script.Should().NotContain("UPDATE \"BillingInvoices\"");
        script.Should().Contain("CREATE UNIQUE INDEX \"IX_Subscriptions_TenantId\"");
    }

    [Fact]
    public void PostgreSql_model_requires_one_subscription_and_period_and_unique_provider_reference()
    {
        using var context = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=billing_model_only;Username=unused;Password=unused").Options);
        var subscription = context.Model.FindEntityType(typeof(Subscription))!;
        subscription.GetIndexes().Should().Contain(index => index.IsUnique &&
            index.Properties.Select(property => property.Name).SequenceEqual(new[] { "TenantId" }));
        var period = context.Model.FindEntityType(typeof(BillingPeriod));
        period.Should().NotBeNull();
        period!.GetIndexes().Should().Contain(index => index.IsUnique &&
            index.Properties.Select(property => property.Name).SequenceEqual(new[] { "SubscriptionId", "StartAt", "Cycle" }));
        period.GetForeignKeys().Should().Contain(key => key.PrincipalEntityType.ClrType == typeof(Subscription) &&
            key.Properties.Select(property => property.Name).SequenceEqual(new[] { "TenantId", "SubscriptionId" }));
        var attempt = context.Model.FindEntityType(typeof(PaymentAttempt));
        attempt.Should().NotBeNull();
        attempt!.GetIndexes().Should().Contain(index => index.IsUnique &&
            index.Properties.Select(property => property.Name).SequenceEqual(new[] { "Reference" }));
    }

    [Fact]
    public async Task SQLite_rejects_duplicate_period_and_provider_reference()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var context = new AppDbContext(options);
        await context.Database.EnsureCreatedAsync();
        var tenantId = Guid.NewGuid();
        var subscriptionId = Guid.NewGuid();
        var start = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        BillingPeriod NewPeriod() => new()
        {
            TenantId = tenantId,
            SubscriptionId = subscriptionId,
            StartAt = start,
            EndAt = start.AddMonths(1),
            Cycle = BillingCycle.Monthly,
            PlanDefinitionId = Guid.NewGuid(),
        };
        context.Set<BillingPeriod>().Add(NewPeriod());
        await context.SaveChangesAsync();
        context.Set<BillingPeriod>().Add(NewPeriod());
        await FluentActions.Invoking(() => context.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();

        context.ChangeTracker.Clear();
        context.Set<PaymentAttempt>().Add(new PaymentAttempt { TenantId = tenantId, Reference = "paystack-reference", PaymentIntentId = Guid.NewGuid() });
        await context.SaveChangesAsync();
        context.Set<PaymentAttempt>().Add(new PaymentAttempt { TenantId = tenantId, Reference = "paystack-reference", PaymentIntentId = Guid.NewGuid() });
        await FluentActions.Invoking(() => context.SaveChangesAsync()).Should().ThrowAsync<DbUpdateException>();
    }
}
