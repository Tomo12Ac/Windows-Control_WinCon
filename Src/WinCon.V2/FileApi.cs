using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using static WinCon.FileCall;

namespace WinCon;

internal sealed partial class FileApi : IAsyncDisposable
{
    private readonly WinConLayout layout;
    private readonly V2Settings options;
    private readonly WinConSettings settings;
    private readonly WinConFileSystem files;
    private readonly MutationHistory history;
    private readonly FileJobs jobs;
    private readonly Func<FileCall, CancellationToken, Task<string?>> askArchivePassword;
    private readonly Serilog.ILogger logger;
    private readonly FileOperationGate locks = new();
    private readonly SemaphoreSlim transfers;

    public FileApi(WinConLayout layout, WinConSettings settings, V2Settings options, MutationHistory history,
        Serilog.ILogger logger, CancellationToken stopping,
        Func<FileCall, CancellationToken, Task<string?>> askArchivePassword)
    {
        this.askArchivePassword = askArchivePassword;
        this.logger = logger;
        this.layout = layout;
        this.settings = settings;
        this.options = options;
        this.history = history;
        files = new(layout.Root, settings);
#if STAGE4_TEST
        if (Environment.GetEnvironmentVariable("WINCON_TEST_ARCHIVE_OBSERVER") == "1")
        {
            Environment.SetEnvironmentVariable("WINCON_TEST_ARCHIVE_OBSERVER", null);
            CheckArchiveObserver().GetAwaiter().GetResult();
        }
#endif
        RecoverCompressionScratch();
        jobs = new(settings, options, history, stopping);
        transfers = new(settings.FileTransferConcurrency);
    }

    internal void AttachCommandJobs(CommandEndpoints commands) => jobs.Commands = commands;

    public void Map(IEndpointRouteBuilder app)
    {
        app.MapPost("/file", (Delegate)HandleAsync);
        app.MapGet("/file/download", (Delegate)TransferAsync);
        app.MapPost("/file/upload", (Delegate)TransferAsync);
        jobs.Map(app);
    }

    public async ValueTask DisposeAsync()
    {
        await jobs.DisposeAsync();
        transfers.Dispose();
    }

    public static async Task<JsonDocument> ReadAsync(HttpContext c)
    {
        var doc = await JsonDocument.ParseAsync(c.Request.Body, new() { AllowDuplicateProperties = false }, c.RequestAborted);
        if (doc.RootElement.ValueKind == JsonValueKind.Object) return doc;
        doc.Dispose();
        throw Invalid();
    }

    public static IResult Fail(HttpContext c, Exception ex)
    {
        var e = Error(ex);
        return ApiReply.Failure(c, e.Code, e.Message, e.Retryable, e.DataPayload);
    }

    private async Task<IResult> HandleAsync(HttpContext c)
    {
        try
        {
            using var doc = await ReadAsync(c);
            var call = FileCall.FromRequest(doc.RootElement);
            call.Validate(options);
            async Task<IResult> Invoke()
            {
                try
                {
                    if (call.Op == "batch") return ApiReply.Success(await Batch(call, c.RequestAborted));
                    if (call.Job)
                    {
                        // Only detach the request from its JsonDocument for the life of the job.
                        var owned = new FileCall(call.Json.Clone());
                        var archive = call.Archive ? ArchiveOptions.Parse(call, options) : null;
                        if (archive != null) CheckArchivePaths(call);
                        else
                        {
                            var target = Resolve(call.Required("path"));
                            WinConFileSystem.RequireExists(target);
                            if (target.IsDirectory == (call.Op == "hash")) throw Invalid();
                        }
                        return ApiReply.Success(jobs.Start(call, (id, token, progress) =>
                            Execute(owned, token, false, archive, progress, id)));
                    }
                    if (call.Op == "read")
                    {
                        var file = Resolve(call.Required("path"));
                        using var lease = await locks.EnterAsync([new(file.Resolved, false, false)], c.RequestAborted) ?? throw Busy();
                        file = Recheck(file);
                        var name = call.Text("encoding", nullable: true);
                        await WinConFileSystem.ReadTextAsync(file, name == null ? Encoding.UTF8 : Encoding.GetEncoding(name),
                            name == null, c);
                        return Results.Empty;
                    }
                    return ApiReply.Success(await Execute(call, c.RequestAborted));
                }
                catch (Exception ex) when (!c.Response.HasStarted) { return Fail(c, ex); }
            }
            return call.Changes ? await history.ExecuteAsync(c, "/file", call.Id, Invoke, call.Legacy ? null : call.Fingerprint()) : await Invoke();
        }
        catch (Exception ex) when (!c.Response.HasStarted) { return Fail(c, ex); }
    }

