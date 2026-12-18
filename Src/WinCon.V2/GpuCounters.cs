using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace WinCon;

internal readonly record struct Engine(ulong Luid, int Physical, int Number, string Type)
{
    public string Id => $"LUID-{Luid >> 32:X8}-{(uint)Luid:X8}-phys{Physical}";
}

internal sealed record GpuReading(Engine Engine, double Percent, long Time);
internal sealed class GpuCounters : IDisposable
{
    private nint query, counter;
    private readonly Dictionary<int,Dictionary<Engine,long>> first = [];
    private readonly HashSet<(int Pid, Engine Key)> invalid = [];
    private static readonly Regex Pattern = new(
        @"^pid_(\d+)_luid_0x([0-9a-fA-F]+)_0x([0-9a-fA-F]+)_phys_(\d+)_eng_(\d+)_engtype_(.+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public GpuCounters(int? only)
    {
        var instance = only == null ? "*" : $"pid_{only}_*";
        if (PdhOpenQueryW(0, 0, out query) != 0 ||
            PdhAddEnglishCounterW(query, $@"\GPU Engine({instance})\Utilization Percentage", 0, out counter) != 0)
            Dispose();
    }

    internal static bool TryKey(string name, out int pid, out Engine engine)
    {
        engine = default;
        pid = 0;
        var g = Pattern.Match(name).Groups;
        if (!int.TryParse(g[1].Value, out pid) ||
            !uint.TryParse(g[2].Value, NumberStyles.HexNumber, null, out uint hi) ||
            !uint.TryParse(g[3].Value, NumberStyles.HexNumber, null, out uint lo) ||
            !int.TryParse(g[4].Value, out int phys) || !int.TryParse(g[5].Value, out int index)) return false;
        engine = new(((ulong)hi << 32) | lo, phys, index, g[6].Value);
        return true;
    }

    public void Begin()
    {
        if (query == 0) return;
        if (PdhCollectQueryData(query) != 0 || !ReadRaw(first)) Dispose();
    }

    private bool ReadRaw(Dictionary<int,Dictionary<Engine,long>> dest)
    {
        return ReadArray(true, (pid, key, p) =>
        {
            var item = Marshal.PtrToStructure<RawItem>(p);
            long stamp = (long)item.High << 32 | item.Low;
            if (!dest.TryGetValue(pid, out var values)) dest[pid] = values = [];
            if (item.Status > 1 || stamp <= 0 || !values.TryAdd(key, stamp)) invalid.Add((pid, key));
        });
    }

    public Dictionary<int, GpuReading[]> End()
    {
        Dictionary<int, GpuReading[]> output = [];
        Dictionary<int,Dictionary<Engine,long>> last = [];
        Dictionary<int,Dictionary<Engine,double>> measured = [];
        if (query == 0 || PdhCollectQueryData(query) != 0 || !ReadRaw(last)) return output;
        if (!ReadArray(false, (pid, key, p) =>
        {
            var item = Marshal.PtrToStructure<FormattedItem>(p);
            if (!measured.TryGetValue(pid, out var values)) measured[pid] = values = [];
            if (item.Status > 1 || !double.IsFinite(item.Value) || item.Value is < 0 or > 100 ||
                !values.TryAdd(key, item.Value)) invalid.Add((pid, key));
        })) return output;
        foreach (var (pid, values) in measured)
        {
            if (!first.TryGetValue(pid, out var start) || !last.TryGetValue(pid, out var finish)) continue;
            // Each engine needs its own valid pair. Other engines may appear or disappear.
            var valid = ValidReadings(pid, start, finish, values, invalid);
            if (valid.Length != 0) output[pid] = valid;
        }
        return output;
    }

    internal static GpuReading[] ValidReadings(int pid, Dictionary<Engine,long> start,
        Dictionary<Engine,long> finish, Dictionary<Engine,double> values, HashSet<(int,Engine)> invalid) =>
        values.Where(x => !invalid.Contains((pid, x.Key)) &&
                start.TryGetValue(x.Key, out long a) && finish.TryGetValue(x.Key, out long b) && b > a)
            .Select(x => new GpuReading(x.Key, x.Value, finish[x.Key])).ToArray();

    internal long FirstTime(int pid, Engine key) => first[pid][key];

    internal static GpuReading? Peak(IEnumerable<GpuReading>? values) => values?.OrderByDescending(x => x.Percent)
        .ThenBy(x => x.Engine.Luid).ThenBy(x => x.Engine.Physical).ThenBy(x => x.Engine.Number)
        .ThenBy(x => x.Engine.Type, StringComparer.Ordinal).FirstOrDefault();

    private bool ReadArray(bool raw, Action<int,Engine,nint> visit)
    {
        const uint DoubleUncapped = 0x8200;
        uint size = 0, count = 0;
        uint Read(nint p) => raw ? PdhGetRawCounterArrayW(counter, ref size, out count, p)
            : PdhGetFormattedCounterArrayW(counter, DoubleUncapped, ref size, out count, p);
        int stride = raw ? Marshal.SizeOf<RawItem>() : Marshal.SizeOf<FormattedItem>();
        if (Read(0) != 0x800007D2 || size is 0 or > 64 * 1024 * 1024) return false;
        int capacity = (int)size;
        var buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            if (Read(buffer) != 0 || (long)count * stride > capacity) return false;
            for (int i = 0; i < count; ++i)
            {
                var ptr = buffer + stride * i;
                string? name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(ptr));
                if (name == "_Total") continue;
                if (name == null || !TryKey(name, out int pid, out var key)) continue;
                visit(pid, key, ptr);
            }
            return true;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public void Dispose()
    {
        if (query != 0) PdhCloseQuery(query);
        query = 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawItem { public nint Name; public uint Status, Low, High; public long Value, Second; public uint Count; }
    [StructLayout(LayoutKind.Sequential)]
    private struct FormattedItem { public nint Name; public uint Status; public double Value; }
    [DllImport("pdh")] private static extern uint PdhOpenQueryW(nint source, nint data, out nint query);
    [DllImport("pdh", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(nint query, string path, nint data, out nint counter);
    [DllImport("pdh")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh")] private static extern uint PdhCloseQuery(nint query);
    [DllImport("pdh")] private static extern uint PdhGetRawCounterArrayW(nint counter, ref uint size, out uint count, nint data);
    [DllImport("pdh")] private static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref uint size, out uint count, nint data);
}
