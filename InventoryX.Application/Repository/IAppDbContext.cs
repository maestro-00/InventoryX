using InventoryX.Domain.Models;
using InventoryX.Domain.Models.Auditing;
using InventoryX.Domain.Models.Catalog;
using InventoryX.Domain.Models.Common;
using InventoryX.Domain.Models.Inventory;
using InventoryX.Domain.Models.Purchasing;
using InventoryX.Domain.Models.Selling;
using InventoryX.Domain.Models.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace InventoryX.Application.Repository
{
    /// <summary>
    /// Application-layer view of the persistence context. Implemented by
    /// Infrastructure's AppDbContext; tenant scoping is enforced there via
    /// global query filters and the SaveChanges interceptor.
    /// </summary>
    public interface IAppDbContext
    {
        DbSet<Tenant> Tenants { get; }
        DbSet<User> Users { get; }
        DbSet<PlanDefinition> PlanDefinitions { get; }
        DbSet<Subscription> Subscriptions { get; }
        DbSet<BillingPeriod> BillingPeriods { get; }
        DbSet<BillingQuote> BillingQuotes { get; }
        DbSet<PaymentIntent> PaymentIntents { get; }
        DbSet<BillingIdempotencyRecord> BillingIdempotencyRecords { get; }
        DbSet<OperationIdentity> OperationIdentities { get; }
        DbSet<ApprovalChallenge> ApprovalChallenges { get; }
        DbSet<ApprovalGrant> ApprovalGrants { get; }
        DbSet<PaymentAttempt> PaymentAttempts { get; }
        DbSet<PaymentMethod> PaymentMethods { get; }
        DbSet<ScheduledSubscriptionChange> ScheduledSubscriptionChanges { get; }
        DbSet<PaystackEventInbox> PaystackEventInbox { get; }
        DbSet<BillingInvoice> BillingInvoices { get; }
        DbSet<OutboxMessage> OutboxMessages { get; }
        DbSet<UsageCounter> UsageCounters { get; }
        DbSet<RegisterPin> RegisterPins { get; }
        DbSet<Role> AppRoles { get; }
        DbSet<AuditLogEntry> AuditLogEntries { get; }
        DbSet<Notification> Notifications { get; }
        DbSet<NotificationPreference> NotificationPreferences { get; }
        DbSet<NotificationReadState> NotificationReadStates { get; }
        DbSet<NotificationDigestDelivery> NotificationDigestDeliveries { get; }
        DbSet<ReportExportJob> ReportExportJobs { get; }
        DbSet<ReportSchedule> ReportSchedules { get; }
        DbSet<TaxTreatment> TaxTreatments { get; }

        DbSet<Location> Locations { get; }
        DbSet<Category> Categories { get; }
        DbSet<Product> Products { get; }
        DbSet<ProductVariant> ProductVariants { get; }
        DbSet<StockLevel> StockLevels { get; }
        DbSet<StockMovement> StockMovements { get; }
        DbSet<StockTransfer> StockTransfers { get; }
        DbSet<StockTransferLine> StockTransferLines { get; }
        DbSet<StockTransferReceipt> StockTransferReceipts { get; }
        DbSet<StockTransferReceiptLine> StockTransferReceiptLines { get; }
        DbSet<StockAdjustment> StockAdjustments { get; }
        DbSet<StockAdjustmentLine> StockAdjustmentLines { get; }
        DbSet<AdjustmentReason> AdjustmentReasons { get; }
        DbSet<StockCount> StockCounts { get; }
        DbSet<StockCountLine> StockCountLines { get; }
        DbSet<Register> Registers { get; }
        DbSet<FavouritesLayout> FavouritesLayouts { get; }
        DbSet<Shift> Shifts { get; }
        DbSet<CashMovement> CashMovements { get; }
        DbSet<Sale> Sales { get; }
        DbSet<SaleLine> SaleLines { get; }
        DbSet<SalePayment> SalePayments { get; }
        DbSet<Receipt> Receipts { get; }
        DbSet<ReceiptDeliveryLog> ReceiptDeliveryLogs { get; }
        DbSet<ReturnTransaction> ReturnTransactions { get; }
        DbSet<ReturnLine> ReturnLines { get; }
        DbSet<ImportJob> ImportJobs { get; }
        DbSet<Supplier> Suppliers { get; }
        DbSet<SupplierProduct> SupplierProducts { get; }
        DbSet<PurchaseOrder> PurchaseOrders { get; }
        DbSet<PurchaseOrderLine> PurchaseOrderLines { get; }
        DbSet<Batch> Batches { get; }
        DbSet<GoodsReceipt> GoodsReceipts { get; }
        DbSet<GoodsReceiptLine> GoodsReceiptLines { get; }
        DbSet<SupplierInvoice> SupplierInvoices { get; }
        DbSet<SupplierInvoiceLine> SupplierInvoiceLines { get; }
        DbSet<LandedCostAllocation> LandedCostAllocations { get; }
        DbSet<LandedCostAllocationLine> LandedCostAllocationLines { get; }
        DbSet<InventoryX.Domain.Models.Sync.RejectedOfflineSale> RejectedOfflineSales { get; }

        /// <summary>Discard tracked state after a rolled-back unit of work before replaying authoritative records.</summary>
        void DiscardChanges();
        Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
        DatabaseFacade Database { get; }
    }
}
