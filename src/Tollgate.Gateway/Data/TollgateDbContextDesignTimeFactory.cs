using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Tollgate.Gateway.Data;

/// <summary>
/// Lets <c>dotnet ef migrations add</c> build the model without starting the app or needing its configuration.
/// The connection string is a placeholder: adding a migration never connects to a database.
/// </summary>
internal sealed class TollgateDbContextDesignTimeFactory : IDesignTimeDbContextFactory<TollgateDbContext>
{
    public TollgateDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<TollgateDbContext>()
            .UseNpgsql("Host=localhost;Database=tollgate_design_time")
            .Options);
}
