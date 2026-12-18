#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Win32.SafeHandles;

namespace WinCon;

// POST /command, GET /job, GET /job/{id} for WinCon V1, integrated with the
// host: request recording and duplicate prevention go through the shared
// MutationHistory (via ExecuteAsync), responses use ApiReply, and GET
// /requests is served by the host (RequestHistoryEndpoints), not here.
// The V2 host maps only POST /command here and merges command jobs into its
// unified /job listing through ListViews, GetView and CancelJob.
internal sealed class CommandEndpoints : IDisposable
{
    // Values from the V1 plan (numeric table). Kept as constants here so the
    // module does not depend on host settings that may not exist yet.
    private static readonly TimeSpan ResponseTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaximumRuntime = TimeSpan.FromHours(1);
    private const int MaxConcurrentJobs = 8;
    private const int MaxResponseChars = 262_144;
    private const long MaxJobOutputBytes = 100L * 1024 * 1024;
    private const long MaxCompletedOutputBytes = 1024L * 1024 * 1024;
    private static readonly TimeSpan OutputRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan CompletedJobRetention = TimeSpan.FromMinutes(10);
    private const int MaxCompletedJobs = 100;
    private const int MaxRequestBodyBytes = 1024 * 1024;
    private const int MaxRequestIdLength = 128;

    private readonly string _defaultCwd;
    private readonly string _outputDirectory;
    private readonly MutationHistory _history;
    private readonly JobManager _jobs;
    private readonly Timer _cleanupTimer;
    private int _disposed;