    private FilePath Resolve(string path) => CheckResolved(files.Resolve(path));

    private FilePath CheckResolved(FilePath p, FilePath[]? listExclusions = null)
    {
#if STAGE4_TEST
        var sandbox = Path.Combine(layout.Work, "Stage7Fixture");
        if (!FilePath.Contains(sandbox, p.Requested) || !FilePath.Contains(sandbox, p.Resolved)) throw Denied();
#endif
        // A redirect is already forbidden. Report it before Guard can disclose
        // a resolved exclusion name that the caller never supplied.
        if (!p.Requested.Equals(p.Resolved, StringComparison.OrdinalIgnoreCase)) throw Denied();
        if (listExclusions is null) files.Guard(p);
        else
            foreach (var item in listExclusions)
                if (FilePath.Contains(item.Resolved, p.Resolved) || FilePath.Contains(item.Requested, p.Requested))
                    throw Denied();
        return p;
    }

    private FilePath Recheck(FilePath expected)
    {
        var now = Resolve(expected.Requested);
        if (!now.Resolved.Equals(expected.Resolved, StringComparison.OrdinalIgnoreCase) ||
            now.IsDirectory != expected.IsDirectory) throw Busy();
        return now;
    }

    private void GuardParent(FilePath parent)
    {
        foreach (string name in settings.ExcludedPaths)
        {
            var child = FilePath.Resolve(name, layout.Root);
            if (FilePath.Contains(parent.Resolved, child.Resolved) ||
                FilePath.Contains(parent.Requested, child.Requested)) throw Denied();
        }
    }

