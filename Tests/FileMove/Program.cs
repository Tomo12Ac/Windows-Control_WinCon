using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Principal;
using System.Text.Json;
using WinCon;

if (args.Length != 2)
    throw new ArgumentException("Supply the WinCon Windows directory and a new authorized second-volume fixture directory.");

var installation = Path.GetFullPath(args[0]);
var sourceRoot = Path.Combine(installation, "Work", "Tests", $"FileMove-{Guid.NewGuid():N}");
var otherVolume = Path.GetFullPath(args[1]);
var config = Directory.CreateDirectory(Path.Combine(sourceRoot, "Config")).FullName;
var work = Directory.CreateDirectory(Path.Combine(sourceRoot, "Work")).FullName;
File.Copy(Path.Combine(installation, "Config", "WinCon.example.json"), Path.Combine(config, "WinCon.example.json"));
Require(!File.Exists(otherVolume) && !Directory.Exists(otherVolume) &&
    FilePath.AreDifferentVolumes(work, Path.GetDirectoryName(otherVolume)),
    "The destination must be a new fixture directory on another volume.");

var settings = WinConSettings.Load(sourceRoot);
var history = new MutationHistory(settings.RequestCountLimit, TimeSpan.FromSeconds(settings.RequestRetentionSeconds), TimeProvider.System);
var endpoints = new FileEndpoints(sourceRoot, settings, history);
var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
builder.Configuration.Sources.Clear();
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
await using var app = builder.Build();
endpoints.Map(app);
await app.StartAsync();
using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

using var identity = WindowsIdentity.GetCurrent();
var sid = "*" + (identity.User?.Value ?? throw new InvalidOperationException("The current account has no SID."));
var aclDirectory = Directory.CreateDirectory(Path.Combine(work, "delete-denied")).FullName;
var normalSource = Path.Combine(work, "normal.txt");
var normalDestination = Path.Combine(otherVolume, "normal.txt");
var deniedSource = Path.Combine(aclDirectory, "denied.txt");
var deniedDestination = Path.Combine(otherVolume, "denied.txt");
var busySource = Path.Combine(work, "busy.txt");
var busyDestination = Path.Combine(otherVolume, "busy.txt");
var sameVolumeDestination = Path.Combine(work, "renamed.txt");
var incomplete = Path.Combine(otherVolume, "incomplete.txt");
const string payload = "WinCon move fixture";

try
{
    Directory.CreateDirectory(otherVolume);
    await File.WriteAllTextAsync(normalSource, payload);
    _ = await MoveAsync(normalSource, normalDestination, HttpStatusCode.OK);
    Require(!File.Exists(normalSource) && await File.ReadAllTextAsync(normalDestination) == payload,
        "The normal cross-volume move did not preserve contents and remove the source.");
    Console.WriteLine("PASS cross-volume move");

    await File.WriteAllTextAsync(deniedSource, payload);
    await ChangeAclAsync(deniedSource, "/deny", sid + ":(DE)");
    // Remove the parent's alternative permission to delete its child.
    await ChangeAclAsync(aclDirectory, "/deny", sid + ":(DC)");
    var denied = await MoveAsync(deniedSource, deniedDestination, HttpStatusCode.InternalServerError);
    var details = denied.GetProperty("data");
    Require(!denied.GetProperty("ok").GetBoolean() && denied.GetProperty("error").GetProperty("code").GetString() == "internal" &&
        denied.GetProperty("error").GetProperty("message").GetString() ==
            "The copy succeeded, but deleting the source failed." &&
        details.GetProperty("path").GetString() == deniedSource &&
        details.GetProperty("destination").GetString() == deniedDestination &&
        details.GetProperty("copied").GetBoolean() && !details.GetProperty("source_deleted").GetBoolean(),
        "The delete-denied response did not distinguish copy success from source deletion failure.");
    Require(await File.ReadAllTextAsync(deniedSource) == payload && await File.ReadAllTextAsync(deniedDestination) == payload,
        "A delete-denied move lost either copy.");
    Console.WriteLine("PASS delete-denied cross-volume move, both copies retained");

    await File.WriteAllTextAsync(busySource, payload);
    using (File.Open(busySource, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        await RequireBusyAsync(busySource, busyDestination);
        await RequireBusyAsync(busySource, sameVolumeDestination);
    }
    _ = await MoveAsync(busySource, sameVolumeDestination, HttpStatusCode.OK);
    Require(!File.Exists(busySource) && await File.ReadAllTextAsync(sameVolumeDestination) == payload,
        "A normal same-volume rename failed.");
    Console.WriteLine("PASS busy moves on both volume paths and same-volume rename");

    try
    {
        await FileTransfer.WriteAtomicallyAsync(incomplete, 2, async stream =>
        {
            await stream.WriteAsync(new byte[] { 1 });
            throw new IOException("Simulated failure after a partial copy.");
        }, default, overwrite: false);
        throw new InvalidOperationException("Expected a copy failure.");
    }
    catch (IOException)
    {
        Require(!File.Exists(incomplete) && !Directory.EnumerateFiles(otherVolume, ".wincon-*.tmp").Any(),
            "The partial copy left a destination or a staged file.");
    }
    Console.WriteLine("PASS partial copy cleanup");
}
finally
{
    if (File.Exists(deniedSource))
        await ChangeAclAsync(deniedSource, "/remove:d", sid);
    await ChangeAclAsync(aclDirectory, "/remove:d", sid);
    foreach (var path in new[] { normalSource, normalDestination, deniedSource, deniedDestination, busySource,
        busyDestination, sameVolumeDestination, incomplete })
        File.Delete(path);
    Directory.Delete(aclDirectory);
    if (Directory.Exists(otherVolume))
        Directory.Delete(otherVolume);
    await app.StopAsync();
}

async Task<JsonElement> MoveAsync(string source, string destination, HttpStatusCode status)
{
    using var reply = await client.PostAsJsonAsync("/file", new { op = "move", path = source, destination });
    var text = await reply.Content.ReadAsStringAsync();
    Require(reply.StatusCode == status, $"Expected HTTP {(int)status}, received {(int)reply.StatusCode}: {text}");
    using var body = JsonDocument.Parse(text);
    return body.RootElement.Clone();
}

async Task RequireBusyAsync(string source, string destination)
{
    var busy = await MoveAsync(source, destination, HttpStatusCode.Conflict);
    Require(busy.GetProperty("error").GetProperty("code").GetString() == "busy" &&
        File.Exists(source) && !File.Exists(destination), "A sharing conflict did not return busy before copying.");
}

static async Task ChangeAclAsync(string path, string operation, string rule)
{
    var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "icacls.exe"))
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    start.ArgumentList.Add(path);
    start.ArgumentList.Add(operation);
    start.ArgumentList.Add(rule);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("icacls could not start.");
    await process.WaitForExitAsync();
    Require(process.ExitCode == 0, $"icacls {operation} failed with exit code {process.ExitCode}.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