    public CommandEndpoints(string installation, MutationHistory history)
    {
        _history = history ?? throw new ArgumentNullException(nameof(history));
        _defaultCwd = Path.GetFullPath(Path.Combine(installation, "Work"));
        _outputDirectory = Path.GetFullPath(Path.Combine(installation, "Data", "CommandOutput"));
        Directory.CreateDirectory(_outputDirectory);
        _jobs = new JobManager(_outputDirectory, MaximumRuntime, MaxConcurrentJobs,
            MaxJobOutputBytes);
        _cleanupTimer = new Timer(_ => Cleanup(), null,
            TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public void Map(IEndpointRouteBuilder endpoints)
    {
        MapCommandOnly(endpoints);
        endpoints.MapGet("/job", (Delegate)ListJobsAsync);
        endpoints.MapGet("/job/{id}", (Delegate)GetJobAsync);
    }

    public void MapCommandOnly(IEndpointRouteBuilder endpoints) =>
        endpoints.MapPost("/command", (Delegate)ExecuteCommandAsync);

    public (DateTimeOffset StartedAt, object View)[] ListViews(string? clientRequestId, string? state) =>
        _jobs.List(clientRequestId, state)
            .Select(job => (job.StartedAt, (object)BuildJobView(job, markRetrieved: false))).ToArray();

    public object? GetView(string id) =>
        Guid.TryParseExact(id, "D", out _) && _jobs.Get(id) is { } job
            ? BuildJobView(job, markRetrieved: true) : null;

    public bool HasJob(string id) => Guid.TryParseExact(id, "D", out _) && _jobs.Get(id) != null;

    // Returns null when the id is not a command job. Accepted is false when
    // the job already finished; its recorded outcome is left unchanged.
    public (bool Accepted, string State, string? Outcome)? CancelJob(string id)
    {
        if (!Guid.TryParseExact(id, "D", out _) || _jobs.Get(id) is not { } job) return null;
        bool accepted = job.RequestCancel();
        var snapshot = job.Snapshot(markRetrieved: false);
        return (accepted, snapshot.State, snapshot.Outcome);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cleanupTimer.Dispose();
        _jobs.Dispose();
    }

    private async Task<IResult> ExecuteCommandAsync(HttpContext context)
    {
        byte[] bodyBytes;
        using (var ms = new MemoryStream())
        {
            var buffer = new byte[8192];
            int read;
            while ((read = await context.Request.Body.ReadAsync(buffer)) > 0)
            {
                if (ms.Length + read > MaxRequestBodyBytes)
                    return ApiReply.Failure(context, "invalid_request", "Request body too large.");
                ms.Write(buffer, 0, read);
            }
            bodyBytes = ms.ToArray();
        }

        JsonElement root;
        try
        {
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(bodyBytes),
                new JsonDocumentOptions { AllowDuplicateProperties = false });
            root = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return ApiReply.Failure(context, "invalid_request", "Invalid JSON.");
        }
        if (root.ValueKind != JsonValueKind.Object)
            return ApiReply.Failure(context, "invalid_request", "Expected a JSON object.");

        foreach (var property in root.EnumerateObject())
        {
            if (property.Name is not ("shell" or "command" or "cwd" or "timeout_ms" or "client_request_id"))
                return ApiReply.Failure(context, "invalid_request", $"Unknown property: {property.Name}.");
        }

        if (!ReadString(root, "shell", out var shellName))
            return ApiReply.Failure(context, "invalid_request", "Invalid shell.");
        if (!ReadString(root, "command", out var command) || string.IsNullOrEmpty(command))
            return ApiReply.Failure(context, "invalid_request", "Invalid command.");
        if (!ReadString(root, "cwd", out var cwd))
            return ApiReply.Failure(context, "invalid_request", "Invalid cwd.");
        if (!ReadString(root, "client_request_id", out var requestId))
            return ApiReply.Failure(context, "invalid_request", "Invalid client_request_id.");
        if (requestId is not null &&
            (requestId.Length == 0 || requestId.Length > MaxRequestIdLength))
            return ApiReply.Failure(context, "invalid_request", "Invalid client_request_id.");

        int timeoutMs = (int)ResponseTimeout.TotalMilliseconds;
        if (root.TryGetProperty("timeout_ms", out var timeoutElement) &&
            timeoutElement.ValueKind != JsonValueKind.Null)
        {
            if (timeoutElement.ValueKind != JsonValueKind.Number ||
                !timeoutElement.TryGetInt32(out timeoutMs) ||
                timeoutMs < 0 || timeoutMs > (int)MaximumRuntime.TotalMilliseconds)
                return ApiReply.Failure(context, "invalid_request", "Invalid timeout_ms.");
        }

        shellName ??= "pwsh";
        ShellKind shell;
        string shellPath;
        switch (shellName)
        {
            case "pwsh":
                shell = ShellKind.PowerShell;
                if (FindShell("pwsh.exe") is not { } pwsh)
                    return ApiReply.Failure(context, "not_found", "Shell not found.");
                shellPath = pwsh;
                break;
            case "powershell":
                shell = ShellKind.PowerShell;
                if (FindShell("powershell.exe") is not { } powershell)
                    return ApiReply.Failure(context, "not_found", "Shell not found.");
                shellPath = powershell;
                break;
            case "cmd":
                shell = ShellKind.Cmd;
                shellPath = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
                if (!File.Exists(shellPath))
                    return ApiReply.Failure(context, "not_found", "Shell not found.");
                break;
            default:
                return ApiReply.Failure(context, "invalid_request", "Unknown shell.");
        }

        cwd ??= _defaultCwd;
        if (!Path.IsPathFullyQualified(cwd))
            return ApiReply.Failure(context, "invalid_request", "cwd must be absolute.");
        try { cwd = Path.GetFullPath(cwd); }
        catch (ArgumentException)
        {
            return ApiReply.Failure(context, "invalid_request", "Invalid cwd.");
        }
        if (!Directory.Exists(cwd))
            return ApiReply.Failure(context, "not_found", "Working directory not found.");

        var request = new CommandRequest(shell, shellPath, command!, cwd,
            TimeSpan.FromMilliseconds(timeoutMs), requestId);
        string fingerprint = ComputeFingerprint(bodyBytes);
        return await _history.ExecuteAsync(context, "/command", requestId,
            () => RunCommandOperationAsync(context, request), fingerprint);
    }

    private async Task<IResult> RunCommandOperationAsync(
        HttpContext context, CommandRequest request)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return ApiReply.Failure(context, "internal", "Server is shutting down.");

        JobRecord job;
        try
        {
            job = _jobs.Start(request);
        }
        catch (TooManyJobsException)
        {
            return ApiReply.Failure(context, "busy", "Too many running commands.");
        }
        catch (CommandLineTooLongException)
        {
            return ApiReply.Failure(context, "invalid_request", "Command line too long.");
        }

        bool finished = await job.WaitAsync(request.ResponseTimeout);
        if (!finished)
        {
            // Per the plan: on response timeout the reply is a fixed failure
            // shape (code timeout, retryable false) whose data carries the
            // job id, and the command keeps running as a job.
            return ApiReply.Failure(context, "timeout",
                "Command continues as a job.", retryable: false,
                data: new { job_id = job.Id });
        }
        CleanupOutputFiles();
        return ApiReply.Success(BuildJobView(job, markRetrieved: false));
    }

