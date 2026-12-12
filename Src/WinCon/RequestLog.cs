using System.Text.Json;
using Serilog;
using Serilog.Events;
using Serilog.Formatting;
using Serilog.Parsing;

namespace WinCon;

internal static class RequestLog
{
    private static readonly MessageTemplate Metadata = new MessageTemplateParser().Parse("WinCon");

    public static Serilog.Core.Logger Open(string directory) => new LoggerConfiguration()
        .WriteTo.File(new JsonLinesFormatter(), Path.Combine(directory, "wincon-.jsonl"),
            rollingInterval: RollingInterval.Day, rollOnFileSizeLimit: true,
            fileSizeLimitBytes: 10 * 1024 * 1024, retainedFileCountLimit: 30,
            retainedFileTimeLimit: TimeSpan.FromDays(14))
        .CreateLogger();

    public static void Write(Serilog.ILogger logger, string endpoint, bool ok,
        double elapsedMilliseconds, string? errorCode = null, string? reason = null)
    {
        var properties = new List<LogEventProperty>
        {
            new("endpoint", new ScalarValue(endpoint)),
            new("ok", new ScalarValue(ok)),
            new("duration_ms", new ScalarValue(Math.Round(elapsedMilliseconds, 3))),
            new("error_code", new ScalarValue(errorCode))
        };
        if (reason is not null)
            properties.Add(new LogEventProperty("reason", new ScalarValue(reason)));

        logger.Write(new LogEvent(DateTimeOffset.UtcNow, LogEventLevel.Information,
            null, Metadata, properties));
    }

    private sealed class JsonLinesFormatter : ITextFormatter
    {
        public void Format(LogEvent logEvent, TextWriter output)
        {
            var metadata = new Dictionary<string, object?> { ["timestamp"] = logEvent.Timestamp.UtcDateTime };
            foreach (var (name, value) in logEvent.Properties)
                metadata[name] = ((ScalarValue)value).Value;
            output.WriteLine(JsonSerializer.Serialize(metadata));
        }
    }
}
