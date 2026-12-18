using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading.Channels;

namespace WinCon;

internal sealed class ListenerSupervisor(
    Func<CancellationToken, Task<ListenerBinding?>> discover,
    Func<ListenerBinding, CancellationToken, Task<IAsyncDisposable>> start,
    Action<bool, string?> log) : IAsyncDisposable
{
    private ListenerBinding? activeBinding;
    private IAsyncDisposable? activeListener;

    public async Task RefreshAsync(CancellationToken cancellationToken)
    {
        var binding = await discover(cancellationToken);
        if (binding == activeBinding)
            return;

        await DisposeAsync();
        if (binding is null)
            return;

        try
        {
            activeListener = await start(binding, cancellationToken);
            activeBinding = binding;
            log(true, null);
        }
        catch (Exception error) when (error is IOException or
            SocketException { SocketErrorCode: SocketError.AddressNotAvailable or SocketError.NetworkDown or
                SocketError.NetworkUnreachable or SocketError.NetworkReset or SocketError.AddressAlreadyInUse })
        {
            // The adapter can change between discovery and the actual bind.
            log(false, "Could not bind the Tailscale address.");
        }
    }

    public async Task RunAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        var signals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite
        });
        void OnAddressChanged(object? sender, EventArgs args) => signals.Writer.TryWrite(true);
        using var timer = new Timer(_ => signals.Writer.TryWrite(true), null, TimeSpan.Zero, interval);
        using var resume = WindowsResumeNotification.Register(() => signals.Writer.TryWrite(true));
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        try
        {
            await foreach (var _ in signals.Reader.ReadAllAsync(cancellationToken))
                await RefreshAsync(cancellationToken);
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnAddressChanged;
        }
    }

    public async ValueTask DisposeAsync()
    {
        var listener = activeListener;
        activeListener = null;
        activeBinding = null;
        if (listener is not null)
            await listener.DisposeAsync();
    }
}
