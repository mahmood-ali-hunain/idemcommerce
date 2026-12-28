using System.Net;
using Microsoft.AspNetCore.Hosting;
using IdemCommerce.Tests.Infrastructure;

namespace IdemCommerce.Tests;

[Collection(ApiCollection.Name)]
public sealed class HealthTests(ApiFixture fx)
{
    [Fact]
    public async Task HealthLive_Returns200()
    {
        using var client = fx.CreateClient();
        using var response = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task HealthReady_Returns200_WhenPostgresIsReachable()
    {
        using var client = fx.CreateClient();
        using var response = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Healthy", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Metrics_ExposesPrometheusText()
    {
        using var client = fx.CreateClient();
        using var response = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("# TYPE", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task WithoutHeaderFallback_UnauthenticatedCallsAreRejected_With401()
    {
        // A second host on the same database with the dev tenant-header fallback OFF (the Production posture).
        await using var strict = fx.Factory.WithWebHostBuilder(b => b.UseSetting("Security:AllowHeaderTenantFallback", "false"));
        using var client = strict.CreateClient();

        using var admin = await Http.GetAsync(client, "/api/dlq", Http.NewTenant());
        using var orders = await Http.PostAsync(client, "/api/orders", Http.NewTenant(), Http.NewKey(), new { customerId = "c", amount = 5m, currency = "USD" });
        using var health = await client.GetAsync("/health/live");

        Assert.Equal(HttpStatusCode.Unauthorized, admin.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, orders.StatusCode);
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Fact]
    public async Task AdminEndpoint_WithoutTenantHeader_Returns400()
    {
        using var client = fx.CreateClient();
        using var response = await client.GetAsync("/api/dlq");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
