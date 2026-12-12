using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using WinCon;

internal static class FileEndpointChecks
{
    public static async Task RunAsync(string installation, string testRoot, bool largeTransfer)
    {
        var fixture = Directory.CreateDirectory(Path.Combine(testRoot, "FileFixture")).FullName;
        var configuration = Directory.CreateDirectory(Path.Combine(fixture, "Config")).FullName;
        var scratch = Directory.CreateDirectory(Path.Combine(fixture, "Work")).FullName;
        var protectedFolder = Directory.CreateDirectory(Path.Combine(fixture, "Src")).FullName;
        Directory.CreateDirectory(Path.Combine(fixture, "Bin"));
        File.Copy(Path.Combine(installation, "Config", "WinCon.example.json"), Path.Combine(configuration, "WinCon.example.json"));
        var settings = WinConSettings.Load(fixture);
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var clock = new ManualTime();
        VerifyHistory(clock);
        await VerifyGateAsync(scratch);
        await VerifyPartialAppendAsync();
        await VerifyIdleTimeoutAsync();

        using var log = RequestLog.Open(Path.Combine(fixture, "Logs"));
        var history = new MutationHistory(settings.RequestCountLimit, TimeSpan.FromSeconds(settings.RequestRetentionSeconds), clock);
        var routes = new FileEndpoints(fixture, settings, history);
        var binding = new ListenerBinding(IPAddress.Loopback, "win.test.ts.net", "file-test");
        await using var app = WinConHttp.Build(binding, 0, Stopwatch.GetTimestamp(), log,
            IPAddress.Loopback.Equals, settings.FileTransferBytes, routes, history: history);
        var endFixture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/test-incomplete-download", async (HttpContext context) =>
        {
            context.Response.ContentLength = 10;
            context.Response.ContentType = "application/octet-stream";
            await context.Response.StartAsync(context.RequestAborted);
            using var stream = new EndedDownload(endFixture.Task);
            await new FileTransfer(TimeSpan.FromSeconds(5)).CopyExactlyAsync(stream, context.Response.Body, 10,
                context.RequestAborted);
        });
        await app.StartAsync();
        try
        {
            using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromMinutes(3) };
            client.DefaultRequestHeaders.Host = "win";
            const string doc = "日本語のファイル.txt";
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "write", path = doc, text = "最初🙂" }));
            var appendRequest = new { op = "write", path = doc, text = "\n追記", append = true, client_request_id = "append-probe" };
            await DataAsync(await client.PostAsJsonAsync("/file", appendRequest));
            var repeat = await DataAsync(await client.PostAsJsonAsync("/file", appendRequest));
            Check(repeat.GetProperty("state").GetString() == "done", "The repeat did not return a completed record.");
            var queried = await DataAsync(await client.GetAsync("/requests?client_request_id=append-probe"));
            Check(queried.GetRawText() == repeat.GetRawText() && queried.GetProperty("endpoint").GetString() == "/file" &&
                queried.GetProperty("started_at").GetDateTimeOffset().Offset == TimeSpan.Zero,
                "Request lookup differed from the duplicate response.");
            var secondQuery = await DataAsync(await client.GetAsync("/requests?client_request_id=append-probe"));
            Check(secondQuery.GetRawText() == queried.GetRawText(), "Reading a request deleted or changed it.");
            var read = await DataAsync(await client.PostAsJsonAsync("/file", new { op = "read", path = doc }));
            Check(read.GetProperty("text").GetString() == "最初🙂\n追記", "The write or append result was wrong.");
            var chunkBoundary = new string('a', 4095) + "🙂日本語\r\n\"quoted\"";
            await File.WriteAllTextAsync(Path.Combine(scratch, "text-boundary.txt"), chunkBoundary);
            var boundaryRead = await DataAsync(await client.PostAsJsonAsync("/file", new { op = "read", path = "text-boundary.txt" }));
            Check(boundaryRead.GetProperty("text").GetString() == chunkBoundary, "Streaming JSON split an encoded character or escaped it incorrectly.");
            await File.WriteAllTextAsync(Path.Combine(scratch, "cp932.txt"), "文字コード", Encoding.GetEncoding(932));
            var legacyRead = await DataAsync(await client.PostAsJsonAsync("/file", new { op = "read", path = "cp932.txt", encoding = "shift_jis" }));
            Check(legacyRead.GetProperty("text").GetString() == "文字コード", "Explicit CP932 text decoding failed.");
            var listing = await DataAsync(await client.PostAsJsonAsync("/file", new { op = "list", path = "." }));
            Check(listing.GetProperty("entries").EnumerateArray().Any(item => item.GetProperty("name").GetString() == doc),
                "The Japanese file name did not appear in the list.");
            var info = await DataAsync(await client.PostAsJsonAsync("/file", new { op = "info", path = doc }));
            Check(!info.GetProperty("is_directory").GetBoolean() && info.GetProperty("size").GetInt32() > 0,
                "File metadata was incorrect.");

            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "mkdir", path = "root\\nested" }));
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "copy", path = doc, destination = "root\\nested\\copy.txt" }));
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "move", path = "root\\nested\\copy.txt", destination = "root\\nested\\moved.txt" }));
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "copy", path = "root", destination = "root-copy" }));
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "move", path = "root-copy", destination = "root-moved" }));
            Check(File.Exists(Path.Combine(scratch, "root-moved", "nested", "moved.txt")), "Directory copy or move lost a file.");
            await ErrorAsync(await client.PostAsJsonAsync("/file", new { op = "delete", path = "root-moved" }), "invalid_request");
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "delete", path = "root-moved", recursive = true }));
            Check(!Directory.Exists(Path.Combine(scratch, "root-moved")), "Recursive delete did not remove the directory.");
            await DataAsync(await client.PostAsJsonAsync("/file", new { op = "delete", path = "root\\nested\\moved.txt" }));
            await ErrorAsync(await client.PostAsJsonAsync("/file", new { op = "info", path = "root\\nested\\moved.txt" }), "not_found");
            await VerifyExclusionsAsync(client, scratch, protectedFolder);
            Console.WriteLine("PASS file operations: Japanese name, text, duplicate ID, folder and exclusion behavior");

            var upload = new byte[] { 0, 1, 2, 128, 255 };
            using (var content = new ByteArrayContent(upload))
            {
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                await DataAsync(await client.PostAsync(UploadUrl("binary.bin"), content));
            }
            using (var download = await client.GetAsync(DownloadUrl("binary.bin")))
            {
                Check(download.Content.Headers.ContentLength == upload.Length, "Binary length header was wrong.");
                Check((await download.Content.ReadAsByteArrayAsync()).SequenceEqual(upload), "Binary download differed.");
            }

            using (var exclusive = new FileStream(Path.Combine(scratch, "binary.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
                await ErrorAsync(await client.GetAsync(DownloadUrl("binary.bin")), "busy");

            await VerifyInterruptedUploadsAsync(client, scratch, upload, settings.FileTransferConcurrency);
            await VerifyIncompleteDownloadAsync(client, endFixture);
            if (largeTransfer)
                await VerifyLargeTransferAsync(client, scratch, settings.FileTransferBytes);
            Console.WriteLine("PASS transfers: interrupted download length, interrupted overwrite, concurrency limit, and sharing conflict");
        }
        finally
        {
            await app.StopAsync();
        }
    }

    private static async Task VerifyPartialAppendAsync()
    {
        using var stream = new PartialAppend();
        stream.WriteByte(0x13);
        try
        {
            await WinConFileSystem.AppendAsync(stream, [1, 2, 3, 4, 5], default);
        }
        catch (FileApiError failure) when (failure.Code == "internal")
        {
            var reply = JsonSerializer.SerializeToElement(failure.DataPayload);
            Check(reply.GetProperty("BytesWritten").GetInt32() == 3 && reply.GetProperty("BytesWrittenExact").GetBoolean(),
                "The partial append did not report the bytes it wrote.");
            Check(stream.ToArray().SequenceEqual(new byte[] { 0x13, 1, 2, 3 }), "The partial append did not preserve the stored prefix.");
            Console.WriteLine("PASS simulated partial append byte count");
            return;
        }
        throw new InvalidOperationException("The interrupted append was reported as a success.");
    }

    private static async Task VerifyIdleTimeoutAsync()
    {
        var reader = new IdleStream();
        using var output = new MemoryStream();
        try
        {
            await new FileTransfer(TimeSpan.FromMilliseconds(75)).CopyExactlyAsync(reader, output, 1, default);
        }
        catch (FileApiError failure) when (failure.Code == "timeout")
        {
            Console.WriteLine("PASS simulated idle transfer timeout");
            return;
        }
        throw new InvalidOperationException("An idle transfer was reported as a success.");
    }

    private static async Task VerifyIncompleteDownloadAsync(HttpClient client, TaskCompletionSource endFixture)
    {
        using var response = await client.GetAsync("/test-incomplete-download", HttpCompletionOption.ResponseHeadersRead);
        Check(response.Content.Headers.ContentLength == 10, "The download fixture did not declare its length.");
        await using var stream = await response.Content.ReadAsStreamAsync();
        var received = new byte[10];
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var count = await stream.ReadAsync(received, deadline.Token);
        endFixture.TrySetResult();
        try
        {
            while (count < received.Length)
            {
                var read = await stream.ReadAsync(received.AsMemory(count), deadline.Token);
                if (read == 0)
                    break;
                count += read;
            }
        }
        catch (IOException)
        {
            // The client reports early transport termination after the first byte.
        }
        Check(count == 1, "The fixture did not produce an incomplete binary response.");
    }

    private static async Task VerifyExclusionsAsync(HttpClient client, string scratch, string protectedFolder)
    {
        var protectedFile = Path.Combine(protectedFolder, "fixture.txt");
        await File.WriteAllTextAsync(protectedFile, "original");
        await ErrorAsync(await client.PostAsJsonAsync("/file",
            new { op = "write", path = protectedFile, text = "replacement" }), "forbidden");
        await DataAsync(await client.PostAsJsonAsync("/file", new { op = "read", path = protectedFile }));
        var folder = Directory.CreateDirectory(Path.Combine(scratch, "tree")).FullName;
        var junction = Path.Combine(folder, "linked");
        await CreateJunctionAsync(junction, protectedFolder);
        await ErrorAsync(await client.PostAsJsonAsync("/file",
            new { op = "write", path = Path.Combine(junction, "fixture.txt"), text = "replacement" }), "forbidden");
        await ErrorAsync(await client.PostAsJsonAsync("/file",
            new { op = "copy", path = folder, destination = "copied-tree" }), "forbidden");
        await ErrorAsync(await client.PostAsJsonAsync("/file",
            new { op = "delete", path = folder, recursive = true }), "forbidden");
        Check(await File.ReadAllTextAsync(protectedFile) == "original", "The excluded target changed.");
        Directory.Delete(junction);

        var regularTarget = Directory.CreateDirectory(Path.Combine(scratch, "regular-target")).FullName;
        var marker = Path.Combine(regularTarget, "marker.txt");
        await File.WriteAllTextAsync(marker, "preserve this target");
        await CreateJunctionAsync(junction, regularTarget);
        var movedLink = Path.Combine(folder, "moved-link");
        await DataAsync(await client.PostAsJsonAsync("/file", new { op = "move", path = junction, destination = movedLink }));
        Check(!Directory.Exists(junction) && new DirectoryInfo(movedLink).LinkTarget is not null && File.Exists(marker),
            "Moving a junction changed its target.");
        await DataAsync(await client.PostAsJsonAsync("/file", new { op = "delete", path = movedLink, recursive = true }));
        Check(!Directory.Exists(movedLink) && await File.ReadAllTextAsync(marker) == "preserve this target",
            "Deleting a junction changed its target.");
    }

    private static async Task CreateJunctionAsync(string junction, string target)
    {
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            $"/d /c mklink /J \"{junction}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the junction fixture.");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(process.ExitCode == 0, "Could not create the NTFS junction fixture.");
    }

    private static async Task VerifyInterruptedUploadsAsync(HttpClient client, string scratch, byte[] original, int limit)
    {
        var connections = new List<TcpClient>();
        try
        {
            for (var index = 0; index < limit; index++)
            {
                var socket = new TcpClient();
                connections.Add(socket);
                await socket.ConnectAsync(IPAddress.Loopback, client.BaseAddress!.Port);
                var url = index == 0 ? UploadUrl("binary.bin") + "&client_request_id=interrupted-upload"
                    : UploadUrl($"holding-{index}.bin");
                var header = Encoding.ASCII.GetBytes(
                    $"POST {url} HTTP/1.1\r\nHost: win\r\nContent-Type: application/octet-stream\r\nContent-Length: 10\r\n\r\nx");
                await socket.GetStream().WriteAsync(header);
            }
            await WaitUntilAsync(() => Directory.GetFiles(scratch, ".wincon-*.tmp").Length == limit);
            var running = await DataAsync(await client.GetAsync("/requests?client_request_id=interrupted-upload"));
            Check(running.GetProperty("state").GetString() == "running", "The active upload record was missing.");
            using var content = new ByteArrayContent(original);
            content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
            await ErrorAsync(await client.PostAsync(UploadUrl("excess.bin"), content), "busy");
        }
        finally
        {
            foreach (var connection in connections)
                connection.Dispose();
        }
        await WaitUntilAsync(() => Directory.GetFiles(scratch, ".wincon-*.tmp").Length == 0);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
        {
            while (true)
            {
                var record = await DataAsync(await client.GetAsync("/requests?client_request_id=interrupted-upload", deadline.Token));
                if (record.GetProperty("state").GetString() == "failed")
                {
                    Check(record.GetProperty("endpoint").GetString() == "/file/upload" &&
                        record.GetProperty("error_code").ValueKind == JsonValueKind.String, "The disconnected upload lacked failure metadata.");
                    break;
                }
                await Task.Delay(40, deadline.Token);
            }
        }
        Check((await File.ReadAllBytesAsync(Path.Combine(scratch, "binary.bin"))).SequenceEqual(original),
            "A truncated upload replaced the destination.");
        Check(!File.Exists(Path.Combine(scratch, "holding-1.bin")), "An incomplete upload created a destination.");
    }

    private static async Task VerifyLargeTransferAsync(HttpClient client, string scratch, long length)
    {
        var source = Path.Combine(scratch, "large-source.bin");
        var uploaded = Path.Combine(scratch, "large-result.bin");
        try
        {
            await using (var stream = File.Create(source))
            {
                stream.SetLength(length);
                stream.Seek(length - 1, SeekOrigin.Begin);
                stream.WriteByte(0x5a);
            }
            using (var request = new HttpRequestMessage(HttpMethod.Post, UploadUrl("large-result.bin")))
            {
                request.Content = new StreamContent(File.OpenRead(source));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentLength = length;
                var result = await DataAsync(await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead));
                Check(result.GetProperty("bytes_written").GetInt64() == length, "The full large upload was not committed.");
            }
            using (var response = await client.GetAsync(DownloadUrl("large-result.bin"), HttpCompletionOption.ResponseHeadersRead))
            {
                Check(response.IsSuccessStatusCode && response.Content.Headers.ContentLength == length, "Large download headers were wrong.");
                await using var download = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[128 * 1024];
                long received = 0;
                byte last = 0;
                int read;
                while ((read = await download.ReadAsync(buffer)) != 0)
                {
                    last = buffer[read - 1];
                    received += read;
                }
                Check(received == length && last == 0x5a, "The large transfer did not reach its declared end.");
            }
            using (var oversized = new FileStream(uploaded, FileMode.Open, FileAccess.Write, FileShare.None))
                oversized.SetLength(length + 1);
            await ErrorAsync(await client.GetAsync(DownloadUrl("large-result.bin")), "internal");
            Console.WriteLine($"PASS streaming upload and download of {length} bytes");
        }
        finally
        {
            File.Delete(source);
            File.Delete(uploaded);
        }
    }

    private static void VerifyHistory(ManualTime clock)
    {
        var history = new MutationHistory(2, TimeSpan.FromMinutes(10), clock);
        var first = history.Begin("one", "/file", "probe-digest");
        Check(history.Find("one")?.State == "received", "The initial record was missing.");
        first.Ticket!.Start();
        Check(history.Begin("one", "/file", "probe-digest").Existing?.State == "running", "Active duplicate was not detected.");
        Check(history.Begin("one", "/file", "another-digest").FingerprintMismatch &&
            history.Begin("one", "/input", "probe-digest").FingerprintMismatch,
            "An ID with a different fingerprint or endpoint was accepted.");
        var second = history.Begin("two", "/file");
        Check(history.Begin("three", "/file") == (null, null, false), "Live entries were evicted.");
        second.Ticket!.Complete(null);
        Check(history.Begin("three", "/file").Ticket is not null, "A completed record was not evicted.");
        Check(history.Find("two") is null, "An evicted entry was returned by lookup.");
        first.Ticket.Complete(null);
        clock.Now = clock.Now.AddMinutes(9);
        Check(history.Find("one")?.State == "done", "A completed record expired too soon.");
        clock.Now = clock.Now.AddMinutes(1);
        Check(history.Find("one") is null, "Lookup returned an expired request.");
        Check(history.Begin("one", "/file").Ticket is not null, "An expired completed record remained.");
        first.Ticket.Complete("internal");
        Check(history.Find("one")?.State == "received", "A retired ticket changed a new record with the same ID.");
    }

    private static async Task VerifyGateAsync(string scratch)
    {
        var gate = new FileOperationGate();
        var file = Path.Combine(scratch, "queued.txt");
        using var first = await gate.EnterAsync([new(file, false, true)], default);
        var second = gate.EnterAsync([new(file, false, true)], default);
        Check(!second.IsCompleted, "File updates were not serialized.");
        Check(await gate.EnterAsync([new(scratch, true, true)], default) is null,
            "The folder update did not return busy.");
        first!.Dispose();
        using var completed = await second.WaitAsync(TimeSpan.FromSeconds(2));
        Check(completed is not null, "The serialized update did not continue.");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(40, deadline.Token);
    }

    private static async Task<JsonElement> DataAsync(HttpResponseMessage response)
    {
        using (response)
        using (var value = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Check(response.IsSuccessStatusCode && value.RootElement.GetProperty("ok").GetBoolean(), value.RootElement.ToString());
            return value.RootElement.GetProperty("data").Clone();
        }
    }

    private static async Task ErrorAsync(HttpResponseMessage response, string code)
    {
        using (response)
        using (var value = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
            Check(!response.IsSuccessStatusCode && value.RootElement.GetProperty("error").GetProperty("code").GetString() == code,
                $"Expected {code}: {value.RootElement}");
    }

    private static string UploadUrl(string path) => "/file/upload?path=" + Uri.EscapeDataString(path);
    private static string DownloadUrl(string path) => "/file/download?path=" + Uri.EscapeDataString(path);

    private static void Check(bool ok, string message)
    {
        if (!ok)
            throw new InvalidOperationException(message);
    }

    private sealed class ManualTime : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class PartialAppend : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Write(buffer.Span[..3]);
            return ValueTask.FromException(new IOException("Simulated partial write."));
        }
    }

    private sealed class IdleStream : MemoryStream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }

    private sealed class EndedDownload(Task end) : MemoryStream
    {
        private bool started;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!started)
            {
                started = true;
                buffer.Span[0] = 5;
                return 1;
            }
            await end.WaitAsync(cancellationToken);
            return 0;
        }
    }
}
