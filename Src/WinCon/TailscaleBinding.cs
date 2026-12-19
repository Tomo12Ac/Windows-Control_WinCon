using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

namespace WinCon;

internal sealed record ListenerBinding(IPAddress Address, string? DnsName, string AdapterId)
{
    public bool Allows(HostString host, int port)
    {
        if (host.Value is not { Length: > 0 } rawHost)
            return false;
        var hostName = host.Host;
        if (rawHost.Length != hostName.Length && host.Port != port)
            return false;
        var name = hostName.EndsWith('.') ? hostName[..^1] : hostName;
        if (string.Equals(name, Address.ToString(), StringComparison.Ordinal))
            return true;
        if (DnsName is null)
            return false;
        return string.Equals(name, DnsName, StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, DnsName.Split('.')[0], StringComparison.OrdinalIgnoreCase);
    }
}

internal static class TailscaleBinding
{
    public static bool IsTailscaleIPv4(IPAddress? address)
    {
        if (address?.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && (bytes[1] & 0xc0) == 64;
    }

    internal static string ClientPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        "Tailscale", "tailscale.exe");

    public static async Task<ListenerBinding?> DiscoverAsync(CancellationToken cancellationToken)
    {
        var executable = ClientPath;
        if (!File.Exists(executable))
            return null;

        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add("status");
        start.ArgumentList.Add("--json");
        start.ArgumentList.Add("--peers=false");

        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return null;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync(deadline.Token);
                var stderr = process.StandardError.ReadToEndAsync(deadline.Token);
                await process.WaitForExitAsync(deadline.Token);
                await Task.WhenAll(stdout, stderr);
                return process.ExitCode == 0 ? FindLocalBinding(await stdout) : null;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited)
                    process.Kill();
                cancellationToken.ThrowIfCancellationRequested();
                return null;
            }
        }
        catch (Exception error) when (error is Win32Exception or IOException or
            JsonException or NetworkInformationException or InvalidOperationException)
        {
            return null;
        }
    }

    private static ListenerBinding? FindLocalBinding(string json)
    {
        using var document = JsonDocument.Parse(json);
        var status = document.RootElement;
        if (!status.TryGetProperty("BackendState", out var backend) || backend.GetString() != "Running" ||
            !status.TryGetProperty("Self", out var self) || self.ValueKind != JsonValueKind.Object ||
            !self.TryGetProperty("TailscaleIPs", out var addresses) || addresses.ValueKind != JsonValueKind.Array)
            return null;

        var dnsName = self.TryGetProperty("DNSName", out var dns)
            ? dns.GetString()?.TrimEnd('.').ToLowerInvariant()
            : null;
        if (Uri.CheckHostName(dnsName) != UriHostNameType.Dns)
            dnsName = null;

        foreach (var value in addresses.EnumerateArray())
        {
            if (!IPAddress.TryParse(value.GetString(), out var address) || !IsTailscaleIPv4(address))
                continue;
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up ||
                    !adapter.Description.StartsWith("Tailscale Tunnel", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (adapter.GetIPProperties().UnicastAddresses.Any(entry => entry.Address.Equals(address)))
                    return new ListenerBinding(address, dnsName, adapter.Id);
            }
        }
        return null;
    }
}
