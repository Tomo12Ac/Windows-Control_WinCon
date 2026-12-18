using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using static WinCon.WindowApi;

namespace WinCon;

// Stage 6 execution: app launch (legacy, executable, shortcut, uri, file,
// folder, aumid), launch_or_focus and explicit force_close. Responses follow
// Docs/V2段階6仕様.md section C: acceptance, launch confirmation, reuse and
// focus are separate facts, and unknown observations stay null.
internal sealed partial class AppOperations
{
    private readonly object pendingGate = new();
    private readonly Dictionary<string, DateTimeOffset> pendingLaunches = new(StringComparer.Ordinal);

    private async Task<IResult> LaunchOrForceAsync(AppRequest r, CancellationToken cancel)
    {
        if (r.Op == "force_close") return ForceClose(r);
        if (r.Op == "launch_or_focus") return await LaunchOrFocusAsync(r, cancel);
        return await LaunchAsync(r, cancel);
    }

    // ---- launch -----------------------------------------------------------

    private async Task<IResult> LaunchAsync(AppRequest r, CancellationToken cancel)
    {
        string target = r.Target!;
        switch (r.Kind)
        {
            case null:
            {
                var started = StartExecutable(ResolveExecutable(target), r.Args, ResolveCwd(r.Cwd));
                var identified = await IdentifyAsync(started, cancel);
                return ApiReply.Success(AppOutcome.Legacy(identified?.ProcessId, r.ClientRequestId));
            }
            case "executable":
            {
                string path = ResolveExecutable(target);
                var outcome = await LaunchExecutableOutcomeAsync(r, path, r.Args, ResolveCwd(r.Cwd), cancel);
                return ApiReply.Success(outcome);
            }
            case "shortcut":
            {
                if (!File.Exists(target)) throw AppFailure.Missing();
                var shortcut = ResolveShortcut(target);
                int? pid = ShellOpen(target);
                var identified = pid is { } id && shortcut?.TargetPath is { } exe &&
                    SamePath(catalog.IdentityOf(id).ImagePath, exe)
                    ? await IdentifyAsync(new StartedProcess(id, null, exe), cancel) : null;
                bool confirmed = identified != null;
                if (!confirmed && shortcut?.TargetPath is { } known)
                    RecordPending(ExecutableKey(known));
                return ApiReply.Success(AppOutcome.AcceptedLaunch(r.ClientRequestId, confirmed,
                    confirmed ? false : null, identified, SingleVisibleWindow(identified)));
            }
            case "uri":
            {
                // ShellExecuteEx reports success even for an unregistered
                // scheme, so confirm the association exists first.
                string scheme = target[..target.IndexOf(':')];
                using var key = Registry.ClassesRoot.OpenSubKey(scheme);
                if (key?.GetValue("URL Protocol") is null) throw AppFailure.Missing();
                ShellOpen(target);
                return ApiReply.Success(AppOutcome.AcceptedLaunch(r.ClientRequestId, false, null));
            }
            case "file":
            {
                if (Directory.Exists(target)) throw AppFailure.Invalid();
                if (!File.Exists(target)) throw AppFailure.Missing();
                ShellOpen(target);
                return ApiReply.Success(AppOutcome.AcceptedLaunch(r.ClientRequestId, false, null));
            }
            case "folder":
            {
                if (File.Exists(target)) throw AppFailure.Invalid();
                if (!Directory.Exists(target)) throw AppFailure.Missing();
                ShellOpen(target);
                return ApiReply.Success(AppOutcome.AcceptedLaunch(r.ClientRequestId, false, null));
            }
            case "aumid":
            {
                var outcome = await LaunchAumidOutcomeAsync(r, target, cancel);
                return ApiReply.Success(outcome);
            }
            default:
                throw AppFailure.Invalid();
        }
    }

    private async Task<AppOutcome> LaunchExecutableOutcomeAsync(AppRequest r, string path,
        string[]? args, string cwd, CancellationToken cancel)
    {
        var started = StartExecutable(path, args, cwd);
        var identified = await IdentifyAsync(started, cancel);
        bool confirmed = identified != null;
        if (confirmed) ClearPending(ExecutableKey(path));
        else RecordPending(ExecutableKey(path));
        return AppOutcome.AcceptedLaunch(r.ClientRequestId, confirmed,
            started.Pid is null ? true : confirmed ? false : null,
            identified, SingleVisibleWindow(identified));
    }

