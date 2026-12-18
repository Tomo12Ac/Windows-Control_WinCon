using System.Runtime.InteropServices;
using Microsoft.Win32;
using System.Text.Json;

internal sealed class Fixture : Form
{
    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig] int IsWindowOnCurrentVirtualDesktop(nint hwnd, out int current);
        [PreserveSig] int GetWindowDesktopId(nint hwnd, out Guid id);
        [PreserveSig] int MoveWindowToDesktop(nint hwnd, ref Guid id);
    }
    private Guid home;
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    private string desktopResult = "untried";
    private void MoveFixture(bool returnHome)
    {
        var type = Type.GetTypeFromCLSID(new Guid("AA509086-5CA9-4C25-8F95-589D3C07B48A"))!;
        var manager = (IVirtualDesktopManager)Activator.CreateInstance(type)!;
        try
        {
            if (manager.GetWindowDesktopId(Handle, out var current) != 0) { desktopResult = "unavailable"; return; }
            if (home == Guid.Empty) home = current;
            var destination = home;
            if (!returnHome)
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops");
                var ids = key?.GetValue("VirtualDesktopIDs") as byte[] ?? [];
                destination = ids.Chunk(16).Where(bytes => bytes.Length == 16)
                    .Select(bytes => new Guid(bytes)).FirstOrDefault(id => id != home);
            }
            if (destination == Guid.Empty) { desktopResult = "unavailable"; return; }
            desktopResult = manager.MoveWindowToDesktop(Handle, ref destination) == 0 ? "moved" : "refused";
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    private bool allowClose;
    private readonly bool passive;
    protected override bool ShowWithoutActivation => passive;
    private int closeRequests;
    private Form? other;
    private static readonly Color Ink = Color.FromArgb(28, 51, 73);

    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--elevated-check"])
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            if (!new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator)) return;
            ApplicationConfiguration.Initialize();
            using var test = new Form { Text = "WinCon Stage2 Elevated", Width = 390, Height = 125,
                StartPosition = FormStartPosition.CenterScreen };
            test.Controls.Add(new Label { Text = "WinCon 権限の確認中です。自動で閉じます。", Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter });
            using var finish = new System.Windows.Forms.Timer { Interval = 12000 };
            finish.Tick += (_, _) => test.Close();
            finish.Start();
            Application.Run(test);
            return;
        }
        if (!Console.IsInputRedirected) return;
        if (args is ["--window-reuse"])
        {
            WindowReuse.Run();
            return;
        }
        if (args is ["--headless"])
        {
            Console.WriteLine("READY");
            Console.ReadLine();
            return;
        }
        ApplicationConfiguration.Initialize();
        if (args is ["--release-pad"])
        {
            ReleasePad.Run();
            return;
        }
        if (args is ["--identity"])
        {
            // Create a real top-level HWND without showing or activating the form.
            using var hidden = new Fixture();
            hidden.FormClosed += (_, _) => Application.ExitThread();
            _ = hidden.Handle;
            hidden.Reply();
            _ = Task.Run(hidden.ReadLoop);
            Application.Run();
            return;
        }
        Application.Run(new Fixture(passive: args is ["--passive"]));
    }

    private Fixture(bool passive = false)
    {
        this.passive = passive;
        if (passive) ShowInTaskbar = false;
        Text = "WinCon Stage2 Fixture";
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(450, 230);
        BackColor = Color.FromArgb(242, 247, 250);
        ForeColor = Ink;
        Controls.Add(new Label { Text = "WinCon    /    Stage 2", Font = new Font("Segoe UI", 16, FontStyle.Bold),
            Dock = DockStyle.Top, Height = 90, Padding = new Padding(24, 24, 0, 0) });
        Controls.Add(new Label { Text = "Window test in progress" + Environment.NewLine + "No input required",
            Font = new Font("Segoe UI", 11), Dock = DockStyle.Bottom, Height = 86, Padding = new Padding(26, 0, 0, 0) });
        FormClosing += (_, e) =>
        {
            closeRequests++;
            if (!allowClose && e.CloseReason != CloseReason.WindowsShutDown) e.Cancel = true;
        };
        Shown += (_, _) =>
        {
            Reply();
            _ = Task.Run(ReadLoop);
        };
    }

    private void ReadLoop()
    {
        while (true)
        {
            string? cmd = Console.ReadLine();
            if (IsDisposed) return;
            try
            {
                Invoke(() =>
                {
                    switch (cmd)
                    {
                        case null: case "quit": allowClose = true; Close(); return;
                        case "hide": Hide(); break;
                        case "show": Show(); Activate(); break;
                        case "rename": Text = "WinCon Stage2 Renamed"; break;
                        case "recreate": RecreateHandle(); break;
                        case "minimum": MinimumSize = new Size(320, 180); break;
                        case "allow": allowClose = true; break;
                        case "pause": Reply(); Thread.Sleep(450); return;
                        case "stall": Reply(); Thread.Sleep(1800); return;
                        case "multi": case "tool":
                            other = new Form { Text = "WinCon Stage2 Secondary",
                                FormBorderStyle = cmd == "tool" ? FormBorderStyle.FixedToolWindow : FormBorderStyle.Sizable };
                            other.Show();
                            break;
                        case "single": other?.Close(); other = null; break;
                        case "away": MoveFixture(false); break;
                        case "home": MoveFixture(true); break;
                        case "state": break;
                        default: throw new InvalidOperationException();
                    }
                    Reply();
                });
            }
            catch (InvalidOperationException) { return; }
            if (cmd is null or "quit") return;
        }
    }

    private void Reply()
    {
        var screens = Screen.AllScreens.Select(s => new { x = s.Bounds.X, y = s.Bounds.Y,
            width = s.Bounds.Width, height = s.Bounds.Height, primary = s.Primary });
        Console.WriteLine(JsonSerializer.Serialize(new { screens, closeRequests, desktopResult, foreground = GetForegroundWindow() == Handle, dpi = DeviceDpi, hwnd = Handle.ToInt64(),
            visible = Visible, x = Left, y = Top, width = Width, height = Height }));
    }
}
