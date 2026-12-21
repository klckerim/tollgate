using System.Net;
using Tollgate.Gateway.Auth;
using Tollgate.Tests.Infrastructure;

namespace Tollgate.Tests.Integration;

public sealed class ErrorHandlingTests
{
    [Fact]
    public async Task Unhandled_error_returns_500_internal_error_in_the_openai_shape()
    {
        // The tenant cache reads the clock on every lookup, so a broken clock fails inside authentication.
        await using var app = new TollgateAppFactory(
            TollgateAppFactory.UnreachableDatabase, timeProvider: new BrokenTimeProvider());
        using var client = AuthenticationTests.ClientWithKey(app, ApiKeys.Generate().Key);

        using var response = await client.GetAsync("/v1/models", TestContext.Current.CancellationToken);

        await OpenAiErrorAssert.HasErrorAsync(response, HttpStatusCode.InternalServerError, "api_error", "internal_error");
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.DoesNotContain("BrokenTimeProvider", body, StringComparison.Ordinal);
    }

    private sealed class BrokenTimeProvider : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("Broken clock.");
    }
}
