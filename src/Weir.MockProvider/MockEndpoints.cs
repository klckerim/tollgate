using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Weir.ServiceDefaults;

namespace Weir.MockProvider;

public static partial class MockEndpoints
{
    private const string AssistantContent = "This is a mock completion.";

    /// <summary>A chat completion request body larger than this is refused (413). Plenty for k6 and demos.</summary>
    public const int MaxCompletionBodyBytes = 64 * 1024;

    /// <summary>A control request body larger than this is refused (413); it only carries a mode name.</summary>
    public const int MaxControlBodyBytes = 1024;

    public const int MaxModelLength = 256;

    public const int MinControlTokenLength = 16;

    private static readonly MockUsage Usage = new(PromptTokens: 10, CompletionTokens: 20, TotalTokens: 30);

    public static TBuilder AddMockProvider<TBuilder>(this TBuilder builder)
        where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddOptions<MockProviderOptions>()
            .Bind(builder.Configuration.GetSection(MockProviderOptions.SectionName))
            .Validate(options => options.SlowSeconds is > 0 and <= 3600, "MockProvider:SlowSeconds must be in (0, 3600].")
            .Validate(
                options => string.IsNullOrEmpty(options.ControlToken)
                    || (options.ControlToken.Length >= MinControlTokenLength && options.ControlToken.Trim() == options.ControlToken),
                $"MockProvider:ControlToken must be empty (control endpoint off) or at least {MinControlTokenLength} characters without surrounding whitespace.")
            .ValidateOnStart();
        builder.Services.AddSingleton<MockState>();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        return builder;
    }

    public static IEndpointRouteBuilder MapMockProvider(this IEndpointRouteBuilder app)
    {
        app.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains(HealthCheckTags.Live),
        });

        app.MapPost("/v1/chat/completions", ChatCompletionAsync);

        var control = app.MapGroup("/_control").AddEndpointFilter(RequireControlTokenAsync);
        control.MapGet("/mode", (MockState state) => Results.Ok(new ModeBody(MockModes.Name(state.Mode))));
        control.MapPost("/mode", SetModeAsync);

        return app;
    }

    private static async Task<IResult> ChatCompletionAsync(
        HttpContext context, MockState state, TimeProvider clock, IOptions<MockProviderOptions> options)
    {
        // Only `model` is read. Nothing from the request is logged (CLAUDE.md: never log prompt content).
        var body = await ReadCappedAsync(context, MaxCompletionBodyBytes);
        if (body is null)
        {
            return TooLarge(MaxCompletionBodyBytes);
        }

        var model = ReadStringProperty(body, "model");
        if (string.IsNullOrEmpty(model) || model.Length > MaxModelLength)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request_error", "invalid_request",
                $"The body must be a JSON object with a string 'model' of at most {MaxModelLength} characters.");
        }

        // One snapshot per request: a mode switch mid-request doesn't change this answer.
        switch (state.Mode)
        {
            case MockMode.RateLimited:
                context.Response.Headers.RetryAfter = "1";
                return Error(StatusCodes.Status429TooManyRequests, "rate_limit_error", "rate_limit_exceeded",
                    "Mock provider is in rate_limited mode.");
            case MockMode.ServerError:
                return Error(StatusCodes.Status500InternalServerError, "api_error", "server_error",
                    "Mock provider is in server_error mode.");
            case MockMode.Slow:
                await Task.Delay(TimeSpan.FromSeconds(options.Value.SlowSeconds), clock, context.RequestAborted);
                break;
            case MockMode.Hang:
                // Never answers; ends when the caller gives up (the request is aborted).
                await Task.Delay(Timeout.InfiniteTimeSpan, clock, context.RequestAborted);
                break;
        }

        return Results.Ok(new MockCompletion(
            Id: "chatcmpl-mock",
            Object: "chat.completion",
            Created: clock.GetUtcNow().ToUnixTimeSeconds(),
            Model: model,
            Choices: [new MockChoice(0, new MockMessage("assistant", AssistantContent), "stop")],
            Usage: Usage));
    }

    /// <summary>
    /// Takes the raw request, not a bound body: minimal APIs bind parameters before endpoint filters run, so a bound
    /// body would be parsed (and could answer 400/415) before the token check.
    /// </summary>
    private static async Task<IResult> SetModeAsync(HttpContext context, MockState state, ILoggerFactory loggers)
    {
        var body = await ReadCappedAsync(context, MaxControlBodyBytes);
        if (body is null)
        {
            return TooLarge(MaxControlBodyBytes);
        }

        if (!MockModes.TryParse(ReadStringProperty(body, "mode"), out var mode))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_request_error", "invalid_mode",
                $"'mode' must be one of: {string.Join(", ", MockModes.Names)}.");
        }

        state.Mode = mode.Value;
        LogModeChanged(loggers.CreateLogger(typeof(MockEndpoints)), MockModes.Name(mode.Value));
        return Results.NoContent();
    }

    private static async ValueTask<object?> RequireControlTokenAsync(
        EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var expected = context.RequestServices.GetRequiredService<IOptions<MockProviderOptions>>().Value.ControlToken;
        if (string.IsNullOrEmpty(expected))
        {
            // Fail closed: without a configured token the endpoint doesn't exist.
            return Results.NotFound();
        }

        var header = context.Request.Headers.Authorization.ToString();
        const string scheme = "Bearer ";
        var presented = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        if (!TokensMatch(presented, expected))
        {
            return Error(StatusCodes.Status401Unauthorized, "invalid_request_error", "invalid_control_token",
                "Missing or wrong control token.");
        }

        return await next(invocation);
    }

    /// <summary>Constant-time comparison; hashing first hides the expected token's length too.</summary>
    private static bool TokensMatch(string presented, string expected) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(presented)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));

    /// <summary>Reads the body up to <paramref name="limit"/> bytes; null when it is larger.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpContext context, int limit)
    {
        if (context.Request.ContentLength > limit)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await context.Request.Body.ReadAsync(chunk, context.RequestAborted)) > 0)
        {
            if (buffer.Length + read > limit)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>The string value of a top-level property; null when the body isn't a JSON object or has none.</summary>
    private static string? ReadStringProperty(byte[] body, string name)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult TooLarge(int limit) =>
        Error(StatusCodes.Status413PayloadTooLarge, "invalid_request_error", "request_too_large",
            $"The request body must be at most {limit} bytes.");

    private static IResult Error(int statusCode, string type, string code, string message) =>
        Results.Json(new MockErrorResponse(new MockError(message, type, code)), statusCode: statusCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mock provider mode set to {Mode}")]
    private static partial void LogModeChanged(ILogger logger, string mode);
}

public sealed record ModeBody(string? Mode);

public sealed record MockCompletion(
    string Id, string Object, long Created, string Model, IReadOnlyList<MockChoice> Choices, MockUsage Usage);

public sealed record MockChoice(int Index, MockMessage Message, string FinishReason);

public sealed record MockMessage(string Role, string Content);

public sealed record MockUsage(int PromptTokens, int CompletionTokens, int TotalTokens);

public sealed record MockErrorResponse(MockError Error);

public sealed record MockError(string Message, string Type, string Code);
