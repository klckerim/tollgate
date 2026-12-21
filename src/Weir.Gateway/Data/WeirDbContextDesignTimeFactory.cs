using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Weir.Gateway.Data;

/// <summary>
/// Lets <c>dotnet ef migrations add</c> build the model without starting the app or needing its configuration.
/// The connection string is a placeholder: adding a migration never connects to a database.
/// </summary>
internal sealed class WeirDbContextDesignTimeFactory : IDesignTimeDbContextFactory<WeirDbContext>
{
    public WeirDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<WeirDbContext>()
            .UseNpgsql("Host=localhost;Database=weir_design_time")
            .Options);
}
