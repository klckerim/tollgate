using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Weir.Gateway.Admin;

/// <summary>
/// The Console's backend under <c>/admin</c> (SPEC §14, ADR-0006). Exists only when <c>Weir:Admin:ApiKey</c> is set.
/// Outside <c>/v1</c>, so no per-IP or per-tenant limit, budget, log row or <c>weir.requests</c> count applies.
/// </summary>
public static class AdminEndpoints
{
    public const string PolicyName = "Admin";

    private static readonly PathString Prefix = new("/admin");

    public static bool IsAdminPath(PathString path) => path.StartsWithSegments(Prefix);

    public static TBuilder AddAdmin<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<AdminOptions>()
            .Bind(builder.Configuration.GetSection(AdminOptions.SectionName))
            .ValidateOnStart();
        builder.Services.AddSingleton<IValidateOptions<AdminOptions>, AdminOptionsValidator>();

        // Unset → no scheme, no policy, no routes: nothing to probe.
        if (!AdminOptions.IsEnabledIn(builder.Configuration))
        {
            return builder;
        }

        builder.Services.AddSingleton<AdminKeyHash>();
        builder.Services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, AdminKeyAuthenticationHandler>(AdminKeyAuthenticationHandler.SchemeName, null);
        builder.Services.AddAuthorizationBuilder()
            .AddPolicy(PolicyName, policy => policy
                .AddAuthenticationSchemes(AdminKeyAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser());

        return builder;
    }

    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var options = app.ServiceProvider.GetRequiredService<IOptions<AdminOptions>>().Value;
        if (!options.IsEnabled)
        {
            // No scheme, no policy, no real route: /admin answers 404 (SPEC §14.3). Without this catch-all the fallback
            // policy would challenge with the tenant scheme and answer 401, as for any unknown path.
            app.Map($"{Prefix.Value}/{{**rest}}", () => Results.NotFound()).AllowAnonymous();
            app.Map(Prefix.Value!, () => Results.NotFound()).AllowAnonymous();
            return app;
        }

        var admin = app.MapGroup(Prefix.Value!).RequireAuthorization(PolicyName);
        // An unknown /admin path (or method) is a 404 behind the admin key, not the fallback policy's tenant 401: the
        // Console treats any 401 as "admin key rejected".
        admin.Map("/{**rest}", () => Results.NotFound());
        admin.Map("/", () => Results.NotFound());
        admin.MapGet("/info", (IOptions<AdminOptions> adminOptions) =>
        {
            var current = adminOptions.Value;
            return TypedResults.Ok(new AdminInfo(
                string.IsNullOrEmpty(current.DashboardUrl) ? null : current.DashboardUrl,
                current.MockControl.Targets.Values.Any(t => !string.IsNullOrEmpty(t.BaseUrl) && !string.IsNullOrEmpty(t.Token))));
        });
        admin.MapAdminRequests();
        admin.MapAdminTenants();

        return app;
    }
}

public sealed record AdminInfo(string? DashboardUrl, bool ChaosEnabled);
