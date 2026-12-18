using System.Text.Json;

// This fixture sees only its own window messages. No keyboard hook or text field.
internal static class ReleasePad
{
    public static void Run()
    {
        using var form = new Form { Text = "WinCon 入力試験", KeyPreview = true, TopMost = true,
            ClientSize = new Size(440, 210), StartPosition = FormStartPosition.CenterScreen,
            FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false };
        using var info = new Label { Dock = DockStyle.Top, TextAlign = ContentAlignment.MiddleCenter,
            Height = 78, Text = "準備中です。少しお待ちください。" };
        using var pad = new Panel { BackColor = Color.SteelBlue, Location = new Point(36, 80), Size = new Size(368, 100) };
        form.Controls.AddRange([info, pad]);
        bool ready = false, started = false, released = false;
        form.Shown += async (_, _) =>
        {
            Console.WriteLine(JsonSerializer.Serialize(new { hwnd = form.Handle.ToInt64(), pad = pad.Handle.ToInt64() }));
            if (await Task.Run(Console.ReadLine) == "arm" && !form.IsDisposed)
            {
                info.Text = "タイトルバーを選び、Shift を約1秒押して離してください。\nマウスは動かさないでください。";
                ready = true;
                Console.WriteLine("ARMED");
                await Task.Run(Console.ReadLine);
            }
            if (!form.IsDisposed) form.Close();
        };
        form.KeyDown += (_, e) =>
        {
            if (!ready || started || e.KeyCode != Keys.ShiftKey || e.Modifiers != Keys.Shift ||
                Control.MouseButtons != MouseButtons.None || !form.ContainsFocus) return;
            started = true;
            var center = pad.PointToScreen(new Point(pad.Width / 2, pad.Height / 2));
            Console.WriteLine(JsonSerializer.Serialize(new { x = center.X, y = center.Y }));
        };
        pad.MouseDown += (_, e) =>
        {
            if (!started || e.Button != MouseButtons.Left) return;
            pad.Capture = true;
            Console.WriteLine(Control.ModifierKeys == Keys.Shift ? "DOWN_SHIFT" : "DOWN");
        };
        pad.MouseUp += (_, e) =>
        {
            if (!started || e.Button != MouseButtons.Left) return;
            pad.Capture = false;
            released = true;
            pad.BackColor = Color.SeaGreen;
            info.Text = "ボタンを解除しました。Shift を離してください。";
            Console.WriteLine(Control.ModifierKeys == Keys.Shift ? "UP_SHIFT" : "UP");
        };
        form.KeyUp += (_, e) =>
        {
            if (started && e.KeyCode == Keys.ShiftKey)
                Console.WriteLine(released && Control.MouseButtons == MouseButtons.None ? "FINISHED" : "EARLY");
        };
        Application.Run(form);
    }
}
