using System;
using System.Diagnostics;
using System.Threading;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Linq;

public static unsafe class GpuProbe {
    [DllImport("d3d11.dll")] static extern int D3D11CreateDevice(nint adapter, int driver, nint software, uint flags,
        nint list, uint count, uint version, out nint dev, out int level, out nint context);
    static nint dev, ctx, a, b, staging;
    static nint Slot(nint com, int index) => (*(nint**)com)[index];

    static nint Buffer(bool cpu) {
        // ID3D11Device::CreateBuffer. Non-shared buffers are private to this test.
        uint* desc=stackalloc uint[6]{4194304, cpu?3u:0u, cpu?0u:1u, cpu?0x20000u:0u,0,0};
        nint result=0;
        var create=(delegate* unmanaged[Stdcall]<nint,uint*,nint,nint*,int>)Slot(dev,3);
        Marshal.ThrowExceptionForHR(create(dev,desc,0,&result));
        return result;
    }
    static void Batch() {
        var copy=(delegate* unmanaged[Stdcall]<nint,nint,nint,void>)Slot(ctx,47);
        var map=(delegate* unmanaged[Stdcall]<nint,nint,uint,uint,uint,nint*,int>)Slot(ctx,14);
        var unmap=(delegate* unmanaged[Stdcall]<nint,nint,uint,void>)Slot(ctx,15);
        for(int i=0;i<16;i++) {copy(ctx,b,a); copy(ctx,a,b);}
        copy(ctx,staging,a);
        nint* mapped=stackalloc nint[2];
        Marshal.ThrowExceptionForHR(map(ctx,staging,0,1,0,mapped));
        unmap(ctx,staging,0);
    }
    public static void Load() {
        try {
            Marshal.ThrowExceptionForHR(D3D11CreateDevice(0,1,0,0,0,0,7,out dev,out _,out ctx));
            a=Buffer(false); b=Buffer(false); staging=Buffer(true);
            Batch();
            Console.WriteLine("READY");
            var watch=Stopwatch.StartNew();
            var line=Task.Run(Console.ReadLine);
            string mode="idle";
            while (watch.Elapsed.TotalMinutes < 20) {
                if (line.IsCompleted) {
                    if (line.Result is not ("idle" or "fixed" or "vary")) break;
                    mode=line.Result;
                    Console.WriteLine(mode);
                    line=Task.Run(Console.ReadLine);
                }
                if (mode=="fixed" || (mode=="vary" && watch.ElapsedMilliseconds%1400<700)) {
                    Batch();
                    long limit=Stopwatch.GetTimestamp()+Stopwatch.Frequency/100;
                    while (Stopwatch.GetTimestamp()<limit) Thread.SpinWait(50);
                }
                Thread.Sleep(5);
            }
        } finally {
            foreach(nint p in new[]{staging,b,a,ctx,dev}) if(p!=0) Marshal.Release(p);
        }
    }
}
