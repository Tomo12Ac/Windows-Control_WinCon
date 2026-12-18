using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Net.Http.Headers;

namespace WinCon;

internal static class WinConHttp
{
    internal static WebApplication Create(ListenerBinding binding, int port, Serilog.ILogger logger,
        Func<IPAddress?, bool> allowSource, long bodyLimit, SystemLifecycle? lifecycle)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(WinConHttp).Assembly.GetName().Name,
            EnvironmentName = Environments.Production,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.AddServerHeader = false;
            server.Limits.MaxRequestBodySize = bodyLimit;
            server.Listen(binding.Address, port);
        });
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

        var app = builder.Build();
        app.UseRouting();
        app.Use(async (context, next) =>
        {
            var began = Stopwatch.GetTimestamp();
            var endpoint = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
            try
            {
                if (!allowSource(context.Connection.RemoteIpAddress) || !binding.Allows(context.Request.Host, port) ||
                    context.Request.Headers.ContainsKey(HeaderNames.Origin) || HttpMethods.IsOptions(context.Request.Method))
                {
                    await ApiReply.Failure(context, "forbidden", "Request is not allowed.").ExecuteAsync(context);
                    return;
                }
                var isSystemRequest = HttpMethods.IsPost(context.Request.Method) &&
                    string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/system", StringComparison.OrdinalIgnoreCase);
                using var lease = isSystemRequest ? null : lifecycle?.TryEnter(context);
                if (!isSystemRequest && lifecycle is not null && lease is null)
                {
                    await ApiReply.Failure(context, "busy", "Shutdown is in progress.").ExecuteAsync(context);
                    return;
                }
                if (!AcceptsBody(context))
                {
                    await ApiReply.Failure(context, "invalid_request", "Unsupported request content type.").ExecuteAsync(context);
                    return;
                }
                await next(context);
            }
            catch (BadHttpRequestException) when (!context.Response.HasStarted)
            {
                await ApiReply.Failure(context, "invalid_request", "Malformed HTTP request.").ExecuteAsync(context);
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                context.Items[typeof(ApiError)] = "internal";
            }
            catch (Exception)
            {
                context.Items[typeof(ApiError)] = "internal";
                if (context.Response.HasStarted)
                    context.Abort();
                else
                    await ApiReply.Failure(context, "internal", "Request failed.").ExecuteAsync(context);
            }
            finally
            {
                var code = context.Items[typeof(ApiError)] as string;
                RequestLog.Write(logger, endpoint, code is null && context.Response.StatusCode is >= 200 and < 400,
                    Stopwatch.GetElapsedTime(began).TotalMilliseconds, code);
            }
        });

        return app;
    }

    internal static void MapCommon(WebApplication app, long started, IReadOnlyList<string> capabilities,
        SystemLifecycle? lifecycle, MutationHistory? history)
    {
        app.MapGet("/health", () => ApiReply.Success(new
        {
            DeviceName = Environment.MachineName,
            Platform = "windows",
            Capabilities = capabilities,
            ApiVersion = 1,
            Version = typeof(WinConHttp).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()
                ?.InformationalVersion.Split('+')[0] ?? "unknown",
            UptimeSeconds = (long)Stopwatch.GetElapsedTime(started).TotalSeconds,
            SessionState = WindowsSession.GetState(),
            Shells = WindowsSession.GetShells(),
            LastRestart = lifecycle?.LastRestart
        }));
        if (history is not null)
            RequestHistoryEndpoints.Map(app, history);
        lifecycle?.Map(app);
        app.MapFallback((HttpContext context) => ApiReply.Failure(context, "not_found", "Endpoint was not found."));
    }

#if !WINCON_V2
    public static WebApplication Build(ListenerBinding binding, int port, long started,
        Serilog.ILogger logger, Func<IPAddress?, bool> allowSource, long bodyLimit,
        FileEndpoints? fileEndpoints = null, DesktopEndpoints? desktopEndpoints = null,
        SystemLifecycle? lifecycle = null, MutationHistory? history = null,
        CommandEndpoints? commandEndpoints = null, AppEndpoints? appEndpoints = null)
    {
        var app = Create(binding, port, logger, allowSource, bodyLimit, lifecycle);
        var capabilities = new List<string> { "health" };
        if (fileEndpoints is not null)
            capabilities.AddRange(["file", "file_transfer"]);
        if (desktopEndpoints is not null)
            capabilities.AddRange(["screen", "ui", "input"]);
        if (lifecycle is not null)
            capabilities.Add("system");
        if (history is not null)
            capabilities.Add("requests");
        if (commandEndpoints is not null)
            capabilities.AddRange(["command", "job"]);
        if (appEndpoints is not null)
            capabilities.Add("app");
        MapCommon(app, started, capabilities, lifecycle, history);
        if (commandEndpoints is null && appEndpoints is null)
            ReservedCommandEndpoints.Map(app);
        else
        {
            commandEndpoints?.Map(app);
            appEndpoints?.Map(app);
        }
        fileEndpoints?.Map(app);
        desktopEndpoints?.Map(app);
        return app;
    }
#endif

    private static bool AcceptsBody(HttpContext context)
    {
        var request = context.Request;
        var upload = HttpMethods.IsPost(request.Method) &&
            string.Equals(request.Path.Value?.TrimEnd('/'), "/file/upload", StringComparison.OrdinalIgnoreCase);
        if (!upload && context.Features.Get<IHttpRequestBodyDetectionFeature>()?.CanHaveBody != true)
            return true;
        var required = upload ? "application/octet-stream" : "application/json";
        return MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) &&
            mediaType.MediaType.Equals(required, StringComparison.OrdinalIgnoreCase);
    }
}
