using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;
using WinCon;

if (args is ["load"]) { GpuProbe.Load(); return; }
if (args is not (["smoke"] or ["accuracy"])) throw new ArgumentException();
if (new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
    throw new Exception("Use non-elevated PowerShell.");
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
ThreadPool.SetMinThreads(6, 6);
using var fixture = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "load") {
    CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true })!;
try
{
    if (fixture.StandardOutput.ReadLine() != "READY") throw new Exception("D3D11 unavailable");
    int pid = fixture.Id;
    long birth = fixture.StartTime.ToUniversalTime().ToFileTimeUtc();
    int n = args[0] == "smoke" ? 2 : 30;
    var intervals = n == 2 ? new[] { 1000 } : new[] { 5000, 1000 };
    var modes = n == 2 ? new[] { "fixed" } : new[] { "idle", "fixed", "vary" };
    int cores = Reference.Cores();
    Console.WriteLine($"PID={pid} birth={birth} cores={cores} locale={CultureInfo.CurrentUICulture} admin=false");
    bool passed = true;
    foreach (var ms in intervals)
    foreach (var mode in modes)
    {
        fixture.StandardInput.WriteLine(mode);
        if (fixture.StandardOutput.ReadLine() != mode) throw new Exception("Mode");
        Thread.Sleep(400);
        var cpu = new Series(1,3);
        var gpu = new Series(3,5);
        for (int i=0; i<=n; i++)
        {
            var c = new Task<Raw[]>[2];
            var g = new Task<Raw[]>[2];
            ProcessPoint? a=null, b=null;
            GpuReading[] engines=[];
            Dictionary<Engine,long> start=[];
            var m = await ProcessSampling.CollectAsync(ms,[pid], Metrics.All, CancellationToken.None, reference: j => {
                c[j] = Task.Run(() => Reference.Read(pid,false));
                g[j] = Task.Run(() => Reference.Read(pid,true));
                if (j==0) Thread.Sleep(35);
            }, inspect: (x,y,source,all) => {
                a=x; b=y; engines=all;
                start=all.ToDictionary(v=>v.Engine,v=>source.FirstTime(pid,v.Engine));
            });
            Task.WaitAll(c.Concat(g).ToArray());
            var v = m.Values.Single();
            if (fixture.HasExited || a?.Birth != birth || b?.Birth != birth || v.Working == null || v.Private == null)
                throw new Exception("Identity or memory missing");
            var ca=c[0].Result.SingleOrDefault();
            var cb=c[1].Result.SingleOrDefault();
            double? cpuRef=Reference.Rate(ca, cb)/cores;
            double dCpu=ca==null || cb==null ? double.MaxValue :
                Math.Max(Math.Abs(ca.Tick-a.Tick), Math.Abs(cb.Tick-b.Tick))*1000d/Stopwatch.Frequency;
            var ga=g[0].Result.ToDictionary(x=>x.Engine);
            var gb=g[1].Result.ToDictionary(x=>x.Engine);
            bool complete=ga.Count>0 && ga.Keys.ToHashSet().SetEquals(gb.Keys);
            var rates=ga.Select(x=>(Key:x.Key, Value:Reference.Rate(x.Value,gb.GetValueOrDefault(x.Key))))
                .OrderByDescending(x=>x.Value).ThenBy(x=>x.Key.Luid).ThenBy(x=>x.Key.Physical).ThenBy(x=>x.Key.Number).ToArray();
            var max=rates.FirstOrDefault();
            double? gpuRef=complete && rates.All(x=>x.Value is >=0 and <=100) ? max.Value : null;
            bool same=complete && ga.Keys.ToHashSet().SetEquals(start.Keys);
            double dGpu=!same ? double.MaxValue : engines.Max(x=>Math.Max(Math.Abs(ga[x.Engine].Stamp-Reference.Utc(start[x.Engine])),
                Math.Abs(gb[x.Engine].Stamp-Reference.Utc(x.Time))) / 10000d);
            bool winner = GpuCounters.Peak(engines)?.Engine==max.Key;
            double tolerance=Math.Min(100, ms*0.1);
            double? cpuValue=v.Cpu is double cv ? Math.Round(cv,2,MidpointRounding.AwayFromZero) : null;
            double? gpuValue=v.Gpu is double gv ? Math.Round(gv,2,MidpointRounding.AwayFromZero) : null;
            double? engineError = same && gpuRef.HasValue ? engines.Max(x=>Math.Abs(x.Percent-rates.Single(r=>r.Key==x.Engine).Value!.Value)) : null;
            Console.WriteLine(JsonSerializer.Serialize(new {ms, mode, i, cpuValue, cpuRef, dCpu, gpuValue, gpuRef, dGpu,
                same, winner, engineError, count=engines.Length, m.Interval}));
            if (i==0) continue;
            cpu.Add(cpuValue,cpuRef,dCpu<=tolerance,true);
            gpu.Add(gpuValue,gpuRef,dGpu<=tolerance && same,winner);
        }
        passed &= cpu.Report("CPU",ms,mode,n);
        passed &= gpu.Report("GPU",ms,mode,n);
    }
    Environment.ExitCode=passed?0:1;
}
finally
{
    fixture.StandardInput.Close();
    if (!fixture.WaitForExit(5000)) throw new Exception("Fixture did not exit");
}

