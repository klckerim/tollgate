namespace Weir.Gateway.Endpoints;

/// <summary>
/// An error Weir answers with (SPEC §5.1). <see cref="Code"/> is one of Weir's own constants, so it is also what the
/// usage log records; a client's or provider's text never goes there.
/// </summary>
public sealed record ApiError(int StatusCode, string Type, ErrorCode Code, string Message)
{
    public IResult ToResult() => OpenAiErrors.Result(StatusCode, Type, Code, Message);

    public static ApiError InvalidRequest(string message) =>
        new(StatusCodes.Status400BadRequest, "invalid_request_error", ErrorCode.InvalidRequest, message);
}
