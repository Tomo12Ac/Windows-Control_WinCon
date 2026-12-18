using System.Security.Cryptography;
using System.Text;

namespace WinCon;

internal sealed class DevelopmentLayout : WinConLayout
{
    internal const int Port = 18767;

    public DevelopmentLayout() : base(FindRoot()) => Prepare();

    private static string FindRoot()
    {
        // Never search parent directories for a V1 template or fall back to production.
        var bin = new DirectoryInfo(AppContext.BaseDirectory);
        if (bin.Name != "Bin" || bin.Parent is not { Name: "Bin-V2" } root)
            throw new InvalidOperationException("Run the stage 1 build from Bin-V2/Bin.");
        return root.FullName;
    }

    public static string InstanceName(string configDirectory, int port)
    {
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configDirectory)).ToUpperInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return $@"Local\MuseControl.WinCon.V2.{port}.{hash}";
    }
}
