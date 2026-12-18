using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using FlaUI.Core.Input;
using FlaUI.UIA3;
using WinCon;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--stall-target", var stallTitle] && Console.IsInputRedirected)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            TargetFixture.RunStall(stallTitle);
            return 0;
        }
        if (args is ["--limits-target", var limitsTitle] && Console.IsInputRedirected)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            TargetFixture.RunLimits(limitsTitle);
            return 0;
        }
        if (args is ["--feedback-target", var caption, ..] && Console.IsInputRedirected)
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Screen? selected = null;
            if (args.Length != 2)
            {
                if (args.Length != 4 || !int.TryParse(args[2], out int x) || !int.TryParse(args[3], out int y))
                    return 2;
                selected = Screen.AllScreens.SingleOrDefault(s => s.Bounds.Location == new Point(x, y));
                if (selected == null) return 2;
            }
            TargetFixture.Run(null, caption, selected);
            return 0;
        }
        if (args is ["--target", var statePath, var title])
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            TargetFixture.Run(statePath, title);
            return 0;
        }
        if (args.Length != 1 || args[0] is not ("--capture" or "--exercise"))
            throw new ArgumentException("Choose --capture or --exercise.");

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        var session = WindowsSession.GetState();
        Console.WriteLine($"Session: {session}");
        if (session != "ready")
        {
            Console.WriteLine("Capture and input skipped because the desktop is unavailable.");
            return 2;
        }
        try
        {
            CaptureScreens();
            return args[0] == "--exercise" ? ExerciseInput() : 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
    }

    private static void CaptureScreens()
    {
        foreach (var screen in Screen.AllScreens)
        {
            var bounds = screen.Bounds;
            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(bounds.Location, Point.Empty, bounds.Size, CopyPixelOperation.SourceCopy);
            using var png = new MemoryStream();
            bitmap.Save(png, ImageFormat.Png);
            Check(png.Length > 8, "System.Drawing returned no PNG.");
            Console.WriteLine($"PASS System.Drawing PNG: {bounds.Width}x{bounds.Height} at ({bounds.X},{bounds.Y})");
        }
    }

    private static int ExerciseInput()
    {
        var result = 1;
        using var form = new Form { Text = "WinCon Device Probe", Width = 480, Height = 240, StartPosition = FormStartPosition.Manual };
        using var input = new TextBox
        {
            Name = "ProbeInput", AccessibleName = "Probe input", Multiline = true, Dock = DockStyle.Top, Height = 95
        };
        using var target = new Panel { Dock = DockStyle.Fill, BackColor = Color.SteelBlue };
        form.Controls.Add(target);
        form.Controls.Add(input);
        form.Location = Screen.PrimaryScreen!.WorkingArea.Location + new Size(40, 40);
        form.Shown += async (_, _) =>
        {
            var originalCursor = Cursor.Position;
            try
            {
                await Task.Delay(150);
                RequireForeground(form.Handle);
                var handle = form.Handle;
                var discovered = await Task.Run(() =>
                {
                    using var automation = new UIA3Automation();
                    return automation.FromHandle(handle).FindFirstDescendant(cf => cf.ByName("Probe input")) is not null;
                }).WaitAsync(TimeSpan.FromSeconds(5));
                Check(discovered, "FlaUI UIA3 did not find the test field.");
                Console.WriteLine("PASS FlaUI UIA3 field discovery on .NET 10.");

                foreach (var screen in Screen.AllScreens)
                {
                    var area = screen.WorkingArea;
                    form.Location = new Point(area.Left + 40, area.Top + 40);
                    await Task.Delay(80);
                    RequireForeground(handle);
                    var expected = target.PointToScreen(new Point(30, 30));
                    Mouse.Position = expected;
                    Check(Cursor.Position == expected, "FlaUI cursor coordinates did not match.");
                    NativeInput.MoveTo(expected + new Size(8, 8));
                    Check(Cursor.Position == expected + new Size(8, 8), "SendInput cursor coordinates did not match.");
                    Console.WriteLine($"PASS both pointer methods: {screen.Bounds.Width}x{screen.Bounds.Height}, DPI {form.DeviceDpi}");
                }

                const string sample = "日本語🙂\r\n二行目";
                RequireForeground(handle);
                input.Focus();
                await Task.Run(() =>
                {
                    RequireForeground(handle);
                    Keyboard.Type(sample.Replace("\r\n", "\r", StringComparison.Ordinal));
                });
                await Task.Delay(150);
                Check(Normalize(input.Text) == Normalize(sample), "FlaUI direct Unicode input differed.");
                input.Clear();
                RequireForeground(handle);
                NativeInput.Type(sample);
                await Task.Delay(150);
                Check(Normalize(input.Text) == Normalize(sample), "SendInput direct Unicode input differed.");
                Console.WriteLine("PASS Japanese, emoji and newline with both input methods.");

                NativeInput.TestCleanup(handle);
                Console.WriteLine("PASS SendInput releases a pressed test key and mouse button after interruption.");
                result = 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine(error.Message);
            }
            finally
            {
                if (GetForegroundWindow() == form.Handle)
                    Cursor.Position = originalCursor;
                form.Close();
            }
        };
        Application.Run(form);
        return result;
    }

    internal static void RequireForeground(nint handle) =>
        Check(GetForegroundWindow() == handle, "Test window is not in the foreground. Input was stopped.");

    internal static void Check(bool result, string message)
    {
        if (!result)
            throw new InvalidOperationException(message);
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal);

    [DllImport("User32.dll")]
    private static extern nint GetForegroundWindow();
}
