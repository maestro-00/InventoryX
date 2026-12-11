using System.Security.Cryptography.X509Certificates;
using InventoryX.Application.Options;
using InventoryX.Application.Repository;
using InventoryX.Application.Services.IServices;
using InventoryX.Infrastructure.BackgroundJobs;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace InventoryX.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration, IHostEnvironment? hostEnvironment = null)
    {
        services.AddTransient<Microsoft.AspNetCore.Identity.UI.Services.IEmailSender, EmailSender>();
        services.AddTransient<IAttachmentEmailSender, EmailSender>();
        services.AddMemoryCache();
        services.AddHttpContextAccessor();
        var dataProtection = services.AddDataProtection()
            .SetApplicationName("InventoryX")
            .PersistKeysToDbContext<AppDbContext>();
        var encodedCertificate = configuration["DataProtection:KeyEncryptionCertificatePfx"];
        if (!string.IsNullOrWhiteSpace(encodedCertificate))
        {
            var certificate = X509CertificateLoader.LoadPkcs12(
                Convert.FromBase64String(encodedCertificate),
                configuration["DataProtection:KeyEncryptionCertificatePassword"],
                X509KeyStorageFlags.EphemeralKeySet);
            if (!certificate.HasPrivateKey)
                throw new InvalidOperationException("The Data Protection key encryption certificate must include its private key.");
            dataProtection.ProtectKeysWithCertificate(certificate);
            var decryptCertificates = new List<X509Certificate2> { certificate };
            foreach (var previousCertificate in configuration.GetSection("DataProtection:KeyDecryptionCertificates").GetChildren())
            {
                var previousPfx = previousCertificate["Pfx"];
                if (string.IsNullOrWhiteSpace(previousPfx))
                    throw new InvalidOperationException("Each Data Protection key decryption certificate entry must include Pfx.");
                var previous = X509CertificateLoader.LoadPkcs12(
                    Convert.FromBase64String(previousPfx), previousCertificate["Password"], X509KeyStorageFlags.EphemeralKeySet);
                if (!previous.HasPrivateKey)
                    throw new InvalidOperationException("Each Data Protection key decryption certificate must include its private key.");
                decryptCertificates.Add(previous);
            }
            dataProtection.UnprotectKeysWithAnyCertificate(decryptCertificates.ToArray());
        }
        else if (hostEnvironment?.IsProduction() == true)
        {
            throw new InvalidOperationException(
                "Production requires DataProtection:KeyEncryptionCertificatePfx and its password to encrypt the shared key ring at rest.");
        }

        services.AddScoped<ITenantContext, HttpTenantContext>();
        services.AddScoped<TenantSaveChangesInterceptor>();

        services.AddDbContext<AppDbContext>((serviceProvider, options) =>
        {
            // Billing owns explicit transactions and may contact the payment provider inside
            // them. EF's retrying strategy rejects those transactions, and retrying an entire
            // billing command could issue the same external payment more than once.
            options.UseNpgsql(configuration.GetConnectionString("DefaultConnection"));
            options.AddInterceptors(serviceProvider.GetRequiredService<TenantSaveChangesInterceptor>());
        });
        services.AddScoped<IAppDbContext>(sp => sp.GetRequiredService<AppDbContext>());
        services.AddScoped<IOperationIdentityStore, OperationIdentityStore>();
        services.AddSingleton<IAfterSaleReviewTokenService, AfterSaleReviewTokenService>();
        services.AddScoped<IApprovalAuthenticator, ApprovalAuthenticator>();

        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.Configure<PaystackOptions>(configuration.GetSection(PaystackOptions.SectionName));
        services.Configure<BillingRolloutOptions>(configuration.GetSection("Billing"));
        services.AddSingleton<IBillingSecretProtector, BillingSecretProtector>();
        services.AddHttpClient<IPaymentGateway, PaystackGateway>((provider, client) =>
        {
            var settings = provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<PaystackOptions>>().Value;
            client.BaseAddress = new Uri(settings.BaseUrl);
        });
        services.AddScoped<PaystackWebhookProcessor>();
        services.AddScoped<IBillingSettlementService, BillingSettlementService>();
        services.AddScoped<IBillingInvoiceService, InvoicePdfService>();
        services.AddScoped<IPurchaseOrderPdfService, PurchaseOrderPdfService>();
        services.AddScoped<IReportExportService, ReportExportService>();
        services.AddScoped<ITenantExportService, TenantExportService>();
        services.AddHostedService<BillingWorker>();
        services.AddScoped<TenantPurgeProcessor>();
        services.AddHostedService<TenantPurgeWorker>();
        services.AddHostedService<PaystackInboxWorker>();
        services.AddScoped<EmailOutboxProcessor>();
        services.AddHostedService<EmailOutboxWorker>();
        services.AddHostedService<ReportScheduleWorker>();
        services.AddHostedService<AlertScanWorker>();
        services.AddScoped<DigestProcessor>();
        services.AddHostedService<DigestWorker>();
        services.AddScoped<RetentionProcessor>();
        services.AddHostedService<RetentionWorker>();

        services.AddScoped<INotificationService, NotificationService>();
        services.AddScoped<IAuditLogWriter, AuditLogWriter>();
        services.AddScoped<IPlanEnforcer, PlanEnforcer>();
        services.AddScoped<IStockLedger, StockLedger>();
        services.AddScoped<IReceiptBuilder, ReceiptBuilder>();
        services.AddScoped<IReceiptDeliveryService, ReceiptDeliveryService>();
        services.AddScoped<ISpreadsheetImportService, SpreadsheetImportService>();
        services.AddSingleton<ITokenService, JwtTokenService>();

        return services;
    }
}