    private async Task<object> Execute(FileCall r, CancellationToken cancel, bool protect = false,
        ArchiveOptions? archive = null, Action<int>? progress = null, Guid jobId = default)
    {
        using var scope = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        if (r.Deadline(options) is > 0 and var deadline) scope.CancelAfter(deadline);
        var ct = scope.Token;
        ct.ThrowIfCancellationRequested();
        var op = r.Op;
        // Wait inside the accepted job, before acquiring file locks or touching the destination.
        if (archive != null && r.Flag("password_prompt"))
        {
            var value = await askArchivePassword(r, ct);
            ct.ThrowIfCancellationRequested();
            if (value == null) throw new ArchivePromptCancelled();
            if (value.Length == 0 || value.Contains('\0')) throw Invalid();
            archive = archive with { Password = value };
        }
        var source = Resolve(r.Required("path"));
        var dest = r.Archive || op is "copy" or "move" ? Resolve(r.Required("destination")) : null;
        var scopes = new List<FileScope> { new(source.Resolved, source.IsDirectory,
            op is "delete" or "write" or "mkdir" or "move" or "recycle" ||
            op == "attributes" && r.Has("set") || op == "compress" && r.Flag("delete_source")) };
        if (dest != null) scopes.Add(new(dest.Resolved, source.IsDirectory || op == "extract", true));
        using var lease = await locks.EnterAsync([.. scopes], ct) ?? throw Busy();
        source = Recheck(source);
        if (dest != null) dest = Recheck(dest);
        if (op is not ("write" or "mkdir")) WinConFileSystem.RequireExists(source);
        if (source.IsDirectory && op is "delete" or "move" or "recycle") GuardParent(source);
        if (source.IsDirectory && op == "move") GuardParent(dest!);
        ct.ThrowIfCancellationRequested();
        var path = source.Resolved;
        switch (op)
        {
            case "list": case "search": case "search_text": case "directory_size":
                return await Scan(r, source, ct);
            case "hash": case "read_range": case "read":
                return await ReadFile(r, path, ct);
            case "info": return WinConFileSystem.Info(path);
            case "attributes": return Attributes(r, path);
            case "recycle":
                await RecycleBin.MoveAsync(source, ct);
                return new { Path = path, Recycled = true };
            case "mkdir":
                Directory.CreateDirectory(path);
                return new { Path = path };
            case "write":
                var text = r.Text("text", true) ?? throw Invalid();
                bool append = r.Flag("append");
                if (!protect) return new { BytesWritten = await files.WriteAsync(source, text, append, ct) };
                var data = Encoding.UTF8.GetBytes(text);
                await FileTransfer.WriteAtomicallyAsync(path, data.Length,
                    s => s.WriteAsync(data, ct).AsTask(), ct, overwrite: false);
                return new { BytesWritten = data.Length };
            case "delete":
                files.Delete(source, r.Flag("recursive"), ct);
                return new { Path = path };
            case "copy":
                if (source.IsDirectory) return await CopyFolder(source, dest!, ct);
                if (protect && !source.IsDirectory)
                {
                    await using var stream = WinConFileSystem.OpenRead(path);
                    await FileTransfer.WriteAtomicallyAsync(dest!.Resolved, stream.Length,
                        s => stream.CopyToAsync(s, ct), ct, overwrite: false);
                }
                else await files.CopyAsync(source, dest!, ct);
                return new { Path = dest!.Resolved };
            case "move":
                await files.MoveAsync(source, dest!, ct);
                return new { Path = dest!.Resolved };
            case "compress": case "extract":
                return await RunArchive(r, source, dest!, archive!, progress!, jobId, ct);
            default: throw Invalid();
        }
    }

    // Called only after a prior failure. A malformed operation has its own
    // argument error, even when a valid operation would have been skipped.
    private bool Destructive(FileCall item)
    {
        switch (item.Op)
        {
            case "move": _ = item.Required("destination"); return true;
            case "delete": _ = item.Flag("recursive"); return true;
            case "recycle": return true;
            case "attributes": return item.Has("set");
            case "copy": return ExistingDestination(item.Required("destination"));
            case "write":
                if (!item.Json.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String) throw Invalid();
                _ = item.Flag("append");
                return ExistingDestination(item.Required("path"));
            default: return false;
        }
    }

    private bool ExistingDestination(string path)
    {
        try { return Resolve(path).Exists; }
        catch (Exception e) when (e is FileApiError or IOException or UnauthorizedAccessException or ArgumentException)
        { return true; }
    }

    private async Task<object> Batch(FileCall r, CancellationToken ct)
    {
        int success = 0, failed = 0, skipped = 0;
        var results = new List<object>();
        FileApiError? first = null;
        foreach (var node in r.Json.GetProperty("items").EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var item = new FileCall(node);
            int index = results.Count;
            string op = item.Op;
            try
            {
                item.Validate(options);
                if (first != null && Destructive(item))
                {
                    results.Add(new { index, op, Status = "skipped", Reason = "prior_failure" });
                    skipped++;
                    continue;
                }
                var data = await Execute(item, ct, first != null);
                results.Add(new { index, op, Status = "succeeded", data });
                success++;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                var error = Error(e);
                first ??= error;
                results.Add(new { index, op, Status = "failed", Error = Detail(error), Data = error.DataPayload });
                failed++;
            }
        }
        var summary = new { SucceededCount = success, FailedCount = failed, SkippedCount = skipped,
            Partial = success > 0 && failed > 0, results };
        if (success == 0) throw new FileApiError(first!.Code, first.Message, summary, first.Retryable);
        return summary;
    }

