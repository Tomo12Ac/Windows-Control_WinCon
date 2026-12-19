using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Xml.Linq;

namespace WinCon;

// The Windows Runtime ABI is part of Windows. Use only activation, XML loading and
// notification submission. There is no click handler, external command or COM server.
internal static class WindowsToast
{
    internal const string AppId = "WinCon.Desktop";
    private const string Manager = "Windows.UI.Notifications.ToastNotificationManager";
    private const string Registration = @"Software\Classes\AppUserModelId\" + AppId;
    private static readonly Lazy<bool> registered = new(() =>
    {
        using var key = Registry.CurrentUser.CreateSubKey(Registration);
        if (!Equals(key.GetValue("DisplayName"), "WinCon")) key.SetValue("DisplayName", "WinCon");
        // A stub identifier allows Windows to retain a passive desktop toast.
        // Deliberately no CLSID server or launch command is registered.
        if (key.GetValue("CustomActivator") == null)
            key.SetValue("CustomActivator", "{5EB8940C-5BC3-4580-8BC3-4321587D0444}");
        return true;
    });

    internal static string Content(Notice message) =>
        new XElement("toast", new XElement("visual",
            new XElement("binding", new XAttribute("template", "ToastGeneric"),
                new XElement("text", message.Title), new XElement("text", message.Body))))
            .ToString(SaveOptions.DisableFormatting);

    internal static bool Show(Notice message)
    {
        _ = registered.Value;
        using var apartment = new Apartment();
        using var app = new HString(AppId);
        using var manager = Factory(Manager, "50ac103f-d235-4598-bbef-98fe4d1a3ad4");
        using var notifier = manager.GetWithArgument(1, app.Handle); // CreateToastNotifierWithId
        // A new application may have no per-user notification settings until its first delivery.
        var hr = notifier.Method<ReadInt>(2)(notifier.Handle, out var setting);
        if (hr != unchecked((int)0x80070490)) // HRESULT_FROM_WIN32(ERROR_NOT_FOUND)
        {
            Marshal.ThrowExceptionForHR(hr);
            if (setting != 0) return false;
        }
        using var xmlName = new HString("Windows.Data.Xml.Dom.XmlDocument");
        Marshal.ThrowExceptionForHR(RoActivateInstance(xmlName.Handle, out var instance));
        using var doc = new Com(instance);
        using var loader = doc.Query("6cd0e74e-ee65-4489-9ebf-ca43e87ba637"); // IXmlDocumentIO
        using var xml = new HString(Content(message));
        Marshal.ThrowExceptionForHR(loader.Method<Call>(0)(loader.Handle, xml.Handle)); // LoadXml
        using var document = doc.Query("f7f3a506-1e87-42d6-bcfb-b8c809fa5494"); // IXmlDocument
        using var factory = Factory("Windows.UI.Notifications.ToastNotification", "04124b20-82c6-4229-b109-fd9ed4662b53");
        using var toast = factory.GetWithArgument(0, document.Handle);
        Marshal.ThrowExceptionForHR(notifier.Method<Call>(0)(notifier.Handle, toast.Handle)); // Show
        return true;
    }

#if WINCON_VALIDATION
    // Count only the entries for our application. No notification contents are read.
    internal static int HistoryCount()
    {
        using var apartment = new Apartment();
        using var manager = Factory(Manager, "7ab93c52-0e48-4750-ba9d-1a4113981847");
        Marshal.ThrowExceptionForHR(manager.Method<GetObject>(0)(manager.Handle, out var value));
        using var history = new Com(value);
        using var list = history.Query("3bc3d253-2f31-4092-9129-8ad5abf067da");
        using var id = new HString(AppId);
        using var view = list.GetWithArgument(1, id.Handle); // GetHistoryWithId
        Marshal.ThrowExceptionForHR(view.Method<ReadInt>(1)(view.Handle, out int count)); // IVectorView.Size
        return count;
    }
    private delegate int GetObject(nint self, out nint result);
#endif

    private sealed class Apartment : IDisposable
    {
        internal Apartment() => Marshal.ThrowExceptionForHR(RoInitialize(
            Thread.CurrentThread.GetApartmentState() == ApartmentState.STA ? 0u : 1u));
        public void Dispose() => RoUninitialize();
    }

    private sealed class HString : IDisposable
    {
        public readonly nint Handle;
        internal HString(string value) =>
            Marshal.ThrowExceptionForHR(WindowsCreateString(value, (uint)value.Length, out Handle));
        public void Dispose() => WindowsDeleteString(Handle);
    }

    private sealed class Com(nint handle) : IDisposable
    {
        internal nint Handle { get; } = handle != 0 ? handle : throw new InvalidOperationException();
        internal Com Query(string id)
        {
            var iid = new Guid(id);
            Marshal.ThrowExceptionForHR(Marshal.QueryInterface(Handle, in iid, out var result));
            return new(result);
        }

        // Each interface starts with IUnknown (3 slots) and IInspectable (3 slots).
        internal T Method<T>(int index) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(Handle), (6 + index) * nint.Size));

        internal Com GetWithArgument(int index, nint argument)
        {
            Marshal.ThrowExceptionForHR(Method<Create>(index)(Handle, argument, out var result));
            return new(result);
        }

        public void Dispose() => Marshal.Release(Handle);
    }

    private static Com Factory(string name, string id)
    {
        using var type = new HString(name);
        var iid = new Guid(id);
        Marshal.ThrowExceptionForHR(RoGetActivationFactory(type.Handle, in iid, out var factory));
        return new(factory);
    }

    private delegate int Call(nint self, nint argument);
    private delegate int Create(nint self, nint argument, out nint result);
    private delegate int ReadInt(nint self, out int result);

    [DllImport("combase.dll")] private static extern int RoInitialize(uint type);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoActivateInstance(nint name, out nint instance);
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(nint name, in Guid iid, out nint factory);
    [DllImport("combase.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WindowsCreateString(string source, uint length, out nint value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(nint value);
}
