using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Weir.Gateway.Endpoints;

namespace Weir.Gateway.Admin;

/// <summary>
/// <c>GET</c> / <c>POST /admin/chaos/mode</c> (SPEC §14.4, §14.5): reads and switches the mode of the configured
/// MockProvider instances, so the Console never holds a control token. The token goes only from here to MockProvider:
/// never into a response, a log line or a trace attribute (the request URI is the only thing the client's telemetry
/// records, and it carries no credential). Without a configured target these routes don't exist (404).
/// </summary>
public static partial class AdminChaos
{
    public const string ClientName = "admin-mock-control";

    /// <summary>A body larger than this is refused (413): it only carries a mode and a target.</summary>
    public const int MaxBodyBytes = 1024;

    /// <summary>A MockProvider answer larger than this counts as a failure: it only carries a mode name.</summary>
    public const int MaxResponseBytes = 4096;

    /// <summary>MockProvider's modes (SPEC §5.8).</summary>
    public static readonly IReadOnlyList<string> Modes = ["ok", "rate_limited", "server_error", "slow", "hang"];

    private static readonly Uri ControlPath = new("_control/mode", UriKind.Relative);

    public static void AddAdminChaos(this IServiceCollection services)
    {
        services.AddHttpClient(ClientName, client =>
            {
                // The timeout runs on the app's TimeProvider (SendAsync), not on HttpClient's own clock.
                client.Timeout = Timeout.InfiniteTimeSpan;
                client.MaxResponseContentBufferSize = MaxResponseBytes;
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                // Straight to MockProvider: an environment proxy must not see the control token.
                UseProxy = false,
            })
            // The control call is the operator's, rare and already in the trace; no request/response log lines.
            .RemoveAllLoggers();
    }

    public static RouteGroupBuilder MapAdminChaos(this RouteGroupBuilder admin, AdminOptions options)
    {
        // Unconfigured (production): no route, so the group's catch-all answers 404.
        if (!options.MockControl.IsEnabled)
        {
            return admin;
        }

        admin.MapGet("/chaos/mode", GetModesAsync);
        admin.MapPost("/chaos/mode", SetModeAsync);
        return admin;
    }

    /// <summary>Every configured target with its current mode; one that doesn't answer properly has mode null.</summary>
    private static async Task<IResult> GetModesAsync(
        IOptions<AdminOptions> options, IHttpClientFactory clients, TimeProvider clock, ILoggerFactory loggers,
        CancellationToken cancellationToken)
    {
        var mockControl = options.Value.MockControl;
        var logger = loggers.CreateLogger(typeof(AdminChaos));
        var modes = await Task.WhenAll(mockControl.Configured.Select(async configured =>
        {
            var (response, failure) = await SendAsync(
                clients, clock, mockControl, configured.Target, HttpMethod.Get, content: null, cancellationToken);
            using (response)
            {
                string? mode = null;
                if (response is { IsSuccessStatusCode: true })
                {
                    mode = ReadMode(await response.Content.ReadAsByteArrayAsync(cancellationToken));
                    failure = mode is null ? "an unreadable mode" : null;
                }

                if (failure is not null)
                {
                    LogReadFailed(logger, configured.Name, failure);
                }

                return new ChaosTargetMode(configured.Name, mode);
            }
        }));

        return TypedResults.Ok(new ChaosModes(modes));
    }

    private static async Task<IResult> SetModeAsync(
        HttpContext context, IOptions<AdminOptions> options, IHttpClientFactory clients, TimeProvider clock,
        ILoggerFactory loggers)
    {
        var body = await ReadCappedAsync(context.Request, context.RequestAborted);
        if (body is null)
        {
            return OpenAiErrors.Result(StatusCodes.Status413PayloadTooLarge, "invalid_request_error", ErrorCode.PayloadTooLarge,
                $"The request body must be at most {MaxBodyBytes} bytes.");
        }

        var mockControl = options.Value.MockControl;
        if (!TryParseSetMode(body, out var mode, out var targetName, out var error))
        {
            return InvalidRequest(error);
        }

        var target = mockControl.Configured.FirstOrDefault(t => t.Name == targetName).Target;
        if (target is null)
        {
            return InvalidRequest($"Chaos target '{targetName}' is not configured.");
        }

        // Built here, never copied from the client's body.
        using var content = new StringContent(
            JsonSerializer.Serialize(new { mode }), Encoding.UTF8, "application/json");
        var (response, failure) = await SendAsync(
            clients, clock, mockControl, target, HttpMethod.Post, content, context.RequestAborted);
        using (response)
        {
            var logger = loggers.CreateLogger(typeof(AdminChaos));
            if (failure is not null)
            {
                LogSetFailed(logger, targetName, failure);
                return OpenAiErrors.Result(StatusCodes.Status502BadGateway, "api_error", ErrorCode.UpstreamUnavailable,
                    $"MockProvider target '{targetName}' could not be switched: {failure}.");
            }

            LogModeSet(logger, targetName, mode);
            return TypedResults.NoContent();
        }
    }

