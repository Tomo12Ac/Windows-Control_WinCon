using System.Text.Json;

internal static class TargetFixture
{
    private sealed class ReadOnlyWindow : Form
    {
        protected override bool ShowWithoutActivation => true;
    }

    public static void RunStall(string title)
    {
        using var form = new ReadOnlyWindow { Text = title, Width = 330, Height = 120, ShowInTaskbar = false };
        using var label = new Label { Text = "読み取り試験・停止前", Dock = DockStyle.Fill };
        form.Controls.Add(label);
        form.Shown += async (_, _) =>
        {
            Console.WriteLine($"READY {form.Handle}");
            if (await Task.Run(Console.ReadLine) == "stall" && !form.IsDisposed)
            {
                label.Text = "読み取り試験・15秒後に自動復帰します";
                label.Refresh();
                Console.WriteLine("STALL");
                // Deliberately stop only this fixture's UI thread, for a fixed interval.
                Thread.Sleep(15000);
                label.Text = "読み取り試験・復帰済み";
                label.Refresh();
                Console.WriteLine("RESUMED");
                await Task.Run(Console.ReadLine);
            }
            if (!form.IsDisposed) form.Close();
        };
        Application.Run(form);
    }

    public static void RunLimits(string title)
    {
        using var form = new ReadOnlyWindow { Text = title, Width = 360, Height = 220, ShowInTaskbar = false };
        using var first = new Panel { AccessibleName = "Layer 01", Dock = DockStyle.Fill };
        form.Controls.Add(first);
        var parent = first;
        for (var i = 2; i <= 35; i++)
        {
            var next = new Panel { AccessibleName = $"Layer {i:D2}", Dock = DockStyle.Fill };
            parent.Controls.Add(next);
            parent = next;
        }
        parent.Controls.Add(new Label { Text = "WinCon 読み取り試験", Dock = DockStyle.Fill });
        form.Shown += async (_, _) =>
        {
            Console.WriteLine($"DEPTH {form.Handle}");
            if (await Task.Run(Console.ReadLine) == "list" && !form.IsDisposed)
            {
                first.Dispose();
                var items = new ListBox { Dock = DockStyle.Fill, AccessibleName = "Test items" };
                items.Items.AddRange(Enumerable.Range(1, 2100).Select(i => $"Row {i:D4}").ToArray());
                form.Controls.Add(items);
                Console.WriteLine("LIST");
                await Task.Run(Console.ReadLine);
            }
            if (!form.IsDisposed) form.Close();
        };
        Application.Run(form);
    }

    public static void Run(string? statePath, string title, Screen? selected = null)
    {
        var display = selected ?? Screen.PrimaryScreen ?? throw new InvalidOperationException("The primary screen is unavailable.");
        var location = display.WorkingArea.Location + new Size(80, 80);
        using var form = new Form
        {
            Text = title, StartPosition = FormStartPosition.Manual, Location = location,
            Width = 460, Height = 330, TopMost = true, KeyPreview = true
        };
        using var field = new TextBox
        {
            AccessibleName = "WinCon test text", Name = "WinConTestText", Multiline = true,
            Location = new Point(24, 22), Size = new Size(370, 75)
        };
        using var button = new Button
        {
            Text = "WinCon test button", Name = "WinConTestButton",
            Location = new Point(24, 110), Size = new Size(160, 32)
        };
        using var pad = new Panel
        {
            AccessibleName = "WinCon test pad", BackColor = Color.SteelBlue,
            Location = new Point(24, 155), Size = new Size(360, 105)
        };
        if (statePath is null)
        {
            // Live V2 test. Only a button, no keyboard or pointer recording.
            form.Controls.Add(button);
            button.FlatStyle = FlatStyle.Flat;
            button.BackColor = Color.Gold;
            button.UseVisualStyleBackColor = false;
            int count = 0;
            button.Click += (_, _) =>
            {
                button.Text = $"WinCon clicks {++count}";
                button.BackColor = Color.LimeGreen;
            };
            form.Shown += async (_, _) =>
            {
                form.Activate();
                Console.WriteLine($"{form.Handle} {button.Handle}");
                await Task.Run(Console.ReadLine);
                if (!form.IsDisposed) form.Close();
            };
            Application.Run(form);
            return;
        }
        form.Controls.AddRange([field, button, pad]);
        var clicks = 0;
        var drags = 0;
        var padDowns = 0;
        var padUps = 0;
        var wheel = 0;
        var chords = 0;
        Point? onPad = null;
        Point? pointer = null;

        form.Shown += (_, _) =>
        {
            form.Activate();
            field.Focus();
            SaveState();
        };
        button.Click += (_, _) => { clicks++; SaveState(); };
        field.TextChanged += (_, _) => SaveState();
        form.KeyDown += (_, args) =>
        {
            if (args is { Control: true, KeyCode: Keys.F6 })
            {
                chords++;
                args.SuppressKeyPress = true;
                SaveState();
            }
        };
        var wheelObserver = new WheelObserver(delta => { wheel += delta; SaveState(); });
        Application.AddMessageFilter(wheelObserver);
        pad.MouseDown += (_, args) =>
        {
            onPad = args.Location;
            pad.Capture = true;
            padDowns++;
            SaveState();
        };
        pad.MouseMove += (_, args) =>
        {
            pointer = pad.PointToScreen(args.Location);
            SaveState();
        };
        pad.MouseUp += (_, args) =>
        {
            if (onPad is { } from && (Math.Abs(from.X - args.X) + Math.Abs(from.Y - args.Y)) > 8)
                drags++;
            padUps++;
            onPad = null;
            pad.Capture = false;
            SaveState();
        };
        try
        {
            Application.Run(form);
        }
        finally
        {
            Application.RemoveMessageFilter(wheelObserver);
        }

        void SaveState()
        {
            using var state = new FileStream(statePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var output = new StreamWriter(state);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Handle = form.Handle.ToInt64(),
                Field = Position(field, 30, 15),
                Button = Position(button, button.Width / 2, button.Height / 2),
                PadStart = Position(pad, 20, 20),
                PadEnd = Position(pad, 240, 65),
                Pointer = pointer is null ? null : new { pointer.Value.X, pointer.Value.Y },
                field.Text, Clicks = clicks, Drags = drags, PadDowns = padDowns, PadUps = padUps,
                Wheel = wheel, Chords = chords
            }));
        }

        static object Position(Control control, int x, int y)
        {
            var point = control.PointToScreen(new Point(x, y));
            return new { point.X, point.Y };
        }
    }

    private sealed class WheelObserver(Action<int> receive) : IMessageFilter
    {
        public bool PreFilterMessage(ref Message message)
        {
            if (message.Msg == 0x020a)
                receive(unchecked((short)(message.WParam.ToInt64() >> 16)));
            return false;
        }
    }
}
