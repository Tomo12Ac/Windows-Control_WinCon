using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WinCon;

internal enum SevenZipState { Missing, Incomplete, Available }

internal sealed record ToolSupport(bool Tailscale, SevenZipState SevenZip, bool SelfExtract)
{
    internal const string TailscalePage = "https://tailscale.com/download/windows";
    internal const string SevenZipPage = "https://www.7-zip.org/download.html";
    internal const string LicensePage = "https://www.7-zip.org/license.txt";
    // Pin the official x64 release and its published WinGet manifest digest as one pair.
    internal const string FileName = "7z2606-x64.exe";
    internal const string Url = "https://github.com/ip7z/7zip/releases/download/26.06/" + FileName;
    private const string Digest = "9B697F65ECC2D9B0152F5EE96D72DDE522A7827690349D9307935DACF40F42EC";

    internal bool CanDownload => SevenZip == SevenZipState.Missing &&
        RuntimeInformation.OSArchitecture == Architecture.X64;

    internal static ToolSupport Inspect(V2Settings settings)
    {
        bool tailscale = File.Exists(TailscaleBinding.ClientPath);
        try
        {
            var folder = Path.GetDirectoryName(ArchiveOptions.Find(settings))!;
            var state = File.Exists(Path.Combine(folder, "7z.dll")) ? SevenZipState.Available : SevenZipState.Incomplete;
            return new(tailscale, state, File.Exists(Path.Combine(folder, "7z.sfx")));
        }
        catch (FileApiError e) when (e.Code == "not_supported")
        {
            bool configured = settings.SevenZipPath != null || ArchiveOptions.Candidates(settings).Any(File.Exists);
            return new(tailscale, configured ? SevenZipState.Incomplete : SevenZipState.Missing, false);
        }
    }

    internal static async Task<bool> DownloadAsync(string directory, HttpClient client, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        var destination = Path.Combine(directory, FileName);
        if (File.Exists(destination))
        {
            await VerifyAsync(destination, Digest, token);
            return false;
        }
        using var response = await client.GetAsync(Url, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        await SaveAsync(stream, destination, Digest, token);
        return true;
    }

    private static async Task VerifyAsync(string path, string expected, CancellationToken token)
    {
        await using var input = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(input, token);
        if (Convert.ToHexString(hash) != expected)
            throw new InvalidDataException("The file does not match the published release.");
    }

    internal static async Task SaveAsync(Stream source, string destination, string expected, CancellationToken token)
    {
        var part = destination + "." + Guid.NewGuid().ToString("N") + ".part";
        var output = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous);
        try
        {
            await using (output)
                await source.CopyToAsync(output, token);
            await VerifyAsync(part, expected, token);
            token.ThrowIfCancellationRequested();
            File.Move(part, destination, overwrite: false);
        }
        finally { File.Delete(part); }
    }
}
