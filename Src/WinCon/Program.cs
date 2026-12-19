using System.Diagnostics;
using System.Text;

namespace WinCon;

internal static class Program
{
    private static int Main(string[] args)
    {
#if WINCON_V2
        if (args is ["--tools"]) return ToolWindow.Run();
#endif
        if (args is ["--ui-worker", var pid, var started] &&
#if WINCON_V2
            Console.IsInputRedirected &&
#endif
            int.TryParse(pid, out var parentPid) && long.TryParse(started, out var parentStarted))
            return UiWorker.RunAsync(parentPid, parentStarted).GetAwaiter().GetResult();

        RestartResult? restartResult = null;
        if (RestartSuccessor.TryParse(args, out var successor))
        {
            if ((restartResult = successor!.WaitForPredecessor()) is null)
                return 1;
        }
#if WINCON_VALIDATION
        var validation = ValidationHost.Parse(args, restartResult);
        if (validation.ExitCode is int result) return result;
        var layout = new DevelopmentLayout();
        var instance = DevelopmentLayout.InstanceName(layout.Config, DevelopmentLayout.Port);
#else
        if (args.Length > 0 && restartResult is null) return 1;
        const string instance = @"Local\MuseControl.WinCon.Main";
#endif
        using var mutex = new Mutex(false, instance);
        try
        {
            if (!mutex.WaitOne(restartResult is null ? TimeSpan.Zero : TimeSpan.FromMinutes(1)))
#if WINCON_VALIDATION
                return 3;
#else
                return 0;
#endif
        }
        catch (AbandonedMutexException)
        {
        }
        try
        {
#if WINCON_VALIDATION
            return RunAsync(restartResult, layout, validation).GetAwaiter().GetResult();
#else
            return RunAsync(restartResult).GetAwaiter().GetResult();
#endif
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

#if WINCON_VALIDATION
    private static async Task<int> RunAsync(RestartResult? restartResult, DevelopmentLayout layout, ValidationHost validation)
#else
    private static async Task<int> RunAsync(RestartResult? restartResult)
#endif
    {
        var started = Stopwatch.GetTimestamp();
#if WINCON_VALIDATION
        var installation = layout.Root;
#elif WINCON_V2
        if (WinConLayout.PackageRoot(AppContext.BaseDirectory) is not { } installation) return 4;
        var layout = new WinConLayout(installation);
        layout.Prepare();
#else
        var installation = WinConSettings.FindInstallation();
#endif
        using var logger = RequestLog.Open(Path.Combine(installation, "Logs"));
        WinConSettings settings;
#if WINCON_V2
        V2Settings options;
#endif
        try
        {
            settings = WinConSettings.Load(installation);
#if WINCON_V2
            options = V2Settings.Load(layout.Config);
#if WINCON_VALIDATION
            validation.Validate(settings, options);
#endif
#endif
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            var reason = error is InvalidDataException ? error.Message : "Configuration could not be read or created.";
            RequestLog.Write(logger, "startup", false, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                "internal", reason);
#if WINCON_V2
            return 4;
#else
            return 0;
#endif
        }

        using var stopping = new CancellationTokenSource();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var history = new MutationHistory(settings.RequestCountLimit,
            TimeSpan.FromSeconds(settings.RequestRetentionSeconds), TimeProvider.System);
        var lifecycle = new SystemLifecycle(TimeSpan.FromSeconds(settings.ShutdownGraceSeconds),
            history, RestartSuccessor.Start, stopping.CancelAsync, restartResult);
#if WINCON_V2
        var features = new WinConFeatures(layout, settings, options, history, lifecycle, logger, stopping.Token
#if WINCON_VALIDATION
            , validation
#endif
        );
        WebApplication Build(ListenerBinding binding) => features.Build(binding, started);
#else
        var fileEndpoints = new FileEndpoints(installation, settings, history);
        var desktopEndpoints = new DesktopEndpoints(settings, history, WindowsSession.GetState, DisplayLayout.Read);
        var commandEndpoints = new CommandEndpoints(installation, history);
        var appEndpoints = new AppEndpoints(installation, history);
        WebApplication Build(ListenerBinding binding) => WinConHttp.Build(binding, settings.Port, started, logger,
            TailscaleBinding.IsTailscaleIPv4, settings.FileTransferBytes, fileEndpoints, desktopEndpoints, lifecycle,
            history, commandEndpoints, appEndpoints);
#endif
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stopping.Cancel();
        }
        Console.CancelKeyPress += Cancel;

        var listener = new ListenerSupervisor(
#if STAGE4_TEST
            validation.DiscoverAsync,
#else
            TailscaleBinding.DiscoverAsync,
#endif
            async (binding, cancellationToken) =>
            {
                var app = Build(binding);
                try
                {
                    await app.StartAsync(cancellationToken);
                    return new RunningHttpServer(app);
                }
                catch
                {
                    await app.DisposeAsync();
                    throw;
                }
            },
            (ok, reason) =>
            {
                RequestLog.Write(logger, "listener", ok, 0, ok ? null : "internal", reason);
#if WINCON_VALIDATION
                if (ok) validation.Ready();
#endif
            });
        var unconfirmed = false;
        try
        {
#if STAGE4_TEST
            if (validation.RebindCheck)
            {
                await validation.CheckRebindAsync(listener, stopping.Token);
                return 0;
            }
#endif
#if WINCON_VALIDATION
            if (restartResult is null && Console.IsInputRedirected)
                validation.WatchController(stopping);
#endif
            await listener.RunAsync(TimeSpan.FromSeconds(settings.RebindIntervalSeconds), stopping.Token);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            try
            {
                await listener.DisposeAsync();
            }
            finally
            {
                try
                {
#if WINCON_V2
                    await features.DisposeAsync();
                    RequestLog.Write(logger, "shutdown", true, 0);
#else
                    await desktopEndpoints.DisposeAsync();
#endif
                }
                catch (DesktopApiError error)
                {
                    RequestLog.Write(logger, "shutdown", false, 0, error.Code, error.Message);
                    unconfirmed = true;
                }
            }
        }
        return unconfirmed && lifecycle.RestartRequested ? 1 : 0;
    }

    private sealed class RunningHttpServer(WebApplication application) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await application.StopAsync(deadline.Token);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                await application.DisposeAsync();
            }
        }
    }
}