    private Task<IResult> ListJobsAsync(HttpContext context)
    {
        string? requestId = context.Request.Query["client_request_id"];
        string? state = context.Request.Query["state"];
        var jobs = _jobs.List(requestId, state)
            .Select(job => BuildJobView(job, markRetrieved: false)).ToArray();
        return Task.FromResult(ApiReply.Success(new { jobs }));
    }

    private Task<IResult> GetJobAsync(HttpContext context, string id)
    {
        if (!Guid.TryParseExact(id, "D", out _) || _jobs.Get(id) is not { } job)
            return Task.FromResult(
                ApiReply.Failure(context, "not_found", "Job not found."));
        return Task.FromResult(ApiReply.Success(BuildJobView(job, markRetrieved: true)));
    }

    private object BuildJobView(JobRecord job, bool markRetrieved)
    {
        var snapshot = job.Snapshot(markRetrieved);
        string? stdoutPath = snapshot.OutputTruncated &&
            File.Exists(job.StdoutPath) ? job.StdoutPath : null;
        string? stderrPath = snapshot.OutputTruncated &&
            File.Exists(job.StderrPath) ? job.StderrPath : null;
        return new
        {
            job_id = job.Id,
            kind = "command",
            client_request_id = job.ClientRequestId,
            state = snapshot.State,
            outcome = snapshot.Outcome,
            cancel_requested = snapshot.CancelRequested,
            exit_code = snapshot.ExitCode,
            started_at = job.StartedAt.ToString("O", CultureInfo.InvariantCulture),
            finished_at = snapshot.FinishedAt?.ToString("O", CultureInfo.InvariantCulture),
            stdout = snapshot.Stdout,
            stderr = snapshot.Stderr,
            stdout_truncated = snapshot.OutputTruncated,
            stderr_truncated = snapshot.OutputTruncated,
            stdout_path = stdoutPath,
            stderr_path = stderrPath,
            output_truncated = snapshot.OutputTruncated
        };
    }

    private void Cleanup()
    {
        try
        {
            _jobs.Prune(CompletedJobRetention, MaxCompletedJobs);
            CleanupOutputFiles();
        }
        catch
        {
            // Cleanup must never take the server down.
        }
    }

