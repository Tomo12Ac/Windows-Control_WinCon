using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace WinCon;

internal sealed record RestartSuccessor(Guid Id, int PredecessorPid, long PredecessorStarted)
{
    internal static bool TryParse(string[] args, out RestartSuccessor? restart)
    {
        restart = null;
        if (args is not ["--restart-successor", var id, var pid, var started] ||
            !Guid.TryParseExact(id, "D", out var restartId) ||
            !int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var previousPid) ||
            !long.TryParse(started, NumberStyles.None, CultureInfo.InvariantCulture, out var previousStarted) ||
            previousPid < 1 || previousPid == Environment.ProcessId)
            return false;
        restart = new RestartSuccessor(restartId, previousPid, previousStarted);
        return true;
    }

    public RestartResult? WaitForPredecessor()
    {
        var unconfirmed = true;
        try
        {
            using var predecessor = Process.GetProcessById(PredecessorPid);
            if (predecessor.StartTime.ToUniversalTime().Ticks == PredecessorStarted)
            {
                if (!predecessor.WaitForExit(TimeSpan.FromMinutes(11)))
                    return null;
                unconfirmed = predecessor.ExitCode != 0;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            // The predecessor may have exited before its handle could be opened.
        }
        return new RestartResult(Id, DateTimeOffset.UtcNow, unconfirmed);
    }

    public static void Start(Guid id)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unknown.");
        using var current = Process.GetCurrentProcess();
        if (!IsProcessInJob(current.Handle, nint.Zero, out var inJob))
            throw new Win32Exception(Marshal.GetLastPInvokeError());

        var command = new StringBuilder().Append('"').Append(executable).Append('"');
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            command.Append(" \"").Append(typeof(RestartSuccessor).Assembly.Location).Append('"');
        command.Append(" --restart-successor ").Append(id.ToString("D"))
            .Append(' ').Append(current.Id.ToString(CultureInfo.InvariantCulture))
            .Append(' ').Append(current.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));

        const uint detached = 0x00000008;
        const uint newGroup = 0x00000200;
        const uint breakaway = 0x01000000;
        var startup = new StartupInfo { Size = (uint)Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcess(executable, command, nint.Zero, nint.Zero, false,
            detached | newGroup | (inJob ? breakaway : 0), nint.Zero, null, ref startup, out var child))
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        CloseHandle(child.Thread);
        CloseHandle(child.Process);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public uint Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public uint X;
        public uint Y;
        public uint XSize;
        public uint YSize;
        public uint XCountChars;
        public uint YCountChars;
        public uint FillAttribute;
        public uint Flags;
        public ushort ShowWindow;
        public ushort Reserved2Size;
        public nint Reserved2;
        public nint StandardInput;
        public nint StandardOutput;
        public nint StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("Kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(nint process, nint job, [MarshalAs(UnmanagedType.Bool)] out bool inJob);

    [DllImport("Kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(string application, StringBuilder command, nint processAttributes,
        nint threadAttributes, [MarshalAs(UnmanagedType.Bool)] bool inheritHandles, uint flags, nint environment,
        string? directory, ref StartupInfo startup, out ProcessInformation information);

    [DllImport("Kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
