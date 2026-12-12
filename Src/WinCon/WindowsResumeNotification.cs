using System.Runtime.InteropServices;

namespace WinCon;

internal sealed class WindowsResumeNotification : IDisposable
{
    private const uint CallbackRecipient = 2;
    private const uint ResumeAutomatic = 0x0012;
    private readonly ResumeCallback callback;
    private nint registration;

    private WindowsResumeNotification(Action onResume)
    {
        callback = (_, type, _) =>
        {
            if (type == ResumeAutomatic)
                onResume();
            return 0;
        };
        var subscribe = new Subscription { Callback = Marshal.GetFunctionPointerForDelegate(callback) };
        if (PowerRegisterSuspendResumeNotification(CallbackRecipient, ref subscribe, out registration) != 0)
            registration = nint.Zero;
    }

    public static WindowsResumeNotification Register(Action onResume) => new(onResume);

    public void Dispose()
    {
        if (registration != nint.Zero)
            PowerUnregisterSuspendResumeNotification(registration);
        GC.KeepAlive(callback);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ResumeCallback(nint context, uint type, nint setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct Subscription
    {
        public nint Callback;
        public nint Context;
    }

    [DllImport("PowrProf.dll")]
    private static extern uint PowerRegisterSuspendResumeNotification(uint flags, ref Subscription recipient,
        out nint registration);

    [DllImport("PowrProf.dll")]
    private static extern uint PowerUnregisterSuspendResumeNotification(nint registration);
}
