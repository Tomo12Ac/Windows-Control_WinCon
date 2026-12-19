using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;

namespace WinCon;

// Local entry point. This process has no listener, and never invokes an installer.
internal sealed class ToolWindow : Form
{
    internal static int Run()
    {
        int result = 4;
        var thread = new Thread(() =>
        {
            Application.EnableVisualStyles();
            var directory = Path.Combine(AppContext.BaseDirectory, "Languages");
            var language = DisplayText.Load(directory, "auto", CultureInfo.CurrentUICulture);
            try
            {
                var root = WinConLayout.PackageRoot(AppContext.BaseDirectory) ?? throw new InvalidDataException();
                var config = Path.Combine(root, "Config");
                var options = File.Exists(Path.Combine(config, V2Settings.FileName))
                    ? V2Settings.Load(config) : new V2Settings { SchemaVersion = 1 };
                language = DisplayText.Load(directory, options.DisplayLanguage, CultureInfo.CurrentUICulture);
                using var window = new ToolWindow(language, ToolSupport.Inspect(options), root);
                Application.Run(window);
                result = 0;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                MessageBox.Show(language[Phrase.ToolsUnavailable], "WinCon", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result;
    }

    internal ToolWindow(DisplayText text, ToolSupport tools, string root)
    {
        Text = "WinCon  ·  " + text[Phrase.Tools];
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        AutoScroll = true;
        MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        BackColor = SystemColors.Window;
        int gap = LogicalToDeviceUnits(12);
        var area = (Screen.PrimaryScreen ?? Screen.AllScreens[0]).WorkingArea;
        int width = Math.Min(LogicalToDeviceUnits(450), area.Width - 6 * gap);
        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Top,
            Padding = new Padding(2 * gap), Width = width + 4 * gap };
        grid.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, width));
        void Add(string message) => grid.Controls.Add(new Label { Text = message, AutoSize = true,
            UseMnemonic = false, MaximumSize = new Size(width - gap, 0), Margin = new Padding(0, gap, 0, 0) });
        void Link(string label, string url)
        {
            var link = new LinkLabel { Text = label, AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 5, 0, 0) };
            link.LinkClicked += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
                { MessageBox.Show(this, text[Phrase.OpenFailed] + Environment.NewLine + url, "WinCon"); }
            };
            grid.Controls.Add(link);
        }
        Add(text[tools.Tailscale && tools.SevenZip == SevenZipState.Available && tools.SelfExtract
            ? Phrase.NoToolsMissing : Phrase.ToolsInfo]);
        Add("Tailscale    " + text[tools.Tailscale ? Phrase.Installed : Phrase.Missing]);
        if (!tools.Tailscale) Link("Tailscale  ·  " + text[Phrase.Official], ToolSupport.TailscalePage);
        Add("7-Zip    " + text[tools.SevenZip switch
        {
            SevenZipState.Available => Phrase.Installed,
            SevenZipState.Incomplete => Phrase.Incomplete,
            _ => Phrase.Missing
        }]);
        if (tools.SevenZip == SevenZipState.Available)
            Add("7z.sfx    " + text[tools.SelfExtract ? Phrase.Installed : Phrase.Missing]);
        if (tools.SevenZip != SevenZipState.Available || !tools.SelfExtract)
        {
            Link("7-Zip  ·  " + text[Phrase.Official], ToolSupport.SevenZipPage);
            Link("7-Zip  ·  " + text[Phrase.License], ToolSupport.LicensePage);
        }
        if (tools.CanDownload)
        {
            var download = new Button { AutoSize = true, Text = "7-Zip 26.06  ·  " + text[Phrase.GetTools],
                Margin = new Padding(0, gap, 0, 0), MinimumSize = new Size(0, 3 * gap) };
            grid.Controls.Add(download);
            download.Click += async (_, _) =>
            {
                var directory = Path.Combine(root, "Data", "Downloads");
                var destination = Path.Combine(directory, ToolSupport.FileName);
                string message = string.Join(Environment.NewLine, text[Phrase.DownloadQuestion], ToolSupport.Url, destination);
                if (MessageBox.Show(this, message, Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                download.Enabled = false;
                var previous = download.Text;
                download.Text = text[Phrase.Downloading];
                using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                bool closing = false;
                void OnClosing(object? s, FormClosingEventArgs e)
                {
                    e.Cancel = true;
                    closing = true;
                    cancel.Cancel();
                }
                FormClosing += OnClosing;
                try
                {
                    using var client = new HttpClient();
                    client.DefaultRequestHeaders.UserAgent.ParseAdd("WinCon/2.1");
                    var fresh = await ToolSupport.DownloadAsync(directory, client, cancel.Token);
                    if (!closing)
                        MessageBox.Show(this, text[fresh ? Phrase.Saved : Phrase.SavedBefore] + Environment.NewLine + destination, Text);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidDataException or IOException or
                    OperationCanceledException or UnauthorizedAccessException)
                {
                    if (!closing) MessageBox.Show(this, text[Phrase.DownloadFailed], Text);
                    download.Enabled = true;
                }
                finally
                {
                    download.Text = previous;
                    FormClosing -= OnClosing;
                    if (closing) Close();
                }
            };
        }
        var close = new Button { AutoSize = true, Text = text[Phrase.Close], DialogResult = DialogResult.Cancel,
            Margin = new Padding(0, 2 * gap, gap, 0), MinimumSize = new Size(8 * gap, 3 * gap), Anchor = AnchorStyles.Right };
        close.Click += (_, _) => Close();
        CancelButton = close;
        grid.Controls.Add(close);
        Controls.Add(grid);
        ClientSize = new Size(width + 4 * gap, Math.Min(grid.PreferredSize.Height, area.Height - 6 * gap));
    }
}
