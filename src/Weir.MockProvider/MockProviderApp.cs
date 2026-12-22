using Weir.ServiceDefaults;

namespace Weir.MockProvider;

/// <summary>
/// An OpenAI-compatible stand-in provider for local runs, demos and k6 (SPEC §5.8). Integration tests don't use it:
/// they use in-process fakes.
/// </summary>
/// <remarks>
/// An explicit entry point rather than top-level statements: the test project references both this app and the
/// gateway, and two generated global <c>Program</c> classes would make the gateway's <c>Program</c> ambiguous there.
/// </remarks>
public static class MockProviderApp
{
    public static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        builder.AddServiceDefaults();
        builder.AddMockProvider();

        var app = builder.Build();

        app.MapMockProvider();

        await app.RunAsync();
    }
}
