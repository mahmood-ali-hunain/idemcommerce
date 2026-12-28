using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace IdemCommerce.Api;

/// <summary>Used only by `dotnet ef`. Override the connection with IDEMCOMMERCE_POSTGRES.</summary>
internal sealed class DesignTimeDbContextFactory : IDesignTimeDbContextFactory<AppDbContext>
{
    private const string LocalDev = "Host=localhost;Port=5432;Database=idemcommerce;Username=idemcommerce;Password=idemcommerce";

    public AppDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(Environment.GetEnvironmentVariable("IDEMCOMMERCE_POSTGRES") ?? LocalDev).Options);
}
