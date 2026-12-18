using Microsoft.Win32.SafeHandles;
using System.Buffers;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WinCon;

internal sealed record ProcessPoint(int Id, long? Birth, long? Cpu, long Tick,
    string? Name = null, long? Working = null, long? Private = null);
internal sealed record ProcessValue(int Id, long? Birth, string? Name, double? Cpu, double? Gpu,
    string? GpuId, string? Engine, long? Working, long? Private);
internal sealed record Measurement(DateTime SampledAt, long Interval, ProcessValue[] Values);

[Flags]
internal enum Metrics { Cpu = 1, Gpu = 2, Memory = 4, All = Cpu | Gpu | Memory }

internal static class ProcessSampling
{
    // Share only scratch space. Each call asks Windows about the handle being sampled.
    internal static string? ImagePath(SafeProcessHandle handle)
    {
        int length = 32768;
        char[] path = ArrayPool<char>.Shared.Rent(length);
        try
        {
            return QueryFullProcessImageNameW(handle, 0, path, ref length)
                ? new string(path, 0, length) : null;
        }
        finally { ArrayPool<char>.Shared.Return(path, clearArray: true); }
    }

    internal static string? ImageName(SafeProcessHandle handle) =>
        ImagePath(handle) is { } path ? Path.GetFileNameWithoutExtension(path) : null;

    internal static string? Aumid(SafeProcessHandle handle)
    {
        uint length = 512;
        var id = new System.Text.StringBuilder((int)length);
        int result = GetApplicationUserModelId(handle, ref length, id);
        if (result == 122 && length > 512) // ERROR_INSUFFICIENT_BUFFER
        {
            id = new System.Text.StringBuilder((int)length);
            result = GetApplicationUserModelId(handle, ref length, id);
        }
        return result == 0 && id.Length > 0 ? id.ToString() : null;
    }

    internal static ProcessPoint? Read(int pid, bool details, bool memory = true)
    {
        using var h = OpenProcess(0x1000, false, pid);
        if (h.IsInvalid) return Marshal.GetLastPInvokeError() == 87 ? null : new(pid, null, null, 0);
        long tick = Stopwatch.GetTimestamp();
        bool valid = GetProcessTimes(h, out var birth, out long exit, out long kernel, out long user);
        tick += (Stopwatch.GetTimestamp() - tick) / 2;
        if (valid && exit != 0) return null;
        string? name = null;
        long? working = null, priv = null;
        if (details)
        {
            name = ImageName(h);
            var mem = new Memory { Size = (uint)Marshal.SizeOf<Memory>() };
            if (memory && K32GetProcessMemoryInfo(h, ref mem, mem.Size))
            {
                working = (long)mem.Working;
                priv = (long)mem.Private;
            }
        }
        return new(pid, valid ? birth : null, valid ? kernel + user : null, tick, name, working, priv);
    }

    private static Dictionary<int, ProcessPoint> Snapshot(int[]? only, bool details, bool memory, CancellationToken cancel)
    {
        if (only == null)
        {
            var ids = new int[1024];
            while (true)
            {
                if (!K32EnumProcesses(ids, ids.Length * 4, out int length)) throw new IOException("Process enumeration failed.");
                if (length < ids.Length * 4) { only = ids[..(length / 4)]; break; }
                ids = new int[checked(ids.Length * 2)];
            }
        }
        Dictionary<int,ProcessPoint> points = [];
        foreach (int pid in only)
        {
            cancel.ThrowIfCancellationRequested();
            if (pid > 0 && Read(pid, details, memory) is { } p) points[pid] = p;
        }
        return points;
    }

    internal static ProcessValue Combine(ProcessPoint? before, ProcessPoint after, uint cores, GpuReading[]? engines)
    {
        double? cpu = null;
        GpuReading? peak = null;
        if (before?.Birth != null && before.Birth == after.Birth)
        {
            if (cores != 0 && after.Tick > before.Tick && after.Cpu - before.Cpu is long delta && delta >= 0)
                cpu = Math.Min(100, 100d * delta / TimeSpan.TicksPerSecond /
                    Stopwatch.GetElapsedTime(before.Tick, after.Tick).TotalSeconds / cores);
            peak = GpuCounters.Peak(engines);
        }
        return new(after.Id, after.Birth, after.Name, cpu, peak?.Percent, peak?.Engine.Id,
            peak?.Engine.Type, after.Working, after.Private);
    }