    /// <summary>
    /// One control call, bounded by <c>TimeoutSeconds</c> on the app's clock. Returns the response when it is 2xx;
    /// otherwise a short reason (no response body, no exception text) and no response. A cancelled client request
    /// is not a MockProvider failure and propagates.
    /// </summary>
    private static async Task<(HttpResponseMessage? Response, string? Failure)> SendAsync(
        IHttpClientFactory clients, TimeProvider clock, MockControlOptions mockControl, MockControlTarget target,
        HttpMethod method, HttpContent? content, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(mockControl.TimeoutSeconds), clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress(target.BaseUrl!), ControlPath)) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", target.Token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        HttpResponseMessage response;
        try
        {
            // Buffers the (capped) body too, so the timeout covers reading it.
            response = await clients.CreateClient(ClientName).SendAsync(request, linked.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return (null, $"no answer within {mockControl.TimeoutSeconds} s");
        }
        catch (HttpRequestException)
        {
            return (null, "unreachable or an oversized answer");
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            return (null, $"it answered {status}");
        }

        return (response, null);
    }

    private static Uri BaseAddress(string baseUrl) =>
        new(baseUrl.EndsWith('/') ? baseUrl : baseUrl + "/", UriKind.Absolute);

    /// <summary>
    /// <c>{"mode": "...", "target": "a" | "b"}</c>, <c>target</c> optional (null or absent → <c>a</c>). Read with a
    /// reader, compared against the known names only: no other property, no duplicate, nothing echoed back.
    /// </summary>
    internal static bool TryParseSetMode(ReadOnlySpan<byte> body, out string mode, out string target, out string error)
    {
        mode = "";
        target = MockControlOptions.TargetNames[0];
        error = "";
        string? foundMode = null;
        var seenTarget = false;
        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 2 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "The request body must be a JSON object.";
                return false;
            }

            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                if (reader.ValueTextEquals("mode"u8))
                {
                    if (foundMode is not null)
                    {
                        error = "'mode' appears more than once.";
                        return false;
                    }

                    reader.Read();
                    foundMode = reader.TokenType == JsonTokenType.String ? Match(ref reader, Modes) : null;
                    if (foundMode is null)
                    {
                        error = $"'mode' must be one of: {string.Join(", ", Modes)}.";
                        return false;
                    }
                }
                else if (reader.ValueTextEquals("target"u8))
                {
                    if (seenTarget)
                    {
                        error = "'target' appears more than once.";
                        return false;
                    }

                    seenTarget = true;
                    reader.Read();
                    var found = reader.TokenType switch
                    {
                        JsonTokenType.Null => MockControlOptions.TargetNames[0],
                        JsonTokenType.String => Match(ref reader, MockControlOptions.TargetNames),
                        _ => null,
                    };
                    if (found is null)
                    {
                        error = $"'target' must be one of: {string.Join(", ", MockControlOptions.TargetNames)}.";
                        return false;
                    }

                    target = found;
                }
                else
                {
                    error = "Only 'mode' and 'target' are allowed.";
                    return false;
                }
            }

            // Ends the object; trailing content makes the reader throw.
            while (reader.Read())
            {
            }
        }
        catch (JsonException)
        {
            error = "The request body is not valid JSON.";
            return false;
        }
        catch (InvalidOperationException)
        {
            // Comparing a string with an unpaired surrogate escape (`"\ud800"`) throws instead of answering false.
            error = "The request body contains a string that is not valid UTF-16.";
            return false;
        }

        if (foundMode is null)
        {
            error = $"'mode' is required: one of {string.Join(", ", Modes)}.";
            return false;
        }

        mode = foundMode;
        return true;
    }

    /// <summary>The canonical name the current string token equals, or null; never allocates the client's text.</summary>
    private static string? Match(ref Utf8JsonReader reader, IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (reader.ValueTextEquals(name))
            {
                return name;
            }
        }

        return null;
    }

    /// <summary>MockProvider's <c>{"mode": "..."}</c>; null unless it is one of the known modes.</summary>
    internal static string? ReadMode(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object
                || !json.RootElement.TryGetProperty("mode", out var value)
                || value.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return Modes.FirstOrDefault(m => value.ValueEquals(m));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The body up to <see cref="MaxBodyBytes"/>; null when it is larger.</summary>
    private static async Task<byte[]?> ReadCappedAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[MaxBodyBytes + 1];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static IResult InvalidRequest(string message) =>
        OpenAiErrors.Result(StatusCodes.Status400BadRequest, "invalid_request_error", ErrorCode.InvalidRequest, message);

    [LoggerMessage(Level = LogLevel.Information, Message = "Chaos: MockProvider target {Target} set to {Mode}")]
    private static partial void LogModeSet(ILogger logger, string target, string mode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chaos: MockProvider target {Target} could not be switched: {Reason}")]
    private static partial void LogSetFailed(ILogger logger, string target, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Chaos: mode of MockProvider target {Target} unknown: {Reason}")]
    private static partial void LogReadFailed(ILogger logger, string target, string reason);
}

public sealed record ChaosModes(IReadOnlyList<ChaosTargetMode> Targets);

public sealed record ChaosTargetMode(string Target, string? Mode);
