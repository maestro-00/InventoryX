using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using InventoryX.Infrastructure.Data;
using InventoryX.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace InventoryX.Infrastructure.Tests.Data;

public sealed class AfterSaleReviewKeyRingTests
{
    [Fact]
    public async Task Separate_api_service_providers_can_unprotect_tokens_from_the_shared_key_ring()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"inventoryx-dp-{Guid.NewGuid():N}.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=InventoryX.DataProtection.Tests", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var previousCertificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        using var nextRsa = RSA.Create(2048);
        var nextRequest = new CertificateRequest("CN=InventoryX.DataProtection.Tests.Next", nextRsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var currentCertificate = nextRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(90));
        try
        {
            string protectedReview;
            await using (var firstApi = CreateApiProvider(connectionString, previousCertificate))
            {
                await using (var scope = firstApi.CreateAsyncScope())
                {
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await db.Database.EnsureCreatedAsync();
                    protectedReview = new AfterSaleReviewTokenService(scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>())
                        .Protect("review-payload");
                    var keyXml = await db.DataProtectionKeys.Select(key => key.Xml).ToListAsync();
                    keyXml.Should().ContainSingle(xml => xml!.Contains("encryptedSecret", StringComparison.Ordinal));
                }
            }

            await using (var secondApi = CreateApiProvider(connectionString, currentCertificate, previousCertificate))
            await using (var scope = secondApi.CreateAsyncScope())
            {
                var provider = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
                scope.ServiceProvider.GetRequiredService<IKeyManager>()
                    .CreateNewKey(DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(90));
                new AfterSaleReviewTokenService(provider).Unprotect(protectedReview)
                    .Should().Be("review-payload");
            }
        }
        finally
        {
            if (File.Exists(databasePath)) File.Delete(databasePath);
        }
    }

    [Fact]
    public void Production_registration_fails_when_key_encryption_certificate_is_missing()
    {
        var services = new ServiceCollection();
        var configuration = new ConfigurationBuilder().Build();
        var environment = new TestHostEnvironment { EnvironmentName = Environments.Production };
        var act = () => services.AddInfrastructure(configuration, environment);
        act.Should().Throw<InvalidOperationException>().WithMessage("*KeyEncryptionCertificatePfx*");
    }

    private static ServiceProvider CreateApiProvider(string connectionString, X509Certificate2 certificate, params X509Certificate2[] previousCertificates)
    {
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(options => options.UseSqlite(connectionString));
        services.AddDataProtection().SetApplicationName("InventoryX")
            .PersistKeysToDbContext<AppDbContext>()
            .ProtectKeysWithCertificate(certificate)
            .UnprotectKeysWithAnyCertificate([certificate, .. previousCertificates]);
        return services.BuildServiceProvider();
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "InventoryX.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
