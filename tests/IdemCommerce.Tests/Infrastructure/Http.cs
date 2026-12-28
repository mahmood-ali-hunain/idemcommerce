using System.Net.Http.Json;
using System.Text.Json;
using IdemPipeline.Idempotency;

namespace IdemCommerce.Tests.Infrastructure;

public static class Http
{
    public static string NewTenant() => $"tenant-{Guid.NewGuid():N}";

    public static string NewKey() => $"key-{Guid.NewGuid():N}";

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? tenant, string? key, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (tenant is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenant);
        }

        if (key is not null)
        {
            request.Headers.Add(IdempotencyHeaders.IdempotencyKey, key);
        }

        return await client.SendAsync(request);
    }

    public static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? tenant)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (tenant is not null)
        {
            request.Headers.Add(IdempotencyHeaders.TenantId, tenant);
        }

        return await client.SendAsync(request);
    }

    public static Task<HttpResponseMessage> CreateOrderAsync(HttpClient c, string tenant, string key, decimal amount = 50m, string currency = "USD", string customer = "cust-1") =>
        PostAsync(c, "/api/orders", tenant, key, new { customerId = customer, amount, currency });

    public static async Task<Guid> NewOrderAsync(HttpClient c, string tenant, decimal amount = 50m, string currency = "USD")
    {
        using var r = await CreateOrderAsync(c, tenant, NewKey(), amount, currency);
        r.EnsureSuccessStatusCode();
        return await IdAsync(r, "orderId");
    }

    public static Task<HttpResponseMessage> PayAsync(HttpClient c, string tenant, string key, Guid orderId, bool uncertain = false) =>
        PostAsync(c, "/api/payments" + (uncertain ? "?simulate-uncertain=true" : ""), tenant, key, new { orderId });

    public static async Task<Guid> PaidOrderAsync(HttpClient c, string tenant, decimal amount = 50m, string currency = "USD")
    {
        var orderId = await NewOrderAsync(c, tenant, amount, currency);
        using var r = await PayAsync(c, tenant, NewKey(), orderId);
        r.EnsureSuccessStatusCode();
        return orderId;
    }

    public static Task<HttpResponseMessage> RefundAsync(HttpClient c, string tenant, string key, Guid orderId, decimal amount, string currency = "USD") =>
        PostAsync(c, "/api/refunds", tenant, key, new { orderId, amount, currency });

    public static async Task<Guid> IdAsync(HttpResponseMessage response, string property)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty(property).GetGuid();
    }

    public static async Task<JsonElement> JsonAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }
}