    private async Task<AppOutcome> LaunchAumidOutcomeAsync(AppRequest r, string aumid,
        CancellationToken cancel)
    {
        var before = MatchExisting(null, aumid).Matches.Select(m => m.Process.ProcessId).ToHashSet();
        int pid = ActivateAumid(aumid);
        AppInfo? identified = null;
        if (pid > 0 && string.Equals(catalog.IdentityOf(pid).Aumid, aumid, StringComparison.OrdinalIgnoreCase))
            identified = await IdentifyAsync(new StartedProcess(pid, null, null), cancel);
        bool confirmed = identified != null;
        if (confirmed) ClearPending(AumidKey(aumid));
        else RecordPending(AumidKey(aumid));
        return AppOutcome.AcceptedLaunch(r.ClientRequestId, confirmed,
            confirmed ? before.Contains(pid) : null, identified, SingleVisibleWindow(identified));
    }

    // ---- launch_or_focus ----------------------------------------------------

    private async Task<IResult> LaunchOrFocusAsync(AppRequest r, CancellationToken cancel)
    {
        string target = r.Target!;
        string key;
        (List<AppObservation> Matches, List<AppInfo> Ambiguous) found;
        Func<Task<AppOutcome>> launch;
        switch (r.Kind)
        {
            case "executable":
            {
                string path = ResolveExecutable(target);
                key = ExecutableKey(path);
                found = MatchExisting(path, null);
                launch = () => LaunchExecutableOutcomeAsync(r, path, r.Args, ResolveCwd(r.Cwd), cancel);
                break;
            }
            case "shortcut":
            {
                if (!File.Exists(target)) throw AppFailure.Missing();
                var shortcut = ResolveShortcut(target);
                if (shortcut?.TargetPath is not { } exe || !File.Exists(exe) ||
                    Path.GetExtension(exe).ToLowerInvariant() is not (".exe" or ".com" or ".bat" or ".cmd"))
                    throw new AppFailure("not_supported", "Shortcut target cannot be identified.");
                key = ExecutableKey(exe);
                found = MatchExisting(exe, null);
                string cwd = shortcut.WorkingDirectory is { } dir && Directory.Exists(dir)
                    ? dir : ResolveCwd(null);
                launch = () => LaunchExecutableOutcomeAsync(r, exe, shortcut.Args, cwd, cancel);
                break;
            }
            case "aumid":
            {
                key = AumidKey(target);
                found = MatchExisting(null, target);
                launch = () => LaunchAumidOutcomeAsync(r, target, cancel);
                break;
            }
            default:
                throw AppFailure.Invalid();
        }

        if (found.Ambiguous.Count > 0)
            throw new AppFailure("invalid_request", "Multiple applications match.",
                new { Candidates = found.Matches.Select(m => m.Process).Concat(found.Ambiguous).ToArray() });

        if (found.Matches.Count > 0)
        {
            // Already running: focus it or report why not. Never launch a second copy.
            var selected = ExistingApp.Select(found.Matches, TopToBottom(found.Matches),
                lookupComplete: true, pendingAge: null, settings)
                ?? throw AppFailure.Missing();
            return ApiReply.Success(await FocusExistingAsync(r, selected.App, selected.Window, cancel));
        }

        // Not running. A recent unconfirmed launch of the same app blocks a
        // duplicate until it can be identified or the wait limit passes.
        ExistingApp.Select([], [], lookupComplete: true, PendingAge(key), settings);
        return ApiReply.Success(await launch());
    }