    // For a selected PID, only the initial handle's data is attributable if a later
    // observation cannot be matched. A confirmed replacement is not the requested PID.
    internal static ProcessValue? Selected(ProcessPoint original, ProcessPoint? last,
        uint cores, GpuReading[]? engines)
    {
        if (last == null || original.Id != last.Id) return null;
        if (original.Birth == null || last.Birth == null) return Combine(null, original, 0, null);
        if (original.Birth != last.Birth) return null;
        return Combine(original, last, cores, engines);
    }

    // The optional callbacks are used only by the offline reference fixture.
    internal static async Task<Measurement> CollectAsync(int interval, int[]? only, Metrics metrics,
        CancellationToken cancel, ProcessPoint? selected = null, Action<int>? reference = null,
        Action<ProcessPoint,ProcessPoint,GpuCounters,GpuReading[]>? inspect = null)
    {
        cancel.ThrowIfCancellationRequested();
        bool memory = metrics.HasFlag(Metrics.Memory);
        bool cpu = metrics.HasFlag(Metrics.Cpu);
        if (metrics == Metrics.Memory)
        {
            if (selected != null) return new(DateTime.UtcNow, 0, [Combine(null, selected, 0, null)]);
            var points = Snapshot(only, true, true, cancel);
            return new(DateTime.UtcNow, 0, points.Values.Select(p => Combine(null, p, 0, null)).ToArray());
        }

        uint cores = cpu ? GetActiveProcessorCount(0xffff) : 0;
        long start = selected is { Tick: > 0 } ? selected.Tick : Stopwatch.GetTimestamp();
        reference?.Invoke(0);
        var first = selected == null ? Snapshot(only, false, false, cancel) : null;

        using var counters = metrics.HasFlag(Metrics.Gpu) ? new GpuCounters(only is { Length: 1 } ? only[0] : null) : null;
        counters?.Begin();
        await Task.Delay(interval, cancel).ConfigureAwait(false);
        reference?.Invoke(1);
        var gpus = counters?.End() ?? [];
        var last = Snapshot(only, true, memory, cancel);
        var result = DateTime.UtcNow;
        long elapsed = (long)Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        if (cpu && cores != GetActiveProcessorCount(0xffff)) cores = 0;
        List<ProcessValue> values = [];
        foreach (var (pid, point) in last)
        {
            var previous = selected ?? first?.GetValueOrDefault(pid);
            gpus.TryGetValue(pid, out var readings);
            if (previous != null && counters != null) inspect?.Invoke(previous, point, counters, readings ?? []);
            var value = selected != null ? Selected(selected, point, cores, readings)
                                         : Combine(previous, point, cores, readings);
            if (value != null) values.Add(value);
        }
        return new(result, elapsed, values.ToArray());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Memory
    {
        public uint Size, Faults;
        public nuint PeakWorking, Working, PeakPaged, Paged, PeakNonPaged, NonPaged, PageFile, PeakPageFile, Private;
    }

    [DllImport("kernel32")] private static extern uint GetActiveProcessorCount(ushort group);
    [DllImport("kernel32")] private static extern bool K32EnumProcesses([Out] int[] ids, int bytes, out int length);
    [DllImport("kernel32")] private static extern bool K32GetProcessMemoryInfo(SafeProcessHandle h, ref Memory m, uint bytes);
    [DllImport("kernel32", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(int access, bool inherit, int pid);
    [DllImport("kernel32")] private static extern bool GetProcessTimes(SafeProcessHandle h, out long creation,
        out long exit, out long kernel, out long user);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle h, int flags, [Out] char[] path, ref int length);
    [DllImport("kernel32", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetApplicationUserModelId(SafeProcessHandle h, ref uint length,
        System.Text.StringBuilder id);
}
