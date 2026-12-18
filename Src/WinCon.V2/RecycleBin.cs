using System.Runtime.InteropServices;

namespace WinCon;

internal static class RecycleBin
{
    // sherrors.h: the Shell may finish the move without requesting any work on descendants.
    private const int CopyEngineDontProcessChildren = 0x00270008;
    internal static bool Completed(int result, bool hasDestination, string path)
    {
        if (!hasDestination) return false;
        if (result == 0) return true;
        if (result != CopyEngineDontProcessChildren) return false;
        try { _ = File.GetAttributes(path); return false; }
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    internal static Task MoveAsync(FilePath source, CancellationToken ct)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                Move(source.Resolved, ct);
                done.SetResult();
            }
            catch (OperationCanceledException) { done.SetCanceled(ct); }
#if STAGE4_TEST
            catch (Exception error)
            {
                Console.WriteLine($"Recycle exception={error.GetType().Name} HRESULT={error.HResult:X8}");
                done.SetException(FileCall.Denied());
            }
#else
            catch (Exception) { done.SetException(FileCall.Denied()); }
#endif
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    // Invoke only the Shell's dedicated RecycleItem method. Never call RemoveItem or a delete fallback.
    private static void Move(string path, CancellationToken ct)
    {
        if (Path.GetDirectoryName(path) == null || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw FileCall.Denied();
        ShellItem? item = null, parent = null, bin = null, moved = null;
        Transfer? transfer = null;
        try
        {
            SHCreateItemFromParsingName(path, 0, typeof(ShellItem).GUID, out item);
            item.GetParent(out parent);
            parent.BindToHandler(0, new Guid("d5e346a1-f753-4932-b403-4574800e2498"), typeof(Transfer).GUID, out transfer);
            SHGetKnownFolderItem(new Guid("b7534046-3ecb-4c18-be4e-64cd4cb7d6ac"), 0, 0, typeof(ShellItem).GUID, out bin);
            ct.ThrowIfCancellationRequested();
            int result = transfer.RecycleItem(item, bin, 0, out moved);
#if STAGE4_TEST
            Console.WriteLine($"Recycle HRESULT={result:X8} target={moved != null} sourceExists={Path.Exists(path)}");
#endif
            if (!Completed(result, moved != null, path)) throw FileCall.Denied();
        }
        finally
        {
            foreach (var obj in new object?[] { moved, bin, transfer, parent, item })
                if (obj != null) Marshal.ReleaseComObject(obj);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, in Guid iid, out ShellItem item);
    [DllImport("shell32.dll", PreserveSig = false)]
    private static extern void SHGetKnownFolderItem(in Guid id, uint flags, nint token, in Guid iid, out ShellItem item);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ShellItem
    {
        void BindToHandler(nint context, in Guid handler, in Guid iid, out Transfer obj);
        void GetParent(out ShellItem parent);
    }

    [ComImport, Guid("00adb003-bde9-45c6-8e29-d09f9353e108"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface Transfer
    {
        void Advise();
        void Unadvise();
        void SetProperties();
        void OpenItem();
        void MoveItem();
        [PreserveSig] int RecycleItem(ShellItem source, ShellItem destination, uint flags, out ShellItem moved);
    }
}
