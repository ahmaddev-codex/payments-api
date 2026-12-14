using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Payments.Api.Providers;

namespace Payments.Tests;

/// <summary>Real HTTP pipeline + real SQLite file per test class. Only the payment provider is faked.</summary>
public sealed class PaymentsApiFactory : WebApplicationFactory<Program>
{
    public const string WebhookSecret = "whsec_local_dev_only";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"payments-tests-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Payments", $"Data Source={_dbPath}");
        builder.UseSetting("Reconciliation:Enabled", "false");

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IPaymentProvider>();
            services.AddSingleton<IPaymentProvider, FakePaymentProvider>();
        });
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { }
    }
}
