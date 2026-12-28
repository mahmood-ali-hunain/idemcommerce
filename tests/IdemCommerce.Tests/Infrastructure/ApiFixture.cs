using System.Collections.Concurrent;
using IdemCommerce.Api;
using IdemPipeline;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;

namespace IdemCommerce.Tests.Infrastructure;

/// <summary>
/// One real PostgreSQL 16 container + one in-memory API host, shared by every test class (see <see cref="ApiCollection"/>).
/// Tests isolate themselves with a unique tenant id, so no database reset is needed between them.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private WebApplicationFactory<Program>? _factory;

    public const int LockTimeoutSeconds = 2;

    /// <summary>Test-only consumer that fails for chosen tenants, to push messages into the DLQ.</summary>
    public FlakyConsumer Flaky { get; } = new();

    public string ConnectionString => _postgres.GetConnectionString();

    public WebApplicationFactory<Program> Factory => _factory ?? throw new InvalidOperationException("Fixture is not initialized.");

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();

        // Migrate before the host starts, so the dispatcher's first poll finds the tables.
        await using (var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(ConnectionString).Options))
        {
            await db.Database.MigrateAsync();
        }

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting($"ConnectionStrings:{IdemPipelineDefaults.PostgresConnectionName}", ConnectionString);
            builder.UseSetting("Security:AllowHeaderTenantFallback", "true");
            builder.UseSetting("FaultInjection:AllowSimulatedUncertainty", "true");
            builder.UseSetting("Idempotency:LockTimeoutSeconds", LockTimeoutSeconds.ToString());
            builder.UseSetting("OutboxDispatcher:PollIntervalSeconds", "1");
            // One failed delivery dead-letters the message, so the DLQ test doesn't wait for backoff.
            builder.UseSetting("OutboxDispatcher:MaxAttempts", "1");
            builder.ConfigureTestServices(services => services.AddSingleton<IInboxConsumer>(Flaky));
        });

        _ = _factory.Services; // start the host (and its dispatcher) now
    }

    public async Task DisposeAsync()
    {
        if (_factory is not null)
        {
            await _factory.DisposeAsync();
        }

        await _postgres.DisposeAsync();
    }

    public HttpClient CreateClient() => Factory.CreateClient();

    public async Task<T> QueryAsync<T>(Func<AppDbContext, Task<T>> query)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    /// <summary>Polls until <paramref name="condition"/> holds or the timeout passes; returns the last value either way.</summary>
    public async Task<T> WaitForAsync<T>(Func<AppDbContext, Task<T>> query, Func<T, bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            var value = await QueryAsync(query);
            if (condition(value) || DateTime.UtcNow >= deadline)
            {
                return value;
            }

            await Task.Delay(200);
        }
    }
}

[CollectionDefinition(Name)]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
    public const string Name = "api";
}

/// <summary>Runs after OrderNotificationConsumer. Throws for tenants in <see cref="FailFor"/>; counts successes per message.</summary>
public sealed class FlakyConsumer : IInboxConsumer
{
    private readonly ConcurrentDictionary<Guid, int> _handled = new();

    public ConcurrentDictionary<string, bool> FailFor { get; } = new();

    public string ConsumerName => "flaky";

    public int HandledCount(Guid messageId) => _handled.GetValueOrDefault(messageId);

    public Task HandleAsync(OutboxMessage message, CancellationToken ct)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(message.Payload);
        var tenant = doc.RootElement.GetProperty("tenantId").GetString()!;
        if (FailFor.ContainsKey(tenant))
        {
            throw new InvalidOperationException("Simulated consumer failure.");
        }

        _handled.AddOrUpdate(message.Id, 1, (_, n) => n + 1);
        return Task.CompletedTask;
    }
}