    private async Task<IResult> TransferAsync(HttpContext c)
    {
        bool acquired = transfers.Wait(0);
        MutationHistory.MutationTicket? ticket = null;
        IResult Full() => ApiReply.Failure(c, "busy", "File transfer limit reached.");
        try
        {
            var req = c.Request;
            bool upload = HttpMethods.IsPost(req.Method);
            var names = req.Query["path"];
            var ids = req.Query["client_request_id"];
            if (names.Count != 1 || ids.Count > 1 || string.IsNullOrWhiteSpace(names[0])) throw Invalid();
            string name = names[0]!;
            var ct = c.RequestAborted;
            if (!upload)
            {
                if (!acquired) return Full();
                var path = Resolve(name);
                using var lease = await locks.EnterAsync([new(path.Resolved, false, false)], ct) ?? throw Busy();
                path = Recheck(path);
                WinConFileSystem.RequireExists(path);
                await using var input = WinConFileSystem.OpenRead(path.Resolved);
                if (input.Length > settings.FileTransferBytes) throw new FileApiError("internal", "Transfer limit exceeded.");
                c.Response.ContentType = "application/octet-stream";
                c.Response.ContentLength = input.Length;
                await files.DownloadAsync(input, c.Response.Body, input.Length, ct);
                return Results.Empty;
            }
            if (req.ContentLength is not long length || length > settings.FileTransferBytes) throw Invalid();

            async Task<IResult> Store(Stream body)
            {
                try
                {
                    var path = Resolve(name);
                    using var lease = await locks.EnterAsync([new(path.Resolved, false, true)], ct) ?? throw Busy();
                    await files.UploadAsync(Recheck(path), body, length, ct);
                    return ApiReply.Success(new { BytesWritten = length });
                }
                catch (Exception e) { return Fail(c, e); }
            }
            if (ids.Count == 0) return acquired ? await Store(req.Body) : Full();
            if (string.IsNullOrWhiteSpace(ids[0]) || ids[0]!.Length > 128) throw Invalid();
            var metadata = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name))) + ":" + length;
            var attempt = history.Begin(ids[0]!, "/file/upload", metadata, acquired, out var priorDigest);
            if (attempt.FingerprintMismatch) throw Invalid("The request ID belongs to another transfer.");
            // A partial body cannot be compared. Its path and length still identify the running or failed request.
            if (attempt.Existing is { } partial && priorDigest == null) return ApiReply.Success(partial);
            if (!acquired) return Full();
            ticket = attempt.Ticket;
            if (ticket == null && attempt.Existing == null)
                return ApiReply.Failure(c, "busy", "The request record limit was reached.");
            ticket?.Start();

            async Task<string> Receive(Stream destination)
            {
                using var hash = SHA256.Create();
                await using var hashing = new CryptoStream(destination, hash, CryptoStreamMode.Write, leaveOpen: true);
                await files.DownloadAsync(req.Body, hashing, length, ct);
                await hashing.FlushFinalBlockAsync(ct);
                return Convert.ToHexString(hash.Hash!);
            }

            if (attempt.Existing is { } prior)
            {
                if (await Receive(Stream.Null) != priorDigest) throw Invalid("The upload content differs.");
                return ApiReply.Success(prior);
            }
            var temp = Path.Combine(layout.Temp, Guid.NewGuid().ToString("N"));
            files.Guard(files.Resolve(temp));
            await using var buffer = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                65536, FileOptions.DeleteOnClose | FileOptions.Asynchronous);
            ticket!.ReceivedUpload(await Receive(buffer));
            buffer.Position = 0;
            return await Store(buffer);
        }
        catch (Exception e) when (!c.Response.HasStarted)
        {
            c.Response.ContentType = null;
            c.Response.ContentLength = null;
            return Fail(c, e);
        }
        finally
        {
            ticket?.Complete(c.Items[typeof(ApiError)] as string);
            if (acquired) transfers.Release();
        }
    }
}
