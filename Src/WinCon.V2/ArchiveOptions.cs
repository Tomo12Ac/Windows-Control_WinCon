using Microsoft.Win32;
using System.Diagnostics;
using static WinCon.FileCall;

namespace WinCon;

internal sealed record ArchiveOptions(string Exe, string? Format, string Conflict, string? Password,
    string[] Switches, bool Absolute, bool Shared, string? Verification, long? EstimatedMemoryBytes, bool Test = false,
    string? SfxModule = null)
{
    public static ArchiveOptions Parse(FileCall r, V2Settings settings)
    {
        string? format = r.Text("format"), password = r.Text("password", true);
        bool prompt = r.Flag("password_prompt");
        bool protectedArchive = password != null || prompt;
        string conflict = r.Text("conflict") ?? "error";
        if (conflict is not ("error" or "overwrite" or "update") ||
            format is not (null or "7z" or "zip" or "tar" or "wim") ||
            prompt && password != null || protectedArchive && format is "tar" or "wim" ||
            password != null && (password.Length == 0 || password.Contains('\0')))
            throw Invalid();
        if (r.Op == "extract")
            return new(Find(settings), format, conflict, password, [], false, false, null, null);

        string encryption = r.Text("encryption") ?? "none", mode = r.Text("path_mode") ?? "relative";
        bool encryptNames = r.Flag("encrypt_names"), shared = r.Flag("include_shared");
        string? verify = r.Flag("delete_source") ? r.Text("delete_verification") ?? "sample" : null;
        if (format == null || mode is not ("relative" or "absolute") ||
            encryption is not ("none" or "aes256") || protectedArchive != (encryption == "aes256") ||
            encryptNames && (format != "7z" || !protectedArchive) ||
            (verify == null && r.Has("delete_verification")) || verify is not (null or "sample" or "full" or "skip"))
            throw Invalid();
        bool selfExtract = r.Flag("self_extract");
        if (selfExtract && format != "7z") throw Invalid("Self-extraction requires 7z format.");

        var args = new List<string> { "-t" + format };
        int level = (int)r.Long("level", -1, 0, 9);
        string? method = r.Text("method");
        if (level is 2 or 4 or 6 or 8 || method == "copy" && level > 0 ||
            level == 0 && method is not (null or "copy")) throw Invalid();
        bool store = level == 0 || method == "copy" || format is "tar" or "wim";
        if (format is "tar" or "wim")
        {
            if (level > 0 || method is not (null or "copy")) throw Invalid();
        }
        else
        {
            if (level >= 0 || store) args.Add("-mx=" + (store ? 0 : level));
            if (format == "7z")
            {
                if (method is not (null or "copy" or "lzma" or "lzma2")) throw Invalid();
                if (!store && method != null) args.Add("-m0=" + method);
                if (encryptNames) args.Add("-mhe=on");
            }
            else
            {
                if (method is not (null or "copy" or "deflate")) throw Invalid();
                if (method == "deflate") args.Add("-mm=Deflate");
                if (protectedArchive) args.Add("-mem=AES256");
            }
        }
        long dict = r.Long("dictionary_bytes", 0, 4096, 1536L << 20);
        long word = r.Long("word_size", 0, 3, format == "zip" ? 258 : 273);
        long solid = r.Long("solid_block_bytes", -1, 0);
        long threads = r.Long("threads", 0, 1, method == "lzma" ? 2 : 64);
        if ((dict > 0 || solid >= 0) && format != "7z" || store && (dict > 0 || word > 0 || threads > 0 || solid >= 0))
            throw Invalid();
        if (dict > 0) args.Add($"-md={dict}b");
        if (word > 0) args.Add($"-mfb={word}");
        if (solid >= 0) args.Add(solid == 0 ? "-ms=off" : $"-ms={solid}b");
        if (threads > 0) args.Add($"-mmt={threads}");
        if (mode == "absolute") args.Add("-spf");
        if (shared) args.Add("-ssw");
        long? estimated = store ? 32L << 20 :
            format == "zip" ? (32L << 20) + (threads > 0 ? threads : Environment.ProcessorCount) * (8L << 20) :
            dict > 0 && threads > 0 ? (32L << 20) + threads * (12 * dict + (8L << 20)) : null;
        if (r.Has("memory_limit_bytes") && (estimated == null || r.Long("memory_limit_bytes") < estimated))
            throw Invalid("Estimated memory exceeds the limit or is unknown.");
        bool test = r.Flag("archive_test");
        string exe = Find(settings);
        string? module = null;
        if (selfExtract)
        {
            module = Path.Combine(Path.GetDirectoryName(exe)!, "7z.sfx");
            if (!File.Exists(module))
                throw new FileApiError("not_supported", "Install the standard 7z.sfx beside 7z.exe.");
            args.Add("-sfx" + module);
        }
        return new(exe, format, conflict, password, [..args], mode == "absolute", shared, verify, estimated, test, module);
    }

    internal static IEnumerable<string> Candidates(V2Settings settings)
    {
        if (settings.SevenZipPath is string path)
        {
            yield return path;
            yield break;
        }
        foreach (var folder in new[] { Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
            yield return Path.Combine(Environment.GetFolderPath(folder), "7-Zip", "7z.exe");
        foreach (string key in new[] { "Path64", "Path" })
            if (Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\7-Zip", key, null) is string dir)
                yield return Path.Combine(dir, "7z.exe");
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            if (Path.IsPathFullyQualified(dir)) yield return Path.Combine(dir, "7z.exe");
    }

    internal static string Find(V2Settings settings)
    {
        string? detected = null;
        foreach (var candidate in Candidates(settings))
        {
            if (!Path.IsPathFullyQualified(candidate) || !File.Exists(candidate)) continue;
            var version = FileVersionInfo.GetVersionInfo(candidate);
            int major = version.FileMajorPart, minor = version.FileMinorPart;
            if (major > 15 || major == 15 && minor >= 12) return candidate;
            if (major > 0) detected ??= $"{major}.{minor:00}";
        }
        throw new FileApiError("not_supported", "Install 7-Zip or check seven_zip_path.",
            new { RequiredVersion = "15.12", DetectedVersion = detected });
    }
}
