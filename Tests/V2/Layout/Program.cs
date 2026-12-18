using WinCon;

if (args is ["--release", "candidate" or "restored"])
{
    ReleaseChecks.Run(args[1]);
    return;
}

var root = Path.GetFullPath(args.Single());
var layout = new DevelopmentLayout();
if (layout.Root != root || layout.Config != Path.Combine(root, "Config") ||
    layout.Logs != Path.Combine(root, "Logs") || layout.Output != Path.Combine(root, "Data", "CommandOutput") ||
    layout.Work != Path.Combine(root, "Work") || layout.Temp != Path.Combine(root, "Work", "Temp") ||
    Environment.CurrentDirectory != layout.Work || Path.TrimEndingDirectorySeparator(Path.GetTempPath()) != layout.Temp)
    throw new Exception("Development storage is not isolated.");

foreach (var directory in new[] { layout.Config, layout.Logs, layout.Work, layout.Output, layout.Temp })
{
    var marker = Path.Combine(directory, Guid.NewGuid().ToString("N"));
    using var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 4096,
        FileOptions.DeleteOnClose);
    stream.WriteByte(1);
}
Console.WriteLine("PASS config, log, current directory, output and OS temp paths and writes");

var bin = Path.Combine(root, "Bin");
var template = Path.Combine(layout.Config, "WinCon.example.json");
if (WinConLayout.PackageRoot(bin) != null) throw new Exception("Inherited a parent's template.");
using (new FileStream(template, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 4096, FileOptions.DeleteOnClose))
{
    if (WinConLayout.PackageRoot(bin) != root || WinConLayout.PackageRoot(Path.Combine(root, "copy", "Bin")) != null)
        throw new Exception("Package discovery must only use the sibling Config directory.");
}
Console.WriteLine("PASS package-local template, no parent fallback");

var name = DevelopmentLayout.InstanceName(layout.Config, DevelopmentLayout.Port);
var alias = DevelopmentLayout.InstanceName(layout.Config.ToLowerInvariant() + @"\.", DevelopmentLayout.Port);
var otherPort = DevelopmentLayout.InstanceName(layout.Config, DevelopmentLayout.Port + 1);
var otherConfig = DevelopmentLayout.InstanceName(Path.Combine(root, "OtherConfig"), DevelopmentLayout.Port);
if (name != alias || name == otherPort || name == otherConfig || name == @"Local\MuseControl.WinCon.Main")
    throw new Exception("Instance key mismatch.");
using var primary = new Mutex(true, name, out var created);
using var duplicate = new Mutex(false, alias, out var second);
using var independent = new Mutex(false, otherConfig, out var third);
using var another = new Mutex(false, otherPort, out var fourth);
if (!created || second || !third || !fourth)
    throw new Exception("OS mutex identities differ from expected.");
primary.ReleaseMutex();
Console.WriteLine("PASS mutex equivalence, distinct ports and distinct configuration paths");
