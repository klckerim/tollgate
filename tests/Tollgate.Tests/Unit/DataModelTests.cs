using Microsoft.EntityFrameworkCore;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Unit;

public sealed class DataModelTests
{
    [Fact]
    public void Migrations_are_up_to_date_with_the_model()
    {
        // Compares the model with the migrations snapshot; doesn't connect to the database.
        using var db = PostgresFixture.CreateDbContext("Host=localhost;Database=unused");

        Assert.False(
            db.Database.HasPendingModelChanges(),
            "The model has changes that no migration covers. Run `dotnet ef migrations add <Name> --project src/Tollgate.Gateway --output-dir Data/Migrations`.");
    }
}
