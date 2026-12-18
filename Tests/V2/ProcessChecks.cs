using System.Diagnostics;
namespace WinCon;

internal static class ProcessChecks
{
    public static int Run()
    {
        static void Check(bool ok) { if (!ok) throw new Exception("Unexpected sample calculation"); }
        var a = new ProcessPoint(1,101,0,0);
        var b = new ProcessPoint(1,101,10000000,Stopwatch.Frequency);
        GpuReading[] values =
        [
            new(new(2,0,0,"copy"),12,1),
            new(new(1,1,0,"3D"),12,1),
            new(new(1,0,5,"video"),12,1),
            new(new(1,0,4,"copy"),12,1)
        ];
        var m = ProcessSampling.Combine(a,b,16,values);
        Check(m.Cpu==6.25 && m.Gpu==12 && m.GpuId=="LUID-00000000-00000001-phys0" && m.Engine=="copy");
        Check(ProcessSampling.Combine(a,b,0,values) is { Cpu:null, Gpu:12 });
        Check(ProcessSampling.Combine(a,b,16,null) is { Cpu:6.25, Gpu:null, GpuId:null, Engine:null });
        Check(ProcessSampling.Combine(a,b with {Cpu=0},16,[values[0] with {Percent=0}]) is { Cpu:0, Gpu:0 });
        foreach (var birth in new long?[] {102,null})
            Check(ProcessSampling.Combine(a,b with { Birth=birth },16,values) is { Cpu:null, Gpu:null });
        var original = a with { Name="original", Working=123 };
        var unknown = b with { Birth=null, Name="other", Working=777, Private=900 };
        Check(ProcessSampling.Selected(original, unknown, 16, values) is
            { Name:"original", Birth:101, Working:123, Private:null, Cpu:null, Gpu:null });
        Check(ProcessSampling.Selected(original with { Birth=null }, b, 16, values) is
            { Name:"original", Birth:null, Working:123, Cpu:null, Gpu:null });
        Check(ProcessSampling.Selected(original, b with { Birth=102 }, 16, values) == null);
        var good = values[0].Engine;
        var invalid = values[1].Engine;
        var late = values[2].Engine;
        var partial = GpuCounters.ValidReadings(1, new() { [good]=1, [invalid]=1 },
            new() { [good]=2, [invalid]=2, [late]=2 }, new() { [good]=0, [invalid]=70, [late]=80 },
            [(1,invalid), (2,good)]);
        Check(partial is [{ Percent:0 }] && partial[0].Engine == good);
        Console.WriteLine("PASS partial engine readings and uncertain PID identity (synthetic)");
        Check(ProcessEndpoint.Round(1.125)==1.13 && ProcessEndpoint.Round(null)==null);
        ProcessValue[] rows=[m with { Id=2, Cpu=0.003, Gpu=null }, m with { Id=3, Cpu=0.004, Gpu=0 },m with { Cpu=null }];
        Check(ProcessEndpoint.Sort(rows,"cpu").Select(r=>r.Id).SequenceEqual([3,2,1]));
        Check(ProcessEndpoint.Sort(rows,"gpu").Select(r=>r.Id).SequenceEqual([1,3,2]));
        Check(GpuCounters.TryKey("pid_123_luid_0x00000000_0x12345678_phys_1_eng_4_engtype_Video_Decode",
            out int pid,out var engine) && pid==123 && engine==new Engine(0x12345678,1,4,"Video_Decode"));
        Console.WriteLine("PASS CPU normalization, zero/null, PID reuse, rounding, numeric sort, engine parsing and multi-GPU ties (synthetic)");
        // Only sample this fixture. Measure temporary managed allocations, not working set.
        int self = Environment.ProcessId;
        var expected = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        Check(expected != null && ProcessSampling.Read(self, true, false)?.Name == expected);
        const int samples = 128;
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples; i++)
        {
            var point = ProcessSampling.Read(self, true, false);
            Check(point is { Birth: not null, Working: null, Private: null } && point.Name == expected);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Console.WriteLine($"Process detail: {samples} fresh samples, {allocated} managed bytes, {allocated / samples} bytes/sample");
        Check(allocated < samples * 32768L * sizeof(char));
        return 0;
    }
}
