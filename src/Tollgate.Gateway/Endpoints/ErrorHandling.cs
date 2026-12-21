using Microsoft.AspNetCore.Diagnostics;

namespace Tollgate.Gateway.Endpoints;

public static partial class ErrorHandling
{
    /// <summary>
    /// Unhandled exceptions become a 500 <c>internal_error</c> in the OpenAI shape (SPEC §5.1), never a stack trace.
    /// Must come first in the pipeline so it also covers authentication.
    /// </summary>
    public static IApplicationBuilder UseOpenAiErrorHandler(this IApplicationBuilder app) =>
        app.UseExceptionHandler(errorApp => errorApp.Run(context =>
        {
            var exception = context.Features.Get<IExceptionHandlerFeature>()?.Error;
            var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Tollgate.Errors");
            LogUnhandled(logger, exception, context.Request.Path);
            return OpenAiErrors.WriteAsync(
                context, StatusCodes.Status500InternalServerError, "api_error", "internal_error",
                "An internal error occurred.");
        }));

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception on {Path}")]
    private static partial void LogUnhandled(ILogger logger, Exception? exception, string path);
}
