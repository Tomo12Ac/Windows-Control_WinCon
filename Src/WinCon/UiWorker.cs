using System.Diagnostics;
using System.Text.Json;

namespace WinCon;

internal sealed class UiWorker : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Protocol = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        // A UI level adds both a node and a children array, plus the protocol envelope.
        MaxDepth = 128
    };
    private Process? process;
    private bool replacing;

    public async Task<JsonElement> QueryAsync(UiQuery query, CancellationToken cancellationToken)
    {
        if (replacing)
        {
            if (!await StopAsync())
                throw new DesktopApiError("busy", "The previous UI worker is still stopping.");
            replacing = false;
        }
        var worker = StartWorker();
        var count = 0;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(query.TimeoutSeconds));
        try
        {
            await worker.StandardInput.WriteLineAsync(JsonSerializer.Serialize(query, Protocol).AsMemory(), limit.Token);
            await worker.StandardInput.FlushAsync(limit.Token);
            while (true)
            {
                var line = await worker.StandardOutput.ReadLineAsync(limit.Token);
                if (line is null)
                    throw new IOException("The UI worker ended before sending a result.");
                using var frame = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = Protocol.MaxDepth });
                var root = frame.RootElement;
                if (root.TryGetProperty("count", out var progress))
                    count = progress.GetInt32();
                else if (root.TryGetProperty("data", out var data))
                    return data.Clone();
                else
                {
                    throw new DesktopApiError(root.GetProperty("code").GetString()!, root.GetProperty("message").GetString()!,
                        root.TryGetProperty("details", out var details) ? details.Clone() : null);
                }
            }
        }
        catch (OperationCanceledException)
        {
            await ResetAsync();
            cancellationToken.ThrowIfCancellationRequested();
            throw new DesktopApiError("timeout", "The UI worker did not complete in time.", new { Truncated = true, Count = count });
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            await ResetAsync();
            throw new DesktopApiError("internal", "The UI worker communication failed.");
        }
    }

    public static async Task<int> RunAsync(int parentPid, long parentStarted, Action<Exception>? diagnostics = null)
    {
        Console.InputEncoding = new System.Text.UTF8Encoding(false);
        Console.OutputEncoding = new System.Text.UTF8Encoding(false);
        using var parent = Process.GetProcessById(parentPid);
        if (parent.StartTime.ToUniversalTime().Ticks != parentStarted)
            return 1;
        _ = ExitWithParentAsync(parent);

        string? line;
        while ((line = await Console.In.ReadLineAsync()) is not null)
        {
            try
            {
                var query = JsonSerializer.Deserialize<UiQuery>(line, Protocol)
                    ?? throw new JsonException("Empty worker request.");
                if (WindowsSession.GetState() != "ready")
                    throw new DesktopApiError("locked", "The interactive session is not ready.");
                var result = new UiTree(query, count => Write(new { Count = count })).Read();
                Write(new { Data = result });
            }
            catch (DesktopApiError error)
            {
                Write(new { error.Code, error.Message, Details = error.DataPayload });
            }
            catch (Exception error)
            {
                diagnostics?.Invoke(error);
                Write(new { Code = "internal", Message = "UI discovery failed." });
            }
        }
        return 0;
    }

    public async ValueTask DisposeAsync()
    {
        if (!await StopAsync())
            throw new DesktopApiError("internal", "The UI worker exit could not be confirmed.");
    }

    private Process StartWorker()
    {
        if (process is { HasExited: false })
            return process;
        process?.Dispose();
        process = null;
        using var parent = Process.GetCurrentProcess();
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unknown.");
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardInputEncoding = new System.Text.UTF8Encoding(false)
        };
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(UiWorker).Assembly.Location);
        start.ArgumentList.Add("--ui-worker");
        start.ArgumentList.Add(parent.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture));
        process = Process.Start(start) ?? throw new InvalidOperationException("The UI worker could not be started.");
        return process;
    }

    private async Task ResetAsync()
    {
        replacing = true;
        if (!await StopAsync())
            return;
        replacing = false;
        try
        {
            StartWorker();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // A later request can retry process creation.
        }
    }

    private async Task<bool> StopAsync()
    {
        var worker = process;
        if (worker is null)
            return true;
        if (!worker.HasExited)
        {
            try
            {
                worker.Kill();
                await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch (Exception error) when (error is TimeoutException or System.ComponentModel.Win32Exception
                or InvalidOperationException)
            {
                if (!worker.HasExited)
                    return false;
            }
        }
        process = null;
        worker.Dispose();
        return true;
    }

    private static async Task ExitWithParentAsync(Process parent)
    {
        await parent.WaitForExitAsync();
        Environment.Exit(0);
    }

    private static void Write(object value)
    {
        Console.WriteLine(JsonSerializer.Serialize(value, Protocol));
        Console.Out.Flush();
    }
}