    private async Task<AppOutcome> FocusExistingAsync(AppRequest r, AppInfo app, AppWindow window,
        CancellationToken cancel)
    {
        if (!screen.Wait(0)) throw new AppFailure("busy", "Another desktop operation is active.");
        try
        {
            var focus = new AppRequest("focus", app.ProcessId, app.StartedAt, null, null,
                window.WindowId, null, null, null, null, null, 0, null);
            await Change(focus, app, window, cancel);
        }
        finally { screen.Release(); }

        var fresh = catalog.Snapshot(app.ProcessId, null, unrestricted: true).SingleOrDefault();
        var current = fresh?.Windows.SingleOrDefault(w => w.WindowId == window.WindowId);
        if (fresh is null || current is null || !current.IsForeground || current.IsMinimized)
            throw AppOutcome.FocusRefused();
        return AppOutcome.ConfirmedFocus(r.ClientRequestId, fresh, current);
    }

    private (List<AppObservation> Matches, List<AppInfo> Ambiguous) MatchExisting(
        string? executablePath, string? aumid)
    {
        var matches = new List<AppObservation>();
        var ambiguous = new List<AppInfo>();
        string identity = executablePath ?? aumid!;
        string? baseName = executablePath is null
            ? null : Path.GetFileNameWithoutExtension(executablePath);
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == Environment.ProcessId) continue;
                var (info, imagePath, processAumid) = catalog.IdentityOf(process.Id);
                if (info is null) continue;
                bool match = executablePath != null
                    ? SamePath(imagePath, executablePath)
                    : string.Equals(processAumid, aumid, StringComparison.OrdinalIgnoreCase);
                if (match)
                {
                    var withWindows = catalog.Snapshot(process.Id, null, unrestricted: true).SingleOrDefault() ?? info;
                    matches.Add(new AppObservation(identity, withWindows));
                }
                else if (executablePath != null && imagePath is null &&
                    string.Equals(info.ProcessName, baseName, StringComparison.OrdinalIgnoreCase))
                {
                    ambiguous.Add(info);
                }
            }
        }
        return (matches, ambiguous);
    }

    private static List<string> TopToBottom(List<AppObservation> matches)
    {
        var handles = new List<nint>();
        EnumWindows((hwnd, _) => { handles.Add(hwnd); return true; }, 0);
        var order = handles.Select((handle, index) => (handle, index))
            .ToDictionary(p => p.handle, p => p.index);
        return matches.SelectMany(m => m.Process.Windows)
            .OrderBy(w => order.GetValueOrDefault(w.Handle, int.MaxValue))
            .Select(w => w.WindowId).ToList();
    }

    // ---- force_close --------------------------------------------------------

    private IResult ForceClose(AppRequest r)
    {
        int pid = r.ProcessId!.Value;
        if (pid == Environment.ProcessId) throw AppFailure.Denied();
        // PROCESS_TERMINATE | SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        using var handle = OpenProcess(0x00100001 | 0x1000, false, pid);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            throw error switch
            {
                87 => AppFailure.Missing(),
                5 => AppFailure.Denied(),
                _ => new AppFailure("internal", "Process could not be opened.")
            };
        }
        string? started = WindowCatalog.StartedAtOf(handle);
        if (started is null) throw AppFailure.Denied();
        if (started != r.StartedAt) throw AppFailure.Missing();
        if (WindowCatalog.Exited(handle)) throw AppFailure.Missing();
        string? name = ProcessSampling.ImageName(handle);
        if (name is null || WindowCatalog.IsProtectedName(name)) throw AppFailure.Denied();
        if (!TerminateProcess(handle, 1))
        {
            int error = Marshal.GetLastWin32Error();
            throw error switch
            {
                87 => AppFailure.Missing(),
                5 => AppFailure.Denied(),
                _ => new AppFailure("internal", "Process could not be terminated.")
            };
        }
        bool? exited = WaitForSingleObject(handle, 2000) switch
        {
            0 => true,
            258 => false,
            _ => null
        };
        return ApiReply.Success(new AppCloseOutcome(true, exited));
    }

    // ---- process starting ---------------------------------------------------

    private sealed record StartedProcess(int? Pid, string? StartedAt, string? Path);

    private StartedProcess StartExecutable(string path, string[]? args, string cwd)
    {
        bool script = Path.GetExtension(path).ToLowerInvariant() is ".bat" or ".cmd";
        var startInfo = new ProcessStartInfo
        {
            FileName = path,
            WorkingDirectory = cwd,
            UseShellExecute = script,
        };
        foreach (string arg in args ?? []) startInfo.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(startInfo);
            if (process is null) return new StartedProcess(null, null, path);
            string? started = null;
            try
            {
                started = process.StartTime.ToUniversalTime()
                    .ToString(AppRequest.Timestamp, CultureInfo.InvariantCulture);
            }
            catch (InvalidOperationException) { }
            return new StartedProcess(process.Id, started, path);
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 740 or 1223)
        {
            throw new AppFailure("not_supported", "The application requires elevation.");
        }
        catch (Win32Exception e) when (e.NativeErrorCode is 2 or 3)
        {
            throw AppFailure.Missing();
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 5)
        {
            throw AppFailure.Denied();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            throw new AppFailure("internal", "Application launch failed.");
        }
    }

    // Brief identification poll only: display completion stays with wait_ready.
    private async Task<AppInfo?> IdentifyAsync(StartedProcess started, CancellationToken cancel)
    {
        if (started.Pid is not { } pid) return null;
        AppInfo? info = null;
        for (int attempt = 0; attempt < 7; attempt++)
        {
            try { info = catalog.Snapshot(pid, null, unrestricted: true).SingleOrDefault(); }
            catch (AppFailure e) when (e.Code == "internal") { info = null; }
            info ??= catalog.InspectProcess(pid);
            if (info != null && info.Windows.Any(w => w.IsVisible)) break;
            if (attempt == 6) break;
            await Task.Delay(50, cancel);
        }
        if (info != null)
            return info.StartedAt != null ? info : info with { StartedAt = started.StartedAt };
        // Started and already exited: the launch is still confirmed.
        return started.StartedAt is null ? null
            : new AppInfo(pid,
                started.Path is null ? null : Path.GetFileNameWithoutExtension(started.Path),
                started.StartedAt, false, []);
    }

    private static string? SingleVisibleWindow(AppInfo? info)
    {
        var visible = info?.Windows.Where(w => w.IsVisible).ToArray() ?? [];
        return visible.Length == 1 ? visible[0].WindowId : null;
    }

    private string ResolveCwd(string? cwd)
    {
        if (cwd != null)
        {
            if (!Directory.Exists(cwd)) throw AppFailure.Missing();
            return Path.GetFullPath(cwd);
        }
        return defaultCwd is { } fallback && Directory.Exists(fallback)
            ? fallback : Environment.CurrentDirectory;
    }

    private static string ResolveExecutable(string target)
    {
        if (Path.IsPathFullyQualified(target))
        {
            if (!File.Exists(target)) throw AppFailure.Missing();
            return Path.GetFullPath(target);
        }
        var candidates = new List<string> { target };
        if (!Path.HasExtension(target))
            candidates.AddRange([target + ".exe", target + ".com", target + ".bat", target + ".cmd"]);
        foreach (string dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator))
        {
            string d = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(d)) continue;
            foreach (string candidate in candidates)
            {
                string full = Path.Combine(d, candidate);
                if (File.Exists(full)) return full;
            }
        }
        throw AppFailure.Missing();
    }

    private static bool SamePath(string? left, string? right) =>
        left != null && right != null &&
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);

    // ---- shell and Store activation ------------------------------------------

    private static int? ShellOpen(string target)
    {
        var info = new ShellExecuteInfo
        {
            cbSize = Marshal.SizeOf<ShellExecuteInfo>(),
            fMask = 0x40 | 0x400, // SEE_MASK_NOCLOSEPROCESS | SEE_MASK_FLAG_NO_UI
            lpVerb = "open",
            lpFile = target,
            nShow = 1, // SW_SHOWNORMAL
        };
        if (!ShellExecuteExW(ref info))
        {
            int error = Marshal.GetLastWin32Error();
            throw error switch
            {
                2 or 3 or 31 or 1155 => AppFailure.Missing(),
                5 => AppFailure.Denied(),
                1223 => new AppFailure("not_supported", "The application requires elevation."),
                _ => new AppFailure("internal", "Application launch failed.")
            };
        }
        if (info.hProcess == 0) return null;
        try
        {
            uint pid = GetProcessId(info.hProcess);
            return pid == 0 ? null : (int)pid;
        }
        finally { CloseHandle(info.hProcess); }
    }

    private static int ActivateAumid(string aumid)
    {
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"));
        object? manager = type is null ? null : Activator.CreateInstance(type);
        if (manager is not IApplicationActivationManager activation)
            throw new AppFailure("internal", "Application activation unavailable.");
        try
        {
            int result = activation.ActivateApplication(aumid, null, 0, out uint pid);
            if (result >= 0) return (int)pid;
            throw result switch
            {
                unchecked((int)0x80070002) or unchecked((int)0x80070490) or
                unchecked((int)0x80070057) => AppFailure.Missing(),
                unchecked((int)0x80070005) => AppFailure.Denied(),
                _ => new AppFailure("internal", "Application launch failed.")
            };
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig]
        int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, int options, out uint processId);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int cbSize;
        public uint fMask;
        public nint hwnd;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpVerb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpFile;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpParameters;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDirectory;
        public int nShow;
        public nint hInstApp;
        public nint lpIDList;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpClass;
        public nint hkeyClass;
        public uint dwHotKey;
        public nint hIconOrMonitor;
        public nint hProcess;
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteExW(ref ShellExecuteInfo info);

    [DllImport("kernel32", SetLastError = true)]
    private static extern uint GetProcessId(nint process);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool CloseHandle(nint handle);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);

    // ---- shortcut resolution --------------------------------------------------

    private sealed record ShortcutInfo(string? TargetPath, string[] Args, string? WorkingDirectory);

    private static ShortcutInfo? ResolveShortcut(string path)
    {
        object? shell = null, shortcut = null;
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            shell = Activator.CreateInstance(shellType);
            if (shell is null) return null;
            shortcut = shellType.InvokeMember("CreateShortcut",
                BindingFlags.InvokeMethod, null, shell, [path]);
            if (shortcut is null) return null;
            string? Get(string name) =>
                shortcut.GetType().InvokeMember(name, BindingFlags.GetProperty, null, shortcut, null)
                    as string;
            string? target = Get("TargetPath");
            string? arguments = Get("Arguments");
            string? working = Get("WorkingDirectory");
            return new ShortcutInfo(
                string.IsNullOrWhiteSpace(target) ? null : target,
                SplitArguments(arguments),
                string.IsNullOrWhiteSpace(working) ? null : working);
        }
        catch (Exception e) when (e is COMException or TargetInvocationException or
            MissingMethodException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.ReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.ReleaseComObject(shell);
        }
    }

    private static string[] SplitArguments(string? arguments)
    {
        if (string.IsNullOrWhiteSpace(arguments)) return [];
        nint argv = CommandLineToArgvW(arguments, out int count);
        if (argv == 0) return [arguments];
        try
        {
            var result = new string[count];
            for (int i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * nint.Size)) ?? "";
            return result;
        }
        finally { LocalFree(argv); }
    }

    [DllImport("shell32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32")]
    private static extern nint LocalFree(nint memory);

    // ---- pending unconfirmed launches -----------------------------------------

    private static string ExecutableKey(string path) =>
        "exe:" + Path.GetFullPath(path).ToUpperInvariant();

    private static string AumidKey(string aumid) => "aumid:" + aumid.ToUpperInvariant();

    private TimeSpan? PendingAge(string key)
    {
        lock (pendingGate)
        {
            if (!pendingLaunches.TryGetValue(key, out var at)) return null;
            var age = DateTimeOffset.UtcNow - at;
            if (age >= TimeSpan.FromSeconds(settings.AppWaitTimeoutSeconds))
            {
                pendingLaunches.Remove(key);
                return null;
            }
            return age;
        }
    }

    private void RecordPending(string key)
    {
        lock (pendingGate) pendingLaunches[key] = DateTimeOffset.UtcNow;
    }

    private void ClearPending(string key)
    {
        lock (pendingGate) pendingLaunches.Remove(key);
    }
}
