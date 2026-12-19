using System.Globalization;
using System.Windows.Forms;

namespace WinCon;

// Start the message pump on first use, independently of the HTTP listener.
// All window and notification-area resources belong to this one STA thread.
internal sealed class DesktopNotices(string language) : IAsyncDisposable
{
    private readonly object gate = new();
    private Task<Control>? dispatcher;
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool closing;
    private NoticeWindow? current;
    private ArchivePrompt? prompt;
    private DisplayText? text;
    private DisplayText Text => text ??= DisplayText.Load(Path.Combine(AppContext.BaseDirectory, "Languages"),
        language, CultureInfo.CurrentUICulture);

    private Task<Control> Dispatcher()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(closing, this);
            if (dispatcher != null) return dispatcher;
            var started = new TaskCompletionSource<Control>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    using var owner = new Control();
                    _ = owner.Handle;
                    started.SetResult(owner);
                    Application.Run();
                }
                catch (Exception ex) { started.TrySetException(ex); }
                finally
                {
                    try
                    {
                        prompt?.Close();
                        current?.Dispose();
                    }
                    finally { ended.TrySetResult(); }
                }
            }) { Name = "WinCon notifications", IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            return dispatcher = started.Task;
        }
    }

    public async Task<NoticeResult> ShowAsync(Notice notice, CancellationToken token)
    {
        var owner = await Dispatcher();
        return await owner.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (WindowsSession.GetState() != "ready") return NoticeResult.Locked;
            if (notice.Mode == "windows")
            {
                if (!WindowsToast.Show(notice)) return NoticeResult.Disabled;
            }
            else
            {
                if (current is { IsDisposed: false } || prompt != null) return NoticeResult.Busy;
                var popup = new NoticeWindow(Text, notice.Title, notice.Body, notice.Seconds);
                popup.FormClosed += (_, _) => current = null;
                try { popup.Show(); current = popup; }
                catch { popup.Dispose(); throw; }
            }
            return NoticeResult.Accepted;
        });
    }

    internal async Task<string?> AskAsync(FileCall call, CancellationToken token)
    {
        var owner = await Dispatcher();
        var reply = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = await owner.InvokeAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (WindowsSession.GetState() != "ready")
                throw new FileApiError("locked", "The interactive session is not ready.");
            if (prompt != null || current is { IsDisposed: false })
                throw new FileApiError("busy", "Another WinCon dialog is already open.");
            var dialog = new ArchivePrompt(Text, call.Required("path"), call.Required("destination"),
                call.Op == "compress", call.Flag("delete_source"));
            dialog.FormClosed += (_, _) =>
            {
                prompt = null;
                reply.TrySetResult(dialog.Value);
            };
            prompt = dialog;
            try { dialog.Show(); }
            catch { prompt = null; dialog.Dispose(); throw; }
            return dialog;
        });
        using var registration = token.Register(() =>
        {
            // Address this particular window. A late cancellation must never close its successor.
            try { owner.BeginInvoke(() => { if (!window.IsDisposed) window.Close(); }); }
            catch (InvalidOperationException) { reply.TrySetCanceled(token); }
        });
        var value = await reply.Task;
        token.ThrowIfCancellationRequested();
        return value;
    }

#if WINCON_VALIDATION
    internal async Task InspectPromptAsync(Action<ArchivePrompt> inspect) =>
        await (await Dispatcher()).InvokeAsync(() =>
            inspect(prompt ?? throw new InvalidOperationException("No archive prompt")));

    internal async Task<bool> HasPromptAsync() =>
        await (await Dispatcher()).InvokeAsync(() => prompt is { Visible: true });
    internal async Task<bool> HasPopupAsync() =>
        await (await Dispatcher()).InvokeAsync(() => current is { Visible: true });
#endif

    public async ValueTask DisposeAsync()
    {
        Task<Control>? pending;
        lock (gate) { closing = true; pending = dispatcher; }
        if (pending is null) return;
        try
        {
            var owner = await pending;
            if (!owner.IsDisposed) await owner.InvokeAsync(Application.ExitThread);
        }
        catch (InvalidOperationException) when (ended.Task.IsCompleted) { }
        finally { await ended.Task; }
    }
}