    private void CleanupOutputFiles()
    {
        try
        {
            var running = _jobs.RunningOutputPaths();
            var files = new DirectoryInfo(_outputDirectory).EnumerateFiles()
                .Where(f => !running.Contains(f.FullName))
                .Select(f => new
                {
                    File = f,
                    Retrieved = _jobs.WasRetrieved(JobIdFromOutputName(f.Name))
                }).ToList();
            var now = DateTimeOffset.UtcNow;
            foreach (var item in files.Where(x => now - x.File.LastWriteTimeUtc > OutputRetention))
                TryDelete(item.File.FullName);
            files = files.Where(x => x.File.Exists).ToList();
            long total = files.Sum(x => x.File.Length);
            if (total <= MaxCompletedOutputBytes) return;
            foreach (var item in files.Where(x => x.Retrieved)
                         .OrderBy(x => x.File.LastWriteTimeUtc))
            {
                if (total <= MaxCompletedOutputBytes) break;
                long len = item.File.Length;
                if (TryDelete(item.File.FullName)) total -= len;
            }
            foreach (var item in files.Where(x => !x.Retrieved)
                         .OrderBy(x => x.File.LastWriteTimeUtc))
            {
                if (total <= MaxCompletedOutputBytes) break;
                long len = item.File.Length;
                if (TryDelete(item.File.FullName)) total -= len;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string JobIdFromOutputName(string fileName)
    {
        // Output files are named "{job-id}-stdout.bin" / "{job-id}-stderr.bin"
        // and job ids themselves contain hyphens, so strip the known suffix.
        string name = Path.GetFileNameWithoutExtension(fileName);
        if (name.EndsWith("-stdout", StringComparison.Ordinal))
            return name[..^"-stdout".Length];
        if (name.EndsWith("-stderr", StringComparison.Ordinal))
            return name[..^"-stderr".Length];
        return name;
    }

    private static bool TryDelete(string path)
    {
        try { File.Delete(path); return true; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? FindShell(string fileName)
    {
        string? system = Environment.GetEnvironmentVariable("SystemRoot");
        if (system is not null)
        {
            string candidate = Path.Combine(system, "System32",
                "WindowsPowerShell", "v1.0", fileName);
            if (fileName.Equals("powershell.exe", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(candidate))
                return candidate;
        }
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator))
        {
            string d = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(d)) continue;
            string candidate = Path.Combine(d, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static bool ReadString(JsonElement root, string name, out string? result)
    {
        result = null;
        if (!root.TryGetProperty(name, out var e) || e.ValueKind == JsonValueKind.Null)
            return true;
        if (e.ValueKind != JsonValueKind.String) return false;
        result = e.GetString();
        return true;
    }

    private static string ComputeFingerprint(byte[] bodyBytes)
    {
        using var doc = JsonDocument.Parse(bodyBytes);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
            WriteCanonical(writer, doc.RootElement);
        return Convert.ToHexString(SHA256.HashData(ms.ToArray()));
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var p in element.EnumerateObject()
                             .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(p.Name);
                    WriteCanonical(writer, p.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }
}

internal enum ShellKind { PowerShell, Cmd }

internal sealed record CommandRequest(ShellKind Shell, string ShellPath, string Command,
    string WorkingDirectory, TimeSpan ResponseTimeout, string? ClientRequestId);

internal sealed class TooManyJobsException : Exception { }

internal sealed class CommandLineTooLongException : Exception { }

internal sealed record JobSnapshot(string State, int? ExitCode, DateTimeOffset? FinishedAt,
    string Stdout, string Stderr, bool OutputTruncated, string? Outcome = null,
    bool CancelRequested = false);

internal sealed class JobRecord
{
    private readonly object _gate = new();
    private readonly TaskCompletionSource _done =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string _state = "running";
    private int? _exitCode;
    private DateTimeOffset? _finishedAt;
    private string _stdoutPreview = string.Empty;
    private string _stderrPreview = string.Empty;
    private bool _outputTruncated;
    private bool _retrieved;
    private string? _outcome;
    private bool _cancelRequested;
    private readonly CancellationTokenSource _cancel = new();

    public CancellationToken CancelToken => _cancel.Token;

    public bool RequestCancel()
    {
        lock (_gate)
        {
            if (_state == "done") return false;
            if (!_cancelRequested)
            {
                _cancelRequested = true;
                _cancel.Cancel();
            }
            return true;
        }
    }

    public JobRecord(string id, string? clientRequestId, DateTimeOffset startedAt,
        string stdoutPath, string stderrPath)
    {
        Id = id;
        ClientRequestId = clientRequestId;
        StartedAt = startedAt;
        StdoutPath = stdoutPath;
        StderrPath = stderrPath;
    }

    public string Id { get; }
    public string? ClientRequestId { get; }
    public DateTimeOffset StartedAt { get; }
    public string StdoutPath { get; }
    public string StderrPath { get; }

    public async Task<bool> WaitAsync(TimeSpan timeout)
    {
        if (_done.Task.IsCompleted) return true;
        if (timeout <= TimeSpan.Zero) return false;
        try
        {
            await _done.Task.WaitAsync(timeout);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    public void Complete(int? exitCode, string stdoutPreview, string stderrPreview,
        bool outputTruncated, string? outcome = null)
    {
        lock (_gate)
        {
            _state = "done";
            _outcome = outcome ?? (_cancelRequested ? "cancelled" : "succeeded");
            _exitCode = exitCode;
            _finishedAt = DateTimeOffset.UtcNow;
            _stdoutPreview = stdoutPreview;
            _stderrPreview = stderrPreview;
            _outputTruncated = outputTruncated;
        }
        _done.TrySetResult();
    }

    public JobSnapshot Snapshot(bool markRetrieved)
    {
        lock (_gate)
        {
            if (markRetrieved && _state == "done") _retrieved = true;
            return new JobSnapshot(_state, _exitCode, _finishedAt,
                _stdoutPreview, _stderrPreview, _outputTruncated, _outcome, _cancelRequested);
        }
    }

    public bool IsCompleted
    {
        get { lock (_gate) return _state == "done"; }
    }

    public DateTimeOffset? FinishedAt
    {
        get { lock (_gate) return _finishedAt; }
    }

    public bool WasRetrieved
    {
        get { lock (_gate) return _retrieved; }
    }
}

internal sealed class JobManager : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JobRecord> _jobs = new(StringComparer.Ordinal);
    private readonly string _outputDirectory;
    private readonly TimeSpan _maximumRuntime;
    private readonly int _maxConcurrent;
    private readonly long _maxJobOutputBytes;
    private int _running;
    private bool _disposed;

    public JobManager(string outputDirectory, TimeSpan maximumRuntime,
        int maxConcurrent, long maxJobOutputBytes)
    {
        _outputDirectory = outputDirectory;
        _maximumRuntime = maximumRuntime;
        _maxConcurrent = maxConcurrent;
        _maxJobOutputBytes = maxJobOutputBytes;
    }

    public JobRecord Start(CommandRequest request)
    {
        string id = Guid.NewGuid().ToString("D");
        string stdoutPath = Path.Combine(_outputDirectory, id + "-stdout.bin");
        string stderrPath = Path.Combine(_outputDirectory, id + "-stderr.bin");
        var job = new JobRecord(id, request.ClientRequestId,
            DateTimeOffset.UtcNow, stdoutPath, stderrPath);
        lock (_gate)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(JobManager));
            if (_running >= _maxConcurrent) throw new TooManyJobsException();
            _running++;
            _jobs.Add(id, job);
        }
        _ = Task.Run(() => RunJobAsync(job, request));
        return job;
    }

    private async Task RunJobAsync(JobRecord job, CommandRequest request)
    {
        try
        {
            var result = await ProcessJobRunner.RunAsync(request, job.StdoutPath,
                job.StderrPath, _maximumRuntime, _maxJobOutputBytes, job.CancelToken);
            job.Complete(result.ExitCode, result.StdoutPreview,
                result.StderrPreview, result.OutputTruncated, result.Outcome);
        }
        catch
        {
            job.Complete(null, string.Empty, string.Empty, false);
        }
        finally
        {
            lock (_gate) _running--;
        }
    }

    public JobRecord? Get(string id)
    {
        lock (_gate) return _jobs.GetValueOrDefault(id);
    }

    public IReadOnlyList<JobRecord> List(string? clientRequestId, string? state)
    {
        lock (_gate)
        {
            return _jobs.Values
                .Where(j => clientRequestId is null || j.ClientRequestId == clientRequestId)
                .Where(j => state is null || j.Snapshot(false).State == state)
                .OrderBy(j => j.StartedAt)
                .ToArray();
        }
    }

    public HashSet<string> RunningOutputPaths()
    {
        lock (_gate)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var job in _jobs.Values.Where(j => !j.IsCompleted))
            {
                set.Add(job.StdoutPath);
                set.Add(job.StderrPath);
            }
            return set;
        }
    }

    public bool WasRetrieved(string jobId) =>
        Get(jobId)?.WasRetrieved ?? false;

    public void Prune(TimeSpan retention, int maxCompleted)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (string id in _jobs.Values
                         .Where(j => j.FinishedAt is { } f && now - f > retention)
                         .Select(j => j.Id).ToList())
                _jobs.Remove(id);
            var completed = _jobs.Values.Where(j => j.IsCompleted)
                .OrderBy(j => j.FinishedAt).ToList();
            while (completed.Count > maxCompleted)
            {
                _jobs.Remove(completed[0].Id);
                completed.RemoveAt(0);
            }
        }
    }

    public void Dispose()
    {
        JobRecord[] running;
        lock (_gate)
        {
            _disposed = true;
            running = _jobs.Values.Where(j => !j.IsCompleted).ToArray();
        }
        foreach (var job in running) job.RequestCancel();
    }
}

internal sealed record ProcessRunResult(int? ExitCode, string StdoutPreview,
    string StderrPreview, bool OutputTruncated, string? Outcome = null);

internal static class ProcessJobRunner
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false, false);
    private static readonly Encoding Cp932 = Encoding.GetEncoding(932);

