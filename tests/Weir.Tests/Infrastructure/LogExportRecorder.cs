using System.Text;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace Weir.Tests.Infrastructure;

/// <summary>
/// An OpenTelemetry log exporter that renders each record as the OTLP exporter would see it: category, level,
/// template, formatted message, every attribute, every scope value, and the exception's type, message and stack
/// (OTLP sends <c>exception.stacktrace</c> as <see cref="Exception.ToString"/>). Records are pooled and reused by the
/// SDK, so they are turned into text at export time. Logging is per host, so a recorder sees only its own app.
/// </summary>
public sealed class LogExportRecorder : BaseExporter<LogRecord>
{
    private readonly LockedCollection<ExportedLog> _records = new();

    public IReadOnlyList<ExportedLog> Records => _records.Snapshot();

    public void AddTo(IServiceCollection services) =>
        services.ConfigureOpenTelemetryLoggerProvider(provider =>
            provider.AddProcessor(new SimpleLogRecordExportProcessor(this)));

    public override ExportResult Export(in Batch<LogRecord> batch)
    {
        foreach (var record in batch)
        {
            var text = new StringBuilder();
            text.Append(record.Body).Append('\n').Append(record.FormattedMessage).Append('\n');
            foreach (var attribute in record.Attributes ?? [])
            {
                text.Append(attribute.Key).Append('=').Append(attribute.Value).Append('\n');
            }

            record.ForEachScope(
                (scope, builder) =>
                {
                    foreach (var item in scope)
                    {
                        builder.Append("scope:").Append(item.Key).Append('=').Append(item.Value).Append('\n');
                    }

                    builder.Append("scope:").Append(scope.Scope).Append('\n');
                },
                text);
            if (record.Exception is { } exception)
            {
                text.Append(exception.GetType().FullName).Append('\n').Append(exception).Append('\n');
            }

            _records.Add(new ExportedLog(record.CategoryName ?? string.Empty, record.LogLevel, text.ToString()));
        }

        return ExportResult.Success;
    }
}

public sealed record ExportedLog(string Category, Microsoft.Extensions.Logging.LogLevel Level, string Text);
