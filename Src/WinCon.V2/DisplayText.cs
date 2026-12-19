using System.Globalization;
using System.Text.Json;

namespace WinCon;

// The numeric keys are a stable contract with translators. Never reuse a retired key.
internal enum Phrase
{
    Close = 1, Cancel = 2, Accept = 3, Notice = 4, Tools = 5, Installed = 6,
    Missing = 7, GetTools = 8, NoToolsMissing = 9, Language = 10, Automatic = 11,
    Save = 12, Failed = 13, Compress = 14, Extract = 15, Source = 16, Destination = 17,
    Password = 18, PasswordInfo = 19, RemoveSource = 20, Official = 21, DownloadQuestion = 22,
    Saved = 23, DownloadFailed = 24, Incomplete = 25, Downloading = 26, License = 27,
    ToolsInfo = 28, ToolsUnavailable = 29, SavedBefore = 30, OpenFailed = 31
}

internal sealed class DisplayText
{
    private static readonly JsonSerializerOptions Json = new() { AllowDuplicateProperties = false };
    private static readonly Lazy<Dictionary<int, string>> English = new(() =>
    {
        using var source = typeof(DisplayText).Assembly.GetManifestResourceStream("WinCon.English.json")!;
        return Read(source);
    });
    private readonly Dictionary<int, string> values;

    private DisplayText(Dictionary<int, string> values) => this.values = values;

    public string this[Phrase key] =>
        values.TryGetValue((int)key, out var text) && !string.IsNullOrWhiteSpace(text)
            ? text : English.Value[(int)key];

    internal static DisplayText Load(string directory, string? language, CultureInfo culture)
    {
        var name = string.IsNullOrWhiteSpace(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? culture.TwoLetterISOLanguageName == "ja" ? "Japanese" : "English"
            : language;
        if (IsName(name))
        {
            try
            {
                using var stream = File.OpenRead(Path.Combine(directory, name + ".json"));
                return new(Read(stream));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                // A missing or unfinished translation must not take the whole server offline.
            }
        }
        return new(English.Value);
    }

    internal static bool IsName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name is not "." and not ".." && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static Dictionary<int, string> Read(Stream stream) =>
        JsonSerializer.Deserialize<Dictionary<int, string>>(stream, Json) ?? throw new JsonException();
}
