namespace WinCon;

internal class WinConLayout(string root)
{
    public string Root { get; } = root;
    public string Config => Path.Combine(Root, "Config");
    public string Logs => Path.Combine(Root, "Logs");
    public string Output => Path.Combine(Root, "Data", "CommandOutput");
    public string Work => Path.Combine(Root, "Work");
    public string Temp => Path.Combine(Work, "Temp");

    // A staging copy with a missing template must not inherit a parent's running installation.
    public static string? PackageRoot(string binDirectory)
    {
        var bin = new DirectoryInfo(binDirectory);
        if (!bin.Name.Equals("Bin", StringComparison.OrdinalIgnoreCase) || bin.Parent is not { } package)
            return null;
        return File.Exists(Path.Combine(package.FullName, "Config", "WinCon.example.json")) ? package.FullName : null;
    }

    public void Prepare()
    {
        foreach (var path in new[] { Root, Path.Combine(Root, "Bin"), Config, Logs,
                                      Path.Combine(Root, "Data"), Output, Work, Temp })
        {
            if (Directory.CreateDirectory(path).Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("WinCon directories must not be links.");
        }
        Environment.CurrentDirectory = Work;
        Environment.SetEnvironmentVariable("TEMP", Temp);
        Environment.SetEnvironmentVariable("TMP", Temp);
    }
}
