using System.Text.Json;

internal static class TargetFixture
{
    public static void Run(string statePath, string title)
    {
        var primary = Screen.PrimaryScreen ?? throw new InvalidOperationException("The primary screen is unavailable.");
        var location = primary.WorkingArea.Location + new Size(80, 80);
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