record Raw(Engine Engine,long Value,long Tick,long Stamp);
static class Reference
{
    private static dynamic Connect()
    {
        dynamic locator=Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
        try { return locator.ConnectServer(".", @"root\cimv2"); }
        finally { Marshal.ReleaseComObject(locator); }
    }
    // PDH_RAW_COUNTER carries local wall time. CIM Sys100NS uses UTC.
    public static long Utc(long local) => DateTime.SpecifyKind(DateTime.FromFileTimeUtc(local),DateTimeKind.Local).ToUniversalTime().ToFileTimeUtc();
    public static int Cores()
    {
        dynamic wmi=Connect();
        foreach(dynamic row in wmi.ExecQuery("SELECT NumberOfLogicalProcessors FROM Win32_ComputerSystem"))
            return Convert.ToInt32(row.NumberOfLogicalProcessors);
        throw new Exception();
    }
    public static double? Rate(Raw? a, Raw? b) => a==null || b==null || a.Stamp>=b.Stamp || b.Value<a.Value ? null :
        100d*(b.Value-a.Value)/(b.Stamp-a.Stamp);
    public static Raw[] Read(int pid,bool gpu)
    {
        string query=gpu ? $"SELECT * FROM Win32_PerfRawData_GPUPerformanceCounters_GPUEngine WHERE Name LIKE 'pid_{pid}_%'"
            : $"SELECT * FROM Win32_PerfRawData_PerfProc_Process WHERE IDProcess={pid}";
        List<Raw> data=[];
        try
        {
            dynamic wmi=Connect();
            foreach(dynamic row in wmi.ExecQuery(query))
            {
                Engine key=default;
                if (gpu)
                {
                    string name=(string)row.Properties_.Item("Name").Value;
                    if (!name.StartsWith($"pid_{pid}_")) continue;
                    var fields=name.Split('_',11);
                    key=new Engine(Convert.ToUInt64(fields[3][2..]+fields[4][2..],16), int.Parse(fields[6]),int.Parse(fields[8]),fields[10]);
                }
                long value=Convert.ToInt64(row.Properties_.Item(gpu?"UtilizationPercentage":"PercentProcessorTime").Value);
                long tick=Convert.ToInt64(row.Properties_.Item("Timestamp_PerfTime").Value);
                long stamp=Convert.ToInt64(row.Properties_.Item("Timestamp_Sys100NS").Value);
                data.Add(new Raw(key,value,tick,stamp));
                Marshal.ReleaseComObject(row);
            }
            Marshal.ReleaseComObject(wmi);
        }
        catch (Exception e) { Console.WriteLine($"Reference failed {e}"); return []; }
        return data.ToArray();
    }
}

sealed class Series(double medianLimit,double p95Limit)
{
    int acquired,reference,wrong;
    List<double> errors=[];
    public void Add(double? value,double? actual,bool aligned,bool winner)
    {
        if(value!=null) acquired++;
        if(actual!=null) reference++;
        if(value!=null && actual!=null && aligned) {
            errors.Add(Math.Abs(value.Value-actual.Value));
            if(!winner) wrong++;
        }
    }
    public bool Report(string metric,int interval,string mode,int n)
    {
        errors.Sort();
        int k=errors.Count;
        double med=k==0?double.NaN:(errors[(k-1)/2]+errors[k/2])/2;
        double p95=k==0?double.NaN:errors[(int)Math.Ceiling(k*.95)-1];
        bool pass=k>=Math.Ceiling(.95*n) && wrong==0 && med<=medianLimit && p95<=p95Limit;
        Console.WriteLine($"RESULT {metric} {interval} {mode} n={n} acquired={acquired} ref={reference} pairs={k} median={med:F4} p95={p95:F4} wrong={wrong} pass={pass}");
        return pass;
    }
}
