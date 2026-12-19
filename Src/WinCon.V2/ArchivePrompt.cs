using System.Drawing;
using System.Windows.Forms;

namespace WinCon;

// Only archive operations can open this form. Neither prompt text nor button labels
// come from the request, and the password never becomes part of its JSON.
internal sealed class ArchivePrompt : Form
{
    private readonly TextBox password = new() { UseSystemPasswordChar = true, Dock = DockStyle.Fill };
    private readonly Button accept = new() { AutoSize = true, Enabled = false, UseMnemonic = false };
    internal string? Value { get; private set; }

    internal ArchivePrompt(DisplayText text, string source, string destination, bool compress, bool deleteSource)
    {
        Text = "WinCon  ·  " + text[compress ? Phrase.Compress : Phrase.Extract];
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowIcon = MaximizeBox = MinimizeBox = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = SystemColors.Window;
        int gap = LogicalToDeviceUnits(12);
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        int width = Math.Min(LogicalToDeviceUnits(480), area.Width - 6 * gap);
        var grid = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Top,
            Padding = new Padding(2 * gap), Width = width + 4 * gap };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));
        void AddText(Phrase key, bool warning = false) => grid.Controls.Add(new Label
        {
            Text = text[key], AutoSize = true, UseMnemonic = false, MaximumSize = new Size(width - gap, 0),
            Margin = new Padding(0, gap, 0, 3), ForeColor = warning && !SystemInformation.HighContrast
                ? Color.FromArgb(153, 57, 24) : SystemColors.WindowText
        });
        void AddPath(Phrase key, string path)
        {
            AddText(key);
            var field = new TextBox { Text = path, ReadOnly = true, Multiline = true, WordWrap = true,
                ScrollBars = ScrollBars.Vertical, AccessibleName = text[key], Margin = Padding.Empty,
                Dock = DockStyle.Top, Height = Math.Max(4 * gap, 2 * Font.Height + gap) };
            grid.Controls.Add(field);
        }
        AddPath(Phrase.Source, source);
        AddPath(Phrase.Destination, destination);
        if (deleteSource) AddText(Phrase.RemoveSource, true);
        AddText(Phrase.Password);
        password.AccessibleName = text[Phrase.Password];
        password.Margin = Padding.Empty;
        grid.Controls.Add(password);
        AddText(Phrase.PasswordInfo);
        accept.Text = text[Phrase.Accept];
        password.TextChanged += (_, _) => accept.Enabled = password.TextLength > 0;
        var cancel = new Button { Text = text[Phrase.Cancel], AutoSize = true,
            UseMnemonic = false, DialogResult = DialogResult.Cancel };
        var actions = new FlowLayoutPanel { FlowDirection = FlowDirection.RightToLeft, AutoSize = true,
            Dock = DockStyle.Fill, Margin = new Padding(0, gap, 0, 0) };
        accept.MinimumSize = cancel.MinimumSize = new Size(8 * gap, 3 * gap);
        actions.Controls.AddRange([accept, cancel]);
        grid.Controls.Add(actions);
        Controls.Add(grid);
        AutoScroll = true;
        ClientSize = new Size(width + 4 * gap, Math.Min(grid.PreferredSize.Height, area.Height - 6 * gap));
        AcceptButton = accept;
        CancelButton = cancel;
        accept.Click += (_, _) =>
        {
            if (password.TextLength == 0) return;
            Value = password.Text;
            Close();
        };
        cancel.Click += (_, _) => Close();
        ActiveControl = password;
        FormClosed += (_, _) => password.Clear();
    }
}
