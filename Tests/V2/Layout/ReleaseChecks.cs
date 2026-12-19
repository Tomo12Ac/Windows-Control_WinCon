using System.Reflection;

// Use the published layout and settings code in a disposable child process.
// Never enter Main, start services, or bind a listener.
internal static class ReleaseChecks
{
    internal static void Run(string folder)
    {
        var run = Directory.GetParent(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))!;
        if (run.Parent?.Name != "ReleaseChecks" || !Guid.TryParseExact(run.Name, "N", out _))
            throw new InvalidOperationException("Expected an isolated release rehearsal.");
        var root = Path.Combine(run.FullName, folder);
        var bin = Path.Combine(root, "Bin");
        var config = Path.Combine(root, "Config");
        var dll = Assembly.LoadFrom(Path.Combine(bin, "WinCon.dll"));
        object? Read(string type, string method, string path) =>
            dll.GetType("WinCon." + type, throwOnError: true)!.GetMethod(method, [typeof(string)])!
                .Invoke(null, [path]);
        static int Number(object? value, string field) =>
            (int)value!.GetType().GetProperty(field)!.GetValue(value)!;

        if (folder == "candidate")
        {
            var type = dll.GetType("WinCon.WinConLayout", throwOnError: true)!;
            var layout = Activator.CreateInstance(type, root)!;
            type.GetMethod("Prepare", Type.EmptyTypes)!.Invoke(layout, null);
            var work = Path.Combine(root, "Work");
            var output = Path.Combine(root, "Data", "CommandOutput");
            if (Environment.CurrentDirectory != work || Path.TrimEndingDirectorySeparator(Path.GetTempPath()) != Path.Combine(work, "Temp") ||
                (string?)type.GetProperty("Output")!.GetValue(layout) != output || !Directory.Exists(output))
                throw new InvalidDataException("Package preparation escaped the rehearsal directory.");
        }
        var common = Read("WinConSettings", "Load", root);
        if (Number(common, "Port") != 18765 || Number(common, "RequestCountLimit") != 3141)
            throw new InvalidDataException("The original non-default settings were not loaded.");
        var extra = Path.Combine(config, "WinCon.V2.json");
        if (File.Exists(extra)) throw new InvalidDataException("Unexpected V2 settings.");
        if (folder == "restored")
        {
            if (dll.GetName().Version?.Major != 1) throw new InvalidDataException("Expected V1.");
            Console.WriteLine("PASS restored V1 reader accepted the original settings");
            return;
        }
        if (dll.GetName().Version?.Major != 2 ||
            (string?)Read("WinConLayout", "PackageRoot", bin) != root ||
            Read("WinConLayout", "PackageRoot", Path.Combine(root, "nested", "Bin")) != null)
            throw new InvalidDataException("Unexpected V2 installation root.");
        object? LoadExtra() => Read("V2Settings", "Load", config);
        if (Number(LoadExtra(), "SchemaVersion") != 1 || !File.Exists(extra))
            throw new InvalidDataException("Missing V2 defaults.");
        var initial = File.ReadAllBytes(extra);
#if CHECK_V20
        // Use the two readers side by side without loading the V2.0 server.
        File.Delete(extra);
        var old = WinCon.V2Settings.Load(config);
        byte[] saved = File.ReadAllBytes(extra);
        var migrated = LoadExtra()!;
        if (Number(migrated, "MaxConcurrentRequests") != old.MaxConcurrentRequests ||
            (string?)migrated.GetType().GetProperty("DisplayLanguage")!.GetValue(migrated) != "auto" ||
            !saved.SequenceEqual(File.ReadAllBytes(extra)))
            throw new InvalidDataException("V2.0 settings changed in V2.1.");
        File.WriteAllText(extra, """{"schema_version":1,"display_language":"Japanese"}""");
        var translated = LoadExtra()!;
        if ((string?)translated.GetType().GetProperty("DisplayLanguage")!.GetValue(translated) != "Japanese")
            throw new InvalidDataException("V2.1 language override not loaded.");
        File.WriteAllBytes(extra, saved);
        if (WinCon.V2Settings.Load(config).MaxConcurrentRequests != old.MaxConcurrentRequests ||
            !saved.SequenceEqual(File.ReadAllBytes(extra)))
            throw new InvalidDataException("V2.0 reader failed after settings restoration.");
        Console.WriteLine("PASS V2.0 original settings, V2.1 automatic/manual language, saved V2.0 settings restored");
        File.WriteAllBytes(extra, initial);
#endif
        if (Number(LoadExtra(), "MaxConcurrentRequests") != 32 || !initial.SequenceEqual(File.ReadAllBytes(extra)))
            throw new InvalidDataException("V2 defaults changed on reload.");
        const string custom = """{"schema_version":1,"max_concurrent_requests":7}""";
        File.WriteAllText(extra, custom);
        if (Number(LoadExtra(), "MaxConcurrentRequests") != 7 || File.ReadAllText(extra) != custom)
            throw new InvalidDataException("Custom V2 settings changed.");
        const string broken = """{"schema_version":1,"port":18767}""";
        File.WriteAllText(extra, broken);
        try
        {
            LoadExtra();
            throw new InvalidDataException("Conflicting sidecar accepted.");
        }
        catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
        {
            if (File.ReadAllText(extra) != broken) throw new InvalidDataException("Rejected settings changed.");
        }
        Console.WriteLine("PASS V2 package lookup, V1 settings, new defaults, reload, custom and conflicting settings");
    }
}
