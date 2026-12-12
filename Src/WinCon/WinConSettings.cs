using System.Text.Json;
using System.Text.Json.Serialization;

namespace WinCon;

internal sealed class WinConSettings
{
    public required int Port { get; init; }
    public required int RebindIntervalSeconds { get; init; }
    public required int CommandConcurrency { get; init; }
    public required int CommandTimeoutSeconds { get; init; }
    public required int JobMaxRuntimeSeconds { get; init; }
    public required int JobRetentionSeconds { get; init; }
    public required int JobCountLimit { get; init; }
    public required int CommandResponseBytes { get; init; }
    public required long JobOutputBytes { get; init; }
    public required long OutputDirectoryBytes { get; init; }
    public required int OutputRetentionDays { get; init; }
    public required int RequestRetentionSeconds { get; init; }
    public required int RequestCountLimit { get; init; }
    public required int FileTransferConcurrency { get; init; }
    public required long FileTransferBytes { get; init; }
    public required int FileTransferIdleSeconds { get; init; }
    public required string[] ExcludedPaths { get; init; }
    public required int UiElementLimit { get; init; }
    public required int UiDepthLimit { get; init; }
    public required int UiTimeoutSeconds { get; init; }
    public required int ShutdownGraceSeconds { get; init; }

    public static string FindInstallation()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Config", "WinCon.example.json")))
                return directory.FullName;
        }
        throw new InvalidOperationException("Config/WinCon.example.json was not found.");
    }

    public static WinConSettings Load(string installation)
    {
        var configDirectory = Path.Combine(installation, "Config");
        var config = Path.Combine(configDirectory, "WinCon.json");
        if (!File.Exists(config))
        {
            var temporary = Path.Combine(configDirectory, $".wincon-{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(Path.Combine(configDirectory, "WinCon.example.json"), temporary);
                File.Move(temporary, config);
            }
            finally
            {
                File.Delete(temporary);
            }
        }

        WinConSettings? settings;
        try
        {
            using var stream = File.OpenRead(config);
            settings = JsonSerializer.Deserialize<WinConSettings>(stream, new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
                AllowDuplicateProperties = false
            });
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"Invalid configuration JSON at line {(error.LineNumber ?? 0) + 1}.");
        }

        if (settings is null)
            throw new InvalidDataException("Configuration must be a JSON object.");

        settings.Validate(installation);
        return settings;
    }

    private void Validate(string installation)
    {
        Check(Port is >= 1 and <= 65535, "port");
        Check(RebindIntervalSeconds > 0, "rebind_interval_seconds");
        Check(CommandConcurrency > 0, "command_concurrency");
        Check(CommandTimeoutSeconds > 0 && CommandTimeoutSeconds <= JobMaxRuntimeSeconds, "command_timeout_seconds");
        Check(JobRetentionSeconds > 0, "job_retention_seconds");
        Check(JobCountLimit > 0, "job_count_limit");
        Check(CommandResponseBytes > 0, "command_response_bytes");
        Check(JobOutputBytes > 0, "job_output_bytes");
        Check(OutputDirectoryBytes > 0, "output_directory_bytes");
        Check(OutputRetentionDays > 0, "output_retention_days");
        Check(RequestRetentionSeconds > 0, "request_retention_seconds");
        Check(RequestCountLimit > 0, "request_count_limit");
        Check(FileTransferConcurrency > 0, "file_transfer_concurrency");
        Check(FileTransferBytes > 0, "file_transfer_bytes");
        Check(FileTransferIdleSeconds > 0, "file_transfer_idle_seconds");
        Check(UiElementLimit > 0, "ui_element_limit");
        Check(UiDepthLimit > 0, "ui_depth_limit");
        Check(UiTimeoutSeconds > 0, "ui_timeout_seconds");
        Check(ShutdownGraceSeconds is >= 10 and <= 600, "shutdown_grace_seconds");
        Check(ExcludedPaths is not null && ExcludedPaths.All(path => IsValidPath(path, installation)),
            "excluded_paths");
    }

    private static bool IsValidPath(string path, string installation)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        try
        {
            _ = Path.GetFullPath(path, installation);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Check(bool valid, string name)
    {
        if (!valid)
            throw new InvalidDataException($"Invalid value for {name}.");
    }
}
