using System.Diagnostics;
using System.Text;

namespace WinCon;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--ui-worker", var pid, var started] &&
            int.TryParse(pid, out var parentPid) && long.TryParse(started, out var parentStarted))
            return UiWorker.RunAsync(parentPid, parentStarted).GetAwaiter().GetResult();

        RestartResult? restartResult = null;
        if (args.Length > 0)
        {
            if (!RestartSuccessor.TryParse(args, out var successor) ||
                (restartResult = successor!.WaitForPredecessor()) is null)
                return 1;
        }

        using var mutex = new Mutex(false, @"Local\MuseControl.WinCon.Main");
        try
        {
            if (!mutex.WaitOne(restartResult is null ? TimeSpan.Zero : TimeSpan.FromMinutes(1)))
                return 0;
        }
        catch (AbandonedMutexException)
        {
        }
        try
        {
            return RunAsync(restartResult).GetAwaiter().GetResult();
        }
        finally
        {
            mutex.ReleaseMutex();
        }
    }

    private static async Task<int> RunAsync(RestartResult? restartResult)
    {
        var started = Stopwatch.GetTimestamp();
        var installation = WinConSettings.FindInstallation();
        using var logger = RequestLog.Open(Path.Combine(installation, "Logs"));
        WinConSettings settings;
        try
        {
            settings = WinConSettings.Load(installation);
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            var reason = error is InvalidDataException ? error.Message : "Configuration could not be read or created.";
            RequestLog.Write(logger, "startup", false, Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                "internal", reason);
            return 0;
        }

        using var stopping = new CancellationTokenSource();
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var history = new MutationHistory(settings.RequestCountLimit,
            TimeSpan.FromSeconds(settings.RequestRetentionSeconds), TimeProvider.System);
        var fileEndpoints = new FileEndpoints(installation, settings, history);
        var desktopEndpoints = new DesktopEndpoints(settings, history, WindowsSession.GetState, DisplayLayout.Read);
        var lifecycle = new SystemLifecycle(TimeSpan.FromSeconds(settings.ShutdownGraceSeconds),
            history, RestartSuccessor.Start, stopping.CancelAsync, restartResult);
        var commandEndpoints = new CommandEndpoints(installation, history);
        var appEndpoints = new AppEndpoints(installation, history);
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stopping.Cancel();
        }
        Console.CancelKeyPress += Cancel;

        var listener = new ListenerSupervisor(TailscaleBinding.DiscoverAsync,
            async (binding, cancellationToken) =>
            {
                var app = WinConHttp.Build(binding, settings.Port, started, logger,
                    TailscaleBinding.IsTailscaleIPv4, settings.FileTransferBytes, fileEndpoints, desktopEndpoints, lifecycle, history, commandEndpoints, appEndpoints);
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
            (ok, reason) => RequestLog.Write(logger, "listener", ok, 0, ok ? null : "internal", reason));
        var unconfirmed = false;
        try
        {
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
                    await desktopEndpoints.DisposeAsync();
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
