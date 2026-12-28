using IdemCommerce.Api;
using IdemCommerce.Api.Notifications;
using IdemCommerce.Api.Orders;
using IdemCommerce.Api.Payments;
using IdemCommerce.Api.Refunds;
using IdemPipeline;
using IdemPipeline.Health;
using IdemPipeline.Idempotency;
using IdemPipeline.Inbox;
using IdemPipeline.Outbox;
using IdemPipeline.Pruning;
using IdemPipeline.Security;
using IdemPipeline.Telemetry;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Prometheus;

// Mirrors the key IdemPipeline counters into Prometheus counters for GET /metrics.
IdemPipelineMetrics.StartPrometheusBridge();

var builder = WebApplication.CreateBuilder(args);

// Fail fast on unsafe configuration (Production without API keys, header tenant fallback, dev password, fault injection ...).
builder.Services.AddOptions<SecurityOptions>().Bind(builder.Configuration.GetSection(SecurityOptions.SectionName));
var security = builder.Configuration.GetSection(SecurityOptions.SectionName).Get<SecurityOptions>() ?? new SecurityOptions();
StartupGuards.Validate(builder.Environment, builder.Configuration, security, [PaymentEndpoints.AllowSimulatedUncertaintySetting]);

// API-key authentication + Tenant/Admin policies from the package. In Development/Testing the X-Tenant-Id header
// fallback identifies the tenant; Production requires API keys (Security:ApiKeys).
builder.Services.AddIdemPipelineSecurity();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);

// No retrying execution strategy: it cannot wrap the user-initiated transactions the idempotency middleware relies on.
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var cs = sp.GetRequiredService<IConfiguration>().GetConnectionString(IdemPipelineDefaults.PostgresConnectionName)
        ?? throw new InvalidOperationException($"Connection string '{IdemPipelineDefaults.PostgresConnectionName}' is not configured.");
    options.UseNpgsql(cs);
});

builder.Services.AddIdemPipeline<AppDbContext>(o => builder.Configuration.GetSection(IdemPipelineOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelineOutbox(o => builder.Configuration.GetSection(OutboxDispatcherOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelineInbox();
builder.Services.AddIdemPipelineDlq();
builder.Services.AddIdemPipelineReconciliation(o => builder.Configuration.GetSection(OutboxReconciliationOptions.SectionName).Bind(o));
builder.Services.AddIdemPipelinePruning(o => builder.Configuration.GetSection(PruningOptions.SectionName).Bind(o));

// The inbox consumer, and our publisher. AddIdemPipelineInbox() made InboxAwareEventPublisher THE publisher;
// our publisher wraps it (see LoggingEventPublisher) so the inbox and consumers keep running.
builder.Services.AddScoped<IInboxConsumer, OrderNotificationConsumer>();
builder.Services.AddScoped<InboxAwareEventPublisher>();
builder.Services.AddScoped<IEventPublisher, IdemCommerce.Api.Publishers.LoggingEventPublisher>();

builder.Services.AddSingleton<IPaymentGateway, SimulatedPaymentGateway>();
builder.Services.AddIdemPipelineHealthChecks();

var app = builder.Build();

if (security.AllowHeaderTenantFallback)
{
    app.Logger.LogWarning("Security:AllowHeaderTenantFallback is ON: requests without X-Api-Key are trusted on X-Tenant-Id. Development/Testing only.");
}

if (app.Configuration.GetValue<bool>("Database:MigrateOnStartup"))
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
}

app.UseExceptionHandler();
app.UseRouting();
app.UseHttpMetrics();

// Order matters: authentication BEFORE the idempotency middleware, which reads the tenant from the principal.
app.UseAuthentication();
app.UseAuthorization();
app.UseIdempotency<AppDbContext>();

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = HealthResponseWriter.WriteLiveAsync,
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
    ResponseWriter = HealthResponseWriter.WriteReadyAsync,
});

app.MapOrderEndpoints();
app.MapPaymentEndpoints();
app.MapRefundEndpoints();

// DLQ list/replay, uncertain-key resolve, outbox stuck view, audit log. No rate limiter in this app.
app.MapIdemPipelineAdminEndpoints(o =>
{
    o.RequireAuthorizationPolicy = AuthPolicies.Admin;
    o.UseRateLimiting = false;
});

var metrics = app.MapMetrics();
if (security.RequireAuthForMetrics)
{
    metrics.RequireAuthorization(AuthPolicies.Admin);
}

await app.RunAsync();

// Exposes Program to WebApplicationFactory<Program> in the test project.
public partial class Program { }
