using System.Diagnostics.CodeAnalysis;

namespace Weir.Gateway.Endpoints;

/// <summary>
/// Every error code Weir answers with or writes to <c>request_log.error_code</c>: SPEC §5.1's codes, plus the log-only
/// <see cref="UpstreamClientError"/> and <see cref="ClientDisconnected"/> (§5.6). The only source of these strings:
/// <see cref="ApiError"/>, <see cref="OpenAiErrors"/> and the usage log take an <see cref="ErrorCode"/>, not a string,
/// so a code that is not defined here doesn't compile, and <c>GET /admin/requests</c> accepts exactly <see cref="All"/>.
/// </summary>
public sealed class ErrorCode
{
    // Declared before the codes: static initializers run in textual order, and Define adds to it.
    private static readonly List<ErrorCode> Defined = [];

    public static readonly ErrorCode InvalidRequest = Define("invalid_request");
    public static readonly ErrorCode StreamNotSupported = Define("stream_not_supported");
    public static readonly ErrorCode InvalidApiKey = Define("invalid_api_key");
    public static readonly ErrorCode ModelNotAllowed = Define("model_not_allowed");
    public static readonly ErrorCode ModelNotFound = Define("model_not_found");
    public static readonly ErrorCode RequestTimeout = Define("request_timeout");
    public static readonly ErrorCode PayloadTooLarge = Define("payload_too_large");
    public static readonly ErrorCode RateLimited = Define("rate_limited");
    public static readonly ErrorCode BudgetExceeded = Define("budget_exceeded");
    public static readonly ErrorCode InternalError = Define("internal_error");
    public static readonly ErrorCode UpstreamUnavailable = Define("upstream_unavailable");
    public static readonly ErrorCode UpstreamInvalidResponse = Define("upstream_invalid_response");
    public static readonly ErrorCode UpstreamCircuitOpen = Define("upstream_circuit_open");
    public static readonly ErrorCode ServerOverloaded = Define("server_overloaded");
    public static readonly ErrorCode ServiceUnavailable = Define("service_unavailable");

    /// <summary>
    /// The log's code for a provider 4xx passed through to the client. Weir's constant, never the provider's code
    /// (SPEC §5.6).
    /// </summary>
    public static readonly ErrorCode UpstreamClientError = Define("upstream_client_error");

    /// <summary>The log's code when the client left before Weir answered (status 499). Only ever logged (SPEC §5.6).</summary>
    public static readonly ErrorCode ClientDisconnected = Define("client_disconnected");

    private ErrorCode(string value) => Value = value;

    /// <summary>The code as the client and the log see it.</summary>
    public string Value { get; }

    public static IReadOnlyList<ErrorCode> All => Defined;

    public static bool TryParse(string? value, [NotNullWhen(true)] out ErrorCode? code)
    {
        code = Defined.Find(c => string.Equals(c.Value, value, StringComparison.Ordinal));
        return code is not null;
    }

    public override string ToString() => Value;

    private static ErrorCode Define(string value)
    {
        var code = new ErrorCode(value);
        Defined.Add(code);
        return code;
    }
}