    public static async Task<ProcessRunResult> RunAsync(CommandRequest request,
        string stdoutPath, string stderrPath, TimeSpan maximumRuntime,
        long maxJobOutputBytes, CancellationToken cancel = default)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = request.ShellPath,
            WorkingDirectory = request.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        foreach (string arg in BuildArguments(request))
            startInfo.ArgumentList.Add(arg);

        using var process = new Process { StartInfo = startInfo };
        using var jobObject = new JobObject();
        process.Start();
        try { jobObject.Assign(process); }
        catch (Win32Exception) { /* best effort; see the plan's guarantee scope */ }
        process.StandardInput.Close();

        await using var stdoutFile = new FileStream(stdoutPath, FileMode.Create,
            FileAccess.Write, FileShare.Read, 8192, useAsync: true);
        await using var stderrFile = new FileStream(stderrPath, FileMode.Create,
            FileAccess.Write, FileShare.Read, 8192, useAsync: true);
        var counter = new OutputCounter(maxJobOutputBytes);
        Task outTask = PumpAsync(process.StandardOutput.BaseStream, stdoutFile, counter);
        Task errTask = PumpAsync(process.StandardError.BaseStream, stderrFile, counter);

        using var deadline = new CancellationTokenSource(maximumRuntime);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancel);
        string? outcome = null;
        try
        {
            await process.WaitForExitAsync(linked.Token);
        }
        catch (OperationCanceledException)
        {
            outcome = cancel.IsCancellationRequested ? "cancelled" : "timed_out";
            jobObject.Terminate();
            try { await process.WaitForExitAsync(
                new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token); }
            catch (OperationCanceledException) { }
        }
        await Task.WhenAll(outTask, errTask);

        string stdoutPreview = await ReadPreviewAsync(stdoutPath);
        string stderrPreview = await ReadPreviewAsync(stderrPath);
        int? exitCode = outcome is null && process.HasExited ? process.ExitCode : null;
        return new ProcessRunResult(exitCode, stdoutPreview, stderrPreview,
            counter.Truncated, outcome);
    }

    private static IReadOnlyList<string> BuildArguments(CommandRequest request)
    {
        if (request.Shell == ShellKind.Cmd)
        {
            string line = "chcp 65001 >nul & " + request.Command;
            if (line.Length > 8191) throw new CommandLineTooLongException();
            return new[] { "/d", "/s", "/c", line };
        }
        string script = "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8\n" +
            "$OutputEncoding = [System.Text.Encoding]::UTF8\n" + request.Command;
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        string total = "-NoProfile -NonInteractive -EncodedCommand " + encoded;
        if (total.Length > 32767) throw new CommandLineTooLongException();
        return new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded };
    }

    private sealed class OutputCounter
    {
        private long _total;
        private readonly long _limit;
        public OutputCounter(long limit) => _limit = limit;
        public bool Truncated { get; private set; }

        public int Accept(int count)
        {
            long room = _limit - Interlocked.Read(ref _total);
            if (room <= 0)
            {
                Truncated = true;
                return 0;
            }
            int take = (int)Math.Min(count, room);
            if (take < count) Truncated = true;
            Interlocked.Add(ref _total, take);
            return take;
        }
    }

    private static async Task PumpAsync(Stream source, FileStream sink,
        OutputCounter counter)
    {
        var buffer = new byte[8192];
        int read;
        while ((read = await source.ReadAsync(buffer)) > 0)
        {
            int take = counter.Accept(read);
            if (take > 0)
                await sink.WriteAsync(buffer.AsMemory(0, take));
        }
        await sink.FlushAsync();
    }

    private static async Task<string> ReadPreviewAsync(string path)
    {
        byte[] bytes;
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite, 8192, useAsync: true))
        using (var ms = new MemoryStream())
        {
            await fs.CopyToAsync(ms);
            bytes = ms.ToArray();
        }
        return ConvertPreview(bytes, CommandEndpointsPreviewLimit.Value);
    }

    private static string ConvertPreview(byte[] bytes, int maxChars)
    {
        string text = Decode(bytes);
        if (text.Length <= maxChars) return text;
        return text.Substring(0, maxChars);
    }

    private static string Decode(byte[] bytes)
    {
        var strictUtf8 = new UTF8Encoding(false, true);
        try
        {
            return strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Cp932.GetString(bytes);
        }
    }
}

// The response preview limit, shared with the endpoint class above.
internal static class CommandEndpointsPreviewLimit
{
    public const int Value = 262_144;
}

internal sealed class JobObject : IDisposable
{
    private readonly SafeFileHandle _handle;

    public JobObject()
    {
        _handle = CreateJobObjectW(IntPtr.Zero, null);
        if (_handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());
        var info = new JobObjectExtendedLimitInformation
        {
            BasicLimitInformation = new JobObjectBasicLimitInformation
            {
                LimitFlags = JobObjectLimitKillOnJobClose
            }
        };
        int length = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
        IntPtr ptr = Marshal.AllocHGlobal(length);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(_handle, JobObjectInfoClass.ExtendedLimitInformation,
                    ptr, (uint)length))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Terminate()
    {
        TerminateJobObject(_handle, 1);
    }

    public void Dispose() => _handle.Dispose();

    private const uint JobObjectLimitKillOnJobClose = 0x00002000;

    private enum JobObjectInfoClass
    {
        ExtendedLimitInformation = 9
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        public JobObjectBasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr lpJobAttributes,
        string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle hJob,
        JobObjectInfoClass infoClass, IntPtr info, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle hJob,
        IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle hJob, uint exitCode);
}
