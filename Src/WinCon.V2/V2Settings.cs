using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCon;

internal sealed class V2Settings
{
    public required int SchemaVersion { get; init; }
    public string DisplayLanguage { get; init; } = "auto";
    public int AppWaitTimeoutSeconds { get; init; } = 30;
    public int MaxConcurrentRequests { get; init; } = 32;
    public int ProcessSampleIntervalMs { get; init; } = 1000;
    public int CaptureRetentionSeconds { get; init; } = 60;
    public int CaptureCountLimit { get; init; } = 100;
    public int InputSequenceMaxSteps { get; init; } = 32;
    public int InputSequenceTimeoutMs { get; init; } = 10000;
    public int PostCaptureMaxDelaySeconds { get; init; } = 5;
    public long PostCaptureMaxBytes { get; init; } = 67108864;
    public string? SevenZipPath { get; init; }
    public int FileListMaxPageSize { get; init; } = 1000;
    public int SearchResultLimit { get; init; } = 1000;
    public int SearchTimeoutSeconds { get; init; } = 30;
    public int SearchPreviewChars { get; init; } = 200;
    public int ReadRangeMaxBytes { get; init; } = 1048576;
    public int BatchMaxItems { get; init; } = 50;
    public int JobConcurrency { get; init; } = 2;
    public long ExtractMaxBytes { get; init; } = 10737418240;
    public int ArchiveSampleBytes { get; init; } = 30;
    // Accept the former schema-1 key on input only. It no longer sets policy.
    public string[] AdditionalProtectedProcessPaths
    {
        init
        {
            if (value is null || value.Any(path => string.IsNullOrWhiteSpace(path) ||
                !Path.IsPathFullyQualified(path) || path.Contains('\0')))
                throw new InvalidDataException("Invalid legacy V2 paths.");
        }
    }
    public const string FileName = "WinCon.V2.json";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        WriteIndented = true
    };

    public static V2Settings Load(string configDirectory)
    {
        var path = Path.Combine(configDirectory, FileName);
        if (new FileInfo(path).LinkTarget is not null)
            throw new InvalidDataException("Linked V2 configuration is not supported.");
        if (!File.Exists(path))
        {
            var temporary = Path.Combine(configDirectory, $".v2-{Guid.NewGuid():N}.tmp");
            try
            {
                using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(file, new V2Settings { SchemaVersion = 1 }, Options);
                    file.Flush(true);
                }
                File.Move(temporary, path, overwrite: false);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        // Common properties belong exclusively to WinCon.json. Reject any overlap,
        // including a second port, rather than choosing one version's value.
        try
        {
            using var file = File.OpenRead(path);
            var settings = JsonSerializer.Deserialize<V2Settings>(file, Options);
            if (settings is null || settings.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported V2 configuration version.");
            if (!DisplayText.IsName(settings.DisplayLanguage) ||
                settings.ProcessSampleIntervalMs is < 1000 or > 5000 ||
                settings.AppWaitTimeoutSeconds is < 1 or > (int.MaxValue / 1000) ||
                settings.MaxConcurrentRequests < 1 || settings.CaptureRetentionSeconds < 1 ||
                settings.CaptureCountLimit < 1 || settings.InputSequenceMaxSteps < 1 ||
                settings.InputSequenceTimeoutMs < 1 || settings.PostCaptureMaxDelaySeconds < 0 ||
                settings.PostCaptureMaxBytes < 1 || settings.FileListMaxPageSize < 1 || settings.SearchResultLimit < 1 ||
                settings.SearchTimeoutSeconds is < 1 or > (int.MaxValue / 1000) ||
                settings.SearchPreviewChars < 1 || settings.ReadRangeMaxBytes < 1 ||
                settings.BatchMaxItems < 1 || settings.JobConcurrency < 1 ||
                settings.ExtractMaxBytes < 1 || settings.ArchiveSampleBytes < 1 ||
                settings.SevenZipPath is { } exe && (!Path.IsPathFullyQualified(exe) ||
                    exe.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ||
                    !Path.GetFileName(exe).Equals("7z.exe", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Invalid V2 settings.");
            return settings;
        }
        catch (JsonException e)
        {
            throw new InvalidDataException($"Invalid V2 configuration at line {(e.LineNumber ?? 0) + 1}.");
        }
    }
}
