using System.Reflection;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Sync;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Infrastructure.Data
{
    public class AppDbContext(DbContextOptions<AppDbContext> options, ITenantContext? tenantContext = null)
        : IdentityDbContext<User>(options), IAppDbContext, IDataProtectionKeyContext
    {
        private readonly ITenantContext? _tenantContext = tenantContext;

        /// <summary>Tenant the global query filters scope every tenant-owned set to.</summary>
        public Guid? CurrentTenantId => _tenantContext?.TenantId;

        public void DiscardChanges() => ChangeTracker.Clear();

        public DbSet<Tenant> Tenants => Set<Tenant>();
        public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
        public DbSet<PlanDefinition> PlanDefinitions => Set<PlanDefinition>();
        public DbSet<Subscription> Subscriptions => Set<Subscription>();
        public DbSet<BillingPeriod> BillingPeriods => Set<BillingPeriod>();
        public DbSet<BillingQuote> BillingQuotes => Set<BillingQuote>();
        public DbSet<PaymentIntent> PaymentIntents => Set<PaymentIntent>();
        public DbSet<BillingIdempotencyRecord> BillingIdempotencyRecords => Set<BillingIdempotencyRecord>();
        public DbSet<OperationIdentity> OperationIdentities => Set<OperationIdentity>();
        public DbSet<ApprovalChallenge> ApprovalChallenges => Set<ApprovalChallenge>();
        public DbSet<ApprovalGrant> ApprovalGrants => Set<ApprovalGrant>();
        public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();
        public DbSet<PaymentMethod> PaymentMethods => Set<PaymentMethod>();
        public DbSet<ScheduledSubscriptionChange> ScheduledSubscriptionChanges => Set<ScheduledSubscriptionChange>();
        public DbSet<PaystackEventInbox> PaystackEventInbox => Set<PaystackEventInbox>();
        public DbSet<ProcessedWebhookEvent> ProcessedWebhookEvents => Set<ProcessedWebhookEvent>();
        public DbSet<BillingInvoice> BillingInvoices => Set<BillingInvoice>();
        public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
        public DbSet<UsageCounter> UsageCounters => Set<UsageCounter>();
        public DbSet<RegisterPin> RegisterPins => Set<RegisterPin>();
        public DbSet<Role> AppRoles => Set<Role>();
        public DbSet<AuditLogEntry> AuditLogEntries => Set<AuditLogEntry>();
        public DbSet<Notification> Notifications => Set<Notification>();
        public DbSet<NotificationPreference> NotificationPreferences => Set<NotificationPreference>();
        public DbSet<NotificationReadState> NotificationReadStates => Set<NotificationReadState>();
        public DbSet<NotificationDigestDelivery> NotificationDigestDeliveries => Set<NotificationDigestDelivery>();
        public DbSet<ReportExportJob> ReportExportJobs => Set<ReportExportJob>();
        public DbSet<ReportSchedule> ReportSchedules => Set<ReportSchedule>();
        public DbSet<TaxTreatment> TaxTreatments => Set<TaxTreatment>();

        public DbSet<Location> Locations => Set<Location>();
        public DbSet<Category> Categories => Set<Category>();
        public DbSet<Product> Products => Set<Product>();
        public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
        public DbSet<StockLevel> StockLevels => Set<StockLevel>();
        public DbSet<StockMovement> StockMovements => Set<StockMovement>();
        public DbSet<StockTransfer> StockTransfers => Set<StockTransfer>();
        public DbSet<StockTransferLine> StockTransferLines => Set<StockTransferLine>();
        public DbSet<StockTransferReceipt> StockTransferReceipts => Set<StockTransferReceipt>();
        public DbSet<StockTransferReceiptLine> StockTransferReceiptLines => Set<StockTransferReceiptLine>();
        public DbSet<StockAdjustment> StockAdjustments => Set<StockAdjustment>();
        public DbSet<StockAdjustmentLine> StockAdjustmentLines => Set<StockAdjustmentLine>();
        public DbSet<AdjustmentReason> AdjustmentReasons => Set<AdjustmentReason>();
        public DbSet<StockCount> StockCounts => Set<StockCount>();
        public DbSet<StockCountLine> StockCountLines => Set<StockCountLine>();
        public DbSet<Register> Registers => Set<Register>();
        public DbSet<FavouritesLayout> FavouritesLayouts => Set<FavouritesLayout>();
        public DbSet<Shift> Shifts => Set<Shift>();
        public DbSet<CashMovement> CashMovements => Set<CashMovement>();
        public DbSet<Sale> Sales => Set<Sale>();
        public DbSet<SaleLine> SaleLines => Set<SaleLine>();
        public DbSet<SalePayment> SalePayments => Set<SalePayment>();
        public DbSet<Receipt> Receipts => Set<Receipt>();
        public DbSet<ReceiptDeliveryLog> ReceiptDeliveryLogs => Set<ReceiptDeliveryLog>();
        public DbSet<ReturnTransaction> ReturnTransactions => Set<ReturnTransaction>();
        public DbSet<ReturnLine> ReturnLines => Set<ReturnLine>();
        public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
        public DbSet<Supplier> Suppliers => Set<Supplier>();
        public DbSet<SupplierProduct> SupplierProducts => Set<SupplierProduct>();
        public DbSet<PurchaseOrder> PurchaseOrders => Set<PurchaseOrder>();
        public DbSet<PurchaseOrderLine> PurchaseOrderLines => Set<PurchaseOrderLine>();
        public DbSet<Batch> Batches => Set<Batch>();
        public DbSet<GoodsReceipt> GoodsReceipts => Set<GoodsReceipt>();
        public DbSet<GoodsReceiptLine> GoodsReceiptLines => Set<GoodsReceiptLine>();
        public DbSet<SupplierInvoice> SupplierInvoices => Set<SupplierInvoice>();
        public DbSet<SupplierInvoiceLine> SupplierInvoiceLines => Set<SupplierInvoiceLine>();
        public DbSet<LandedCostAllocation> LandedCostAllocations => Set<LandedCostAllocation>();
        public DbSet<LandedCostAllocationLine> LandedCostAllocationLines => Set<LandedCostAllocationLine>();
        public DbSet<RejectedOfflineSale> RejectedOfflineSales => Set<RejectedOfflineSale>();

        protected override void OnModelCreating(ModelBuilder builder)
        {
            base.OnModelCreating(builder);

            builder.Entity<Tenant>().HasIndex(t => t.Name);

            builder.Entity<PlanDefinition>().HasIndex(p => new { p.Tier, p.IsActive });

            builder.Entity<Subscription>()
                .HasOne(s => s.Plan).WithMany().HasForeignKey(s => s.PlanDefinitionId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<Subscription>().HasIndex(s => new { s.TenantId, s.Status });
            builder.Entity<Subscription>().HasIndex(s => s.TenantId).IsUnique();
            builder.Entity<BillingPeriod>().HasOne<Subscription>().WithMany()
                .HasForeignKey(p => new { p.TenantId, p.SubscriptionId })
                .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<PaymentIntent>().HasOne<Subscription>().WithMany()
                .HasForeignKey(i => new { i.TenantId, i.SubscriptionId })
                .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<PaymentIntent>().HasOne<BillingPeriod>().WithMany()
                .HasForeignKey(i => new { i.TenantId, i.BillingPeriodId })
                .HasPrincipalKey(p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<PaymentAttempt>().HasOne<PaymentIntent>().WithMany()
                .HasForeignKey(a => new { a.TenantId, a.PaymentIntentId })
                .HasPrincipalKey(i => new { i.TenantId, i.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<PaymentAttempt>().HasOne<PaymentMethod>().WithMany()
                .HasForeignKey(a => new { a.TenantId, a.PaymentMethodId })
                .HasPrincipalKey(m => new { m.TenantId, m.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<ScheduledSubscriptionChange>().HasOne<Subscription>().WithMany()
                .HasForeignKey(c => new { c.TenantId, c.SubscriptionId })
                .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<Subscription>().HasOne<PaymentMethod>().WithMany()
                .HasForeignKey(s => new { s.TenantId, s.CurrentPaymentMethodId })
                .HasPrincipalKey(m => new { m.TenantId, m.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<BillingPeriod>().HasIndex(p => new { p.SubscriptionId, p.StartAt, p.Cycle }).IsUnique();
            builder.Entity<BillingQuote>().HasIndex(q => new { q.TenantId, q.ExpiresAt });
            builder.Entity<BillingQuote>().HasOne<Subscription>().WithMany()
                .HasForeignKey(q => new { q.TenantId, q.SubscriptionId })
                .HasPrincipalKey(s => new { s.TenantId, s.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<BillingQuote>().Property(q => q.BaseAmount).HasPrecision(18, 4);
            builder.Entity<BillingQuote>().Property(q => q.TaxAmount).HasPrecision(18, 4);
            builder.Entity<BillingQuote>().Property(q => q.TotalAmount).HasPrecision(18, 4);
            builder.Entity<BillingQuote>().Property(q => q.NextRenewalTotal).HasPrecision(18, 4);
            builder.Entity<BillingPeriod>().HasIndex(p => new { p.TenantId, p.Status, p.EndAt });
            builder.Entity<BillingPeriod>().Property(p => p.BaseAmount).HasPrecision(18, 4);
            builder.Entity<BillingPeriod>().Property(p => p.TaxAmount).HasPrecision(18, 4);
            builder.Entity<BillingPeriod>().Property(p => p.TotalAmount).HasPrecision(18, 4);
            builder.Entity<PaymentIntent>().HasIndex(i => new { i.TenantId, i.IdempotencyKey }).IsUnique();
            builder.Entity<BillingIdempotencyRecord>().HasIndex(i => new { i.TenantId, i.Key }).IsUnique();
            builder.Entity<BillingIdempotencyRecord>().Property(i => i.Key).HasMaxLength(200);
            builder.Entity<BillingIdempotencyRecord>().Property(i => i.RequestHash).HasMaxLength(64);
            builder.Entity<PaymentIntent>().HasIndex(i => new { i.BillingPeriodId, i.Purpose })
                .IsUnique().HasFilter("\"BillingPeriodId\" IS NOT NULL AND \"Purpose\" = 1");
            builder.Entity<PaymentIntent>().Property(i => i.BaseAmount).HasPrecision(18, 4);
            builder.Entity<PaymentIntent>().Property(i => i.TaxAmount).HasPrecision(18, 4);
            builder.Entity<PaymentIntent>().Property(i => i.TotalAmount).HasPrecision(18, 4);
            builder.Entity<PaymentAttempt>().HasIndex(a => a.Reference).IsUnique();
            builder.Entity<PaymentAttempt>().HasIndex(a => new { a.PaymentIntentId, a.Status });
            builder.Entity<PaymentAttempt>().Property(a => a.Amount).HasPrecision(18, 4);
            builder.Entity<PaymentMethod>().HasIndex(m => new { m.TenantId, m.Status })
                .IsUnique().HasFilter("\"Status\" = 1");
            builder.Entity<ScheduledSubscriptionChange>().HasIndex(c => new { c.SubscriptionId, c.Status })
                .IsUnique().HasFilter("\"Status\" = 0");
            builder.Entity<ScheduledSubscriptionChange>().Property(c => c.QuotedNextPeriodAmount).HasPrecision(18, 4);
            builder.Entity<PaystackEventInbox>().HasIndex(e => e.ProviderEventId)
                .IsUnique().HasFilter("\"ProviderEventId\" IS NOT NULL");
            builder.Entity<PaystackEventInbox>().HasIndex(e => new { e.PayloadHash, e.Reference, e.EventType }).IsUnique();
            builder.Entity<BillingInvoice>().HasIndex(i => i.PaymentIntentId)
                .IsUnique().HasFilter("\"PaymentIntentId\" IS NOT NULL");
            builder.Entity<BillingInvoice>().HasOne<BillingPeriod>().WithMany()
                .HasForeignKey(i => new { i.TenantId, i.BillingPeriodId })
                .HasPrincipalKey(p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<BillingInvoice>().HasOne<PaymentIntent>().WithMany()
                .HasForeignKey(i => new { i.TenantId, i.PaymentIntentId })
                .HasPrincipalKey(p => new { p.TenantId, p.Id }).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<ProcessedWebhookEvent>().HasIndex(item => item.EventId).IsUnique();
            builder.Entity<BillingInvoice>().HasIndex(item => new { item.TenantId, item.Number }).IsUnique();
            builder.Entity<BillingInvoice>().HasIndex(item => item.PaymentReference).IsUnique().HasFilter("\"PaymentReference\" IS NOT NULL");
            builder.Entity<OutboxMessage>().HasIndex(item => new { item.ProcessedAt, item.AvailableAt, item.ClaimExpiresAt });
            builder.Entity<OutboxMessage>().HasIndex(item => new { item.TenantId, item.IdempotencyKey })
                .IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
            builder.Entity<OutboxMessage>().Property(item => item.IdempotencyKey).HasMaxLength(450);

            builder.Entity<UsageCounter>()
                .HasIndex(c => new { c.TenantId, c.Metric, c.PeriodKey }).IsUnique();

            builder.Entity<OperationIdentity>(entity =>
            {
                entity.Property(item => item.ActorId).HasMaxLength(450).IsRequired();
                entity.Property(item => item.OperationKind).HasMaxLength(120).IsRequired();
                entity.Property(item => item.Key).HasMaxLength(200).IsRequired();
                entity.Property(item => item.PayloadHash).HasMaxLength(128).IsRequired();
                entity.Property(item => item.State).HasConversion<string>().HasMaxLength(24);
                entity.Property(item => item.ResultReferenceType).HasMaxLength(120);
                entity.Property(item => item.ResultReferenceId).HasMaxLength(450);
                entity.Property(item => item.SafeErrorCode).HasMaxLength(120);
                entity.HasIndex(item => new { item.TenantId, item.ActorId, item.OperationKind, item.Key })
                    .IsUnique().HasDatabaseName("UX_OperationIdentities_Tenant_Actor_Kind_Key");
            });

            builder.Entity<ApprovalChallenge>(entity =>
            {
                entity.Property(item => item.RequesterUserId).HasMaxLength(450).IsRequired();
                entity.Property(item => item.ManagerUserId).HasMaxLength(450).IsRequired();
                entity.Property(item => item.Action).HasMaxLength(40).IsRequired();
                entity.Property(item => item.ReviewDigest).HasMaxLength(128).IsRequired();
                entity.Property(item => item.SourceVersion).HasMaxLength(128).IsRequired();
                entity.Property(item => item.OperationKey).HasMaxLength(200).IsRequired();
                entity.Property(item => item.ProtectedReviewPayload).IsRequired();
                entity.Property(item => item.Amount).HasPrecision(18, 4);
                entity.Property(item => item.Status).HasConversion<string>().HasMaxLength(24);
                entity.HasIndex(item => new { item.TenantId, item.RequesterUserId, item.OperationKey }).IsUnique()
                    .HasDatabaseName("UX_ApprovalChallenges_Tenant_Requester_Operation");
                entity.HasIndex(item => new { item.TenantId, item.ExpiresAtUtc });
            });
            builder.Entity<ApprovalGrant>(entity =>
            {
                entity.Property(item => item.RequesterUserId).HasMaxLength(450).IsRequired();
                entity.Property(item => item.ApproverUserId).HasMaxLength(450).IsRequired();
                entity.Property(item => item.Action).HasMaxLength(40).IsRequired();
                entity.Property(item => item.ReviewDigest).HasMaxLength(128).IsRequired();
                entity.Property(item => item.SourceVersion).HasMaxLength(128).IsRequired();
                entity.Property(item => item.OperationKey).HasMaxLength(200).IsRequired();
                entity.Property(item => item.ConsumedOperationKey).HasMaxLength(200);
                entity.Property(item => item.Amount).HasPrecision(18, 4);
                entity.HasIndex(item => new { item.TenantId, item.OperationKey }).IsUnique()
                    .HasDatabaseName("UX_ApprovalGrants_Tenant_Operation");
                entity.HasIndex(item => new { item.TenantId, item.ExpiresAtUtc });
                entity.HasOne<ApprovalChallenge>().WithMany().HasForeignKey(item => item.ChallengeId)
                    .OnDelete(DeleteBehavior.Restrict);
            });

            builder.Entity<Role>().HasIndex(r => r.Name).IsUnique();

            builder.Entity<AuditLogEntry>().HasIndex(a => new { a.TenantId, a.OccurredAt });

            builder.Entity<Notification>()
                .HasIndex(n => new { n.TenantId, n.ConsolidationKey, n.Channel });
            builder.Entity<NotificationPreference>().Property(item => item.UserId).HasMaxLength(450);
            builder.Entity<NotificationPreference>().Property(item => item.Threshold).HasPrecision(18, 4);
            builder.Entity<NotificationPreference>()
                .HasIndex(item => new { item.TenantId, item.UserId, item.Type, item.Channel }).IsUnique();
            builder.Entity<NotificationReadState>().Property(item => item.UserId).HasMaxLength(450);
            builder.Entity<NotificationReadState>()
                .HasIndex(item => new { item.TenantId, item.UserId, item.NotificationId }).IsUnique();
            builder.Entity<NotificationReadState>().HasOne(item => item.Notification).WithMany()
                .HasForeignKey(item => item.NotificationId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<NotificationDigestDelivery>().Property(item => item.UserId).HasMaxLength(450);
            builder.Entity<NotificationDigestDelivery>().Property(item => item.PeriodKey).HasMaxLength(32);
            builder.Entity<NotificationDigestDelivery>()
                .HasIndex(item => new { item.TenantId, item.UserId, item.DigestType, item.PeriodKey }).IsUnique();
            builder.Entity<ReportExportJob>().HasIndex(job => new { job.TenantId, job.Status, job.RequestedAt });
            builder.Entity<ReportSchedule>().HasIndex(schedule => new { schedule.TenantId, schedule.IsActive, schedule.NextRunAt });
            builder.Entity<ReportSchedule>().Property(schedule => schedule.Version).IsConcurrencyToken();

            builder.Entity<TaxTreatment>().HasIndex(t => t.Code).IsUnique();

            builder.Entity<User>().HasIndex(u => u.TenantId);
            builder.Entity<RegisterPin>().HasIndex(p => new { p.TenantId, p.UserId }).IsUnique();

            builder.Entity<Category>()
                .HasIndex(c => new { c.TenantId, c.Name, c.ParentId }).IsUnique();
            builder.Entity<Category>()
                .HasOne(c => c.Parent).WithMany().HasForeignKey(c => c.ParentId).OnDelete(DeleteBehavior.Restrict);

            builder.Entity<Product>()
                .HasIndex(p => new { p.TenantId, p.Sku }).IsUnique().HasFilter("\"Sku\" IS NOT NULL");
            builder.Entity<Product>().HasIndex(p => new { p.TenantId, p.Barcode });
            builder.Entity<Product>()
                .HasOne(p => p.Category).WithMany().HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.SetNull);
            builder.Entity<Product>()
                .HasOne(p => p.TaxTreatment).WithMany().HasForeignKey(p => p.TaxTreatmentId).OnDelete(DeleteBehavior.Restrict);

            builder.Entity<ProductVariant>()
                .HasOne(v => v.Product).WithMany(p => p.Variants).HasForeignKey(v => v.ProductId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<ProductVariant>()
                .HasIndex(v => new { v.TenantId, v.Sku }).IsUnique().HasFilter("\"Sku\" IS NOT NULL");

            builder.Entity<StockLevel>()
                .HasIndex(s => new { s.TenantId, s.ProductId, s.VariantId, s.LocationId, s.BatchId }).IsUnique();

            builder.Entity<StockMovement>()
                .HasIndex(m => new { m.TenantId, m.ProductId, m.OccurredAt });
            builder.Entity<StockMovement>()
                .HasIndex(m => new { m.TenantId, m.LocationId, m.OccurredAt });
            builder.Entity<StockTransfer>().HasIndex(t => new { t.TenantId, t.Status });
            builder.Entity<StockTransfer>()
                .HasMany(t => t.Lines).WithOne().HasForeignKey(line => line.StockTransferId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<StockTransfer>().Property(transfer => transfer.ProtocolVersion)
                .HasConversion<int>().HasDefaultValue(StockTransferProtocolVersion.LegacyV1);
            builder.Entity<StockTransferLine>().Property(line => line.CumulativeQtyReceived).HasPrecision(18, 3);
            builder.Entity<StockTransferReceipt>(entity =>
            {
                entity.Property(receipt => receipt.ClientOperationId).HasMaxLength(200).IsRequired();
                entity.Property(receipt => receipt.ExpectedTransferVersion).HasMaxLength(128).IsRequired();
                entity.Property(receipt => receipt.ResultingTransferVersion).HasMaxLength(128).IsRequired();
                entity.Property(receipt => receipt.DiscrepancyReason).HasMaxLength(500);
                entity.HasIndex(receipt => new { receipt.TenantId, receipt.StockTransferId, receipt.ClientOperationId })
                    .IsUnique().HasDatabaseName("UX_StockTransferReceipts_Tenant_Transfer_ClientOperation");
                entity.HasIndex(receipt => receipt.OperationId).IsUnique()
                    .HasDatabaseName("UX_StockTransferReceipts_Operation");
                entity.HasOne<StockTransfer>().WithMany(transfer => transfer.Receipts)
                    .HasForeignKey(receipt => receipt.StockTransferId).OnDelete(DeleteBehavior.Cascade);
                entity.HasOne<OperationIdentity>().WithMany().HasForeignKey(receipt => receipt.OperationId)
                    .OnDelete(DeleteBehavior.Restrict);
                entity.HasOne<AuditLogEntry>().WithMany().HasForeignKey(receipt => receipt.AuditLogId)
                    .OnDelete(DeleteBehavior.SetNull);
                entity.HasMany(receipt => receipt.Lines).WithOne()
                    .HasForeignKey(line => line.StockTransferReceiptId).OnDelete(DeleteBehavior.Cascade);
            });
            builder.Entity<StockTransferReceiptLine>(entity =>
            {
                entity.Property(line => line.QuantityReceived).HasPrecision(18, 3);
                entity.Property(line => line.OutstandingQuantityAfter).HasPrecision(18, 3);
                entity.Property(line => line.DiscrepancyReason).HasMaxLength(500);
                entity.HasOne<StockTransferLine>().WithMany().HasForeignKey(line => line.StockTransferLineId)
                    .OnDelete(DeleteBehavior.Restrict);
            });
            builder.Entity<StockAdjustment>().HasIndex(adjustment => new { adjustment.TenantId, adjustment.Status });
            builder.Entity<StockAdjustment>()
                .HasMany(adjustment => adjustment.Lines).WithOne().HasForeignKey(line => line.StockAdjustmentId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<AdjustmentReason>().HasIndex(reason => new { reason.TenantId, reason.Code }).IsUnique();
            builder.Entity<StockCount>().HasIndex(count => new { count.TenantId, count.LocationId, count.Status });
            builder.Entity<StockCount>().Property(count => count.ReviewerReason).HasMaxLength(500);
            builder.Entity<StockCount>().HasMany(count => count.Lines).WithOne().HasForeignKey(line => line.StockCountId).OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Register>().HasIndex(r => new { r.TenantId, r.LocationId });
            builder.Entity<FavouritesLayout>()
                .HasIndex(f => new { f.TenantId, f.RegisterId }).IsUnique();
            builder.Entity<FavouritesLayout>()
                .HasOne(f => f.Register).WithMany().HasForeignKey(f => f.RegisterId).OnDelete(DeleteBehavior.Cascade);

            builder.Entity<Shift>().HasIndex(s => new { s.TenantId, s.RegisterId, s.Status });
            builder.Entity<CashMovement>().HasIndex(item => new { item.TenantId, item.ShiftId, item.RecordedAt });

            builder.Entity<Sale>()
                .HasIndex(s => new { s.TenantId, s.ClientSaleId }).IsUnique();
            builder.Entity<Sale>().HasIndex(s => new { s.TenantId, s.OccurredAt });
            builder.Entity<Sale>()
                .HasMany(s => s.Lines).WithOne().HasForeignKey(l => l.SaleId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<Sale>()
                .HasMany(s => s.Payments).WithOne().HasForeignKey(p => p.SaleId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<Receipt>().HasIndex(r => new { r.TenantId, r.SequenceNumber }).IsUnique();
            builder.Entity<Receipt>().HasIndex(r => new { r.TenantId, r.Number }).IsUnique();
            builder.Entity<Receipt>().HasIndex(r => new { r.TenantId, r.SaleId }).IsUnique();
            builder.Entity<Receipt>().HasOne(r => r.Sale).WithMany().HasForeignKey(r => r.SaleId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<ReceiptDeliveryLog>().HasIndex(log => new { log.TenantId, log.ReceiptId, log.DeliveredAt });
            builder.Entity<ReceiptDeliveryLog>()
                .HasOne<Receipt>().WithMany().HasForeignKey(log => log.ReceiptId).OnDelete(DeleteBehavior.Restrict);

            builder.Entity<ReturnTransaction>().HasIndex(r => new { r.TenantId, r.OriginalSaleId });
            builder.Entity<ReturnTransaction>()
                .HasOne(r => r.OriginalSale).WithMany().HasForeignKey(r => r.OriginalSaleId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<ReturnTransaction>()
                .HasMany(r => r.Lines).WithOne().HasForeignKey(l => l.ReturnTransactionId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<ReturnLine>().HasIndex(l => new { l.TenantId, l.SaleLineId });
            builder.Entity<Supplier>().HasIndex(item => new { item.TenantId, item.Name }).IsUnique();
            builder.Entity<PurchaseOrder>().HasIndex(item => new { item.TenantId, item.Status, item.RequiredBy });
            builder.Entity<PurchaseOrder>().HasOne(item => item.Supplier).WithMany().HasForeignKey(item => item.SupplierId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<SupplierProduct>().HasIndex(item => new { item.TenantId, item.SupplierId, item.ProductId }).IsUnique();
            builder.Entity<PurchaseOrder>().HasMany(item => item.Lines).WithOne().HasForeignKey(item => item.PurchaseOrderId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<Batch>().HasIndex(item => new { item.TenantId, item.ProductId, item.VariantId, item.BatchNumber }).IsUnique();
            builder.Entity<Batch>().HasIndex(item => new { item.TenantId, item.ExpiresAt });
            builder.Entity<GoodsReceipt>().HasIndex(item => new { item.TenantId, item.ReceiptNumber }).IsUnique();
            builder.Entity<GoodsReceipt>().HasMany(item => item.Lines).WithOne().HasForeignKey(item => item.GoodsReceiptId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<GoodsReceiptLine>().HasOne<Batch>().WithMany().HasForeignKey(item => item.BatchId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<SupplierInvoice>().HasIndex(item => new { item.TenantId, item.InvoiceNumber, item.SupplierId }).IsUnique();
            builder.Entity<SupplierInvoice>().HasOne(item => item.Supplier).WithMany().HasForeignKey(item => item.SupplierId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<SupplierInvoice>().HasOne(item => item.PurchaseOrder).WithMany().HasForeignKey(item => item.PurchaseOrderId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<SupplierInvoice>().HasMany(item => item.Lines).WithOne().HasForeignKey(item => item.SupplierInvoiceId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<SupplierInvoice>().Ignore(item => item.TotalAmount);
            builder.Entity<LandedCostAllocation>().HasMany(item => item.Lines).WithOne().HasForeignKey(item => item.LandedCostAllocationId).OnDelete(DeleteBehavior.Cascade);
            builder.Entity<LandedCostAllocation>().HasOne<GoodsReceipt>().WithMany().HasForeignKey(item => item.GoodsReceiptId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<LandedCostAllocationLine>().HasOne<GoodsReceiptLine>().WithMany().HasForeignKey(item => item.GoodsReceiptLineId).OnDelete(DeleteBehavior.Restrict);
            builder.Entity<LandedCostAllocation>().HasIndex(item => new { item.TenantId, item.GoodsReceiptId, item.AllocatedAt });
            builder.Entity<LandedCostAllocationLine>().HasIndex(item => new { item.TenantId, item.GoodsReceiptLineId });
            builder.Entity<RejectedOfflineSale>()
                .HasIndex(item => new { item.TenantId, item.ClientSaleId, item.Status });

            ApplyTenantQueryFilters(builder);
            ConfigureRowVersionColumns(builder);
        }

        private static void ConfigureRowVersionColumns(ModelBuilder builder)
        {
            foreach (var entityType in builder.Model.GetEntityTypes())
            {
                if (entityType.FindProperty("RowVersion") is null)
                    continue;

                var version = builder.Entity(entityType.ClrType)
                    .Property("RowVersion")
                    .HasColumnType("bytea")
                    .IsConcurrencyToken();
                if (entityType.ClrType == typeof(Subscription) || entityType.ClrType == typeof(BillingPeriod)
                    || entityType.ClrType == typeof(PaymentIntent) || entityType.ClrType == typeof(PaymentAttempt)
                    || entityType.ClrType == typeof(PaymentMethod) || entityType.ClrType == typeof(ScheduledSubscriptionChange)
                    || entityType.ClrType == typeof(Sale) || entityType.ClrType == typeof(StockLevel) || entityType.ClrType == typeof(StockCount)
                    || entityType.ClrType == typeof(StockTransfer) || entityType.ClrType == typeof(PurchaseOrder)
                    || entityType.ClrType == typeof(GoodsReceipt))
                    version.ValueGeneratedNever();
                else
                    version.ValueGeneratedOnAddOrUpdate();
            }
        }

        /// <summary>
        /// Applies the release-blocking tenant isolation filter (constitution G6)
        /// to every root entity deriving from BaseModel.
        /// </summary>
        private void ApplyTenantQueryFilters(ModelBuilder builder)
        {
            var applyMethod = typeof(AppDbContext)
                .GetMethod(nameof(ApplyTenantFilter), BindingFlags.NonPublic | BindingFlags.Instance)!;

            foreach (var entityType in builder.Model.GetEntityTypes())
            {
                if (entityType.BaseType is null && typeof(BaseModel).IsAssignableFrom(entityType.ClrType))
                {
                    applyMethod.MakeGenericMethod(entityType.ClrType).Invoke(this, [builder]);
                }
            }
        }

        private void ApplyTenantFilter<TEntity>(ModelBuilder builder) where TEntity : BaseModel
        {
            builder.Entity<TEntity>()
                .HasQueryFilter(e => CurrentTenantId != null && e.TenantId == CurrentTenantId);
        }
    }
}
