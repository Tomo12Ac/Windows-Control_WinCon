using System.Drawing;
using System.Windows.Forms;

namespace WinCon;

// A passive notice, never a prompt. The caption identifies the application;
// the title and body below are plain text supplied by the caller.
internal sealed class NoticeWindow : Form
{
    private readonly System.Windows.Forms.Timer? timeout;
    private readonly Font heading;
    internal readonly Label Title;
    internal readonly Label Body;
    internal readonly Button Dismiss;
    protected override bool ShowWithoutActivation => true;

    internal NoticeWindow(DisplayText language, string title, string body, int seconds)
    {
        Text = "WinCon  ·  " + language[Phrase.Notice];
        // Measurements below are already in device pixels for the primary display.
        AutoScaleMode = AutoScaleMode.None;
        StartPosition = FormStartPosition.Manual;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowIcon = false;
        TopMost = true;
        BackColor = SystemColors.Window;
        ForeColor = SystemColors.WindowText;
        heading = new Font(SystemFonts.MessageBoxFont!.FontFamily, 13, FontStyle.Bold);
        var content = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var footer = new Panel { Dock = DockStyle.Bottom, BackColor = SystemColors.Control };
        Title = new Label { Text = title, Font = heading, AutoSize = true, UseMnemonic = false };
        Body = new Label { Text = body, AutoSize = true, UseMnemonic = false };
        Dismiss = new Button { Text = language[Phrase.Close], UseMnemonic = false,
            AutoSize = true, UseVisualStyleBackColor = true };
        Dismiss.Click += (_, _) => Close();
        CancelButton = Dismiss;
        content.Controls.AddRange([Title, Body]);
        footer.Controls.Add(Dismiss);
        Controls.AddRange([content, footer]);

        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        int ScalePx(int px) => LogicalToDeviceUnits(px);
        int inset = ScalePx(22), gap = ScalePx(12);
        int width = Math.Min(ScalePx(460), area.Width - 2 * gap);
        int textWidth = Math.Max(1, width - 2 * inset - SystemInformation.VerticalScrollBarWidth);
        Title.MaximumSize = Body.MaximumSize = new Size(textWidth, 0);
        Title.Location = new Point(inset, inset);
        Body.Location = new Point(inset, Title.Bottom + gap);
        content.AutoScrollMargin = new Size(0, inset);
        Dismiss.MinimumSize = new Size(ScalePx(96), ScalePx(32));
        Dismiss.MaximumSize = new Size(width - 2 * inset, 0);
        Dismiss.Size = Dismiss.GetPreferredSize(Size.Empty);
        footer.Height = Dismiss.Height + 2 * gap;
        Dismiss.Location = new Point(width - inset - Dismiss.Width, gap);
        ClientSize = new Size(width, Math.Clamp(Body.Bottom + inset, ScalePx(104),
            Math.Max(ScalePx(104), area.Height * 2 / 3 - footer.Height)) + footer.Height);
        Location = new Point(area.Left + (area.Width - Width) / 2, area.Top + (area.Height - Height) / 2);
        if (seconds > 0)
        {
            timeout = new() { Interval = checked(seconds * 1000) };
            timeout.Tick += (_, _) => Close();
            Shown += (_, _) => timeout.Start();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timeout?.Dispose();
            heading.Dispose();
        }
        base.Dispose(disposing);
    }
}
