using System.Runtime.InteropServices;
using System.Text;

namespace WinCon;

internal static class WindowsSession
{
    private const int CurrentSession = -1;
    private const int ConnectState = 8;
    private const int SessionInfoEx = 25;
    private const int Disconnected = 4;
    private const int SessionLocked = 0;
    private const uint DesktopReadObjects = 0x0001;
    private const int ObjectName = 2;
    private const int ObjectReceivesInput = 6;

    public static string GetState()
    {
        var (connection, flags) = ReadSession();
        if (connection == Disconnected)
            return "disconnected";
        if (flags == SessionLocked)
            return "locked";

        var desktop = OpenInputDesktop(0, false, DesktopReadObjects);
        if (desktop == nint.Zero)
            return "locked";
        try
        {
            var name = new StringBuilder(128);
            if (!GetUserObjectInformation(desktop, ObjectName, name, (uint)(name.Capacity * sizeof(char)), out _))
                return "locked";
            if (!string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase) ||
                !GetUserObjectInformation(desktop, ObjectReceivesInput, out var receivesInput, sizeof(int), out _) ||
                receivesInput == 0)
                return "locked";

            return "ready";
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static (int? Connection, int? Flags) ReadSession()
    {
        if (WTSQuerySessionInformation(nint.Zero, CurrentSession, SessionInfoEx, out var buffer, out var bytes))
        {
            try
            {
                if (buffer != nint.Zero && bytes >= Marshal.SizeOf<SessionInfoPrefix>())
                {
                    var info = Marshal.PtrToStructure<SessionInfoPrefix>(buffer);
                    if (info.Level == 1)
                        return (info.Connection, info.Flags);
                }
            }
            finally
            {
                WTSFreeMemory(buffer);
            }
        }

        if (!WTSQuerySessionInformation(nint.Zero, CurrentSession, ConnectState, out buffer, out bytes))
            return (null, null);
        try
        {
            return (buffer != nint.Zero && bytes >= sizeof(int) ? Marshal.ReadInt32(buffer) : null, null);
        }
        finally
        {
            WTSFreeMemory(buffer);
        }
    }

    // WTSINFOEXW's Data union is 8-byte aligned because LEVEL1 includes LARGE_INTEGER fields.
    [StructLayout(LayoutKind.Explicit, Size = 20)]
    private struct SessionInfoPrefix
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(12)] public int Connection;
        [FieldOffset(16)] public int Flags;
    }

    public static string[] GetShells()
    {
        var shells = new List<string>();
        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (File.Exists(Path.Combine(programFiles, "PowerShell", "7", "pwsh.exe")) ||
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Any(directory => Path.IsPathFullyQualified(directory.Trim('"')) &&
                    File.Exists(Path.Combine(directory.Trim('"'), "pwsh.exe"))))
            shells.Add("pwsh");
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe")))
            shells.Add("powershell");
        if (File.Exists(Path.Combine(Environment.SystemDirectory, "cmd.exe")))
            shells.Add("cmd");
        return [.. shells];
    }

    [DllImport("Wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(nint server, int sessionId, int infoClass,
        out nint buffer, out uint bytesReturned);

    [DllImport("Wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint memory);

    [DllImport("User32.dll")]
    private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("User32.dll", EntryPoint = "GetUserObjectInformationW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder buffer,
        uint bufferLength, out uint lengthNeeded);

    [DllImport("User32.dll", EntryPoint = "GetUserObjectInformationW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformation(nint handle, int index, out int value,
        uint bufferLength, out uint lengthNeeded);

    [DllImport("User32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);
}
