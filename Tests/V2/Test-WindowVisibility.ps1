#Requires -Version 7.5
# Offline only. Compile the actual window reader and response types against synthetic
# bounds and desktop queries. No WinCon host, native window, input or DLL is used.
using namespace Microsoft.CodeAnalysis.CSharp.Syntax
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$src = Get-Content -LiteralPath "$PSScriptRoot/../../Src/WinCon.V2/WindowCatalog.cs" -Raw
$tree = [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree]::ParseText($src)
$nodes = $tree.GetRoot().DescendantNodes()
$records = @($nodes | Where-Object {
    $_ -is [RecordDeclarationSyntax] -and $_.Identifier.Text -cin 'Bounds','AppWindow','AppInfo','Identity'
})
$read = @($nodes | Where-Object {
    $_ -is [MethodDeclarationSyntax] -and $_.Parent.Identifier.Text -ceq 'WindowCatalog' -and $_.Identifier.Text -ceq 'Read'
})
if ($records.Count -ne 4 -or $read.Count -ne 1) { throw 'Window response types or reader changed. Review the fixture.' }
$types = ($records | Where-Object { $_.Identifier.Text -cne 'Identity' }) -join [Environment]::NewLine
$identity = $records | Where-Object { $_.Identifier.Text -ceq 'Identity' }
$fixture = @"
#nullable enable
using System;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace OfflineVisibility;
$types
public sealed class Probe
{
    $identity
    private readonly Dictionary<nint, (Identity Identity, string Key)> identities = new();
    private readonly object gate = new();
    private readonly bool observing = true;
    private readonly string instance = "fixture";
    private long generation;
    private class AppFailure(string code, string message) : Exception(code + message);
    private sealed class IVirtualDesktopManager(bool current)
    {
        public int IsWindowOnCurrentVirtualDesktop(nint handle, out int value)
        { value = current ? 1 : 0; return 0; }
    }
    private bool shown, toolWindow;
    private bool? hidden;
    private (int Width, int Height)? extent;
    private static void GetWindowTextW(nint handle, StringBuilder target, int capacity) => target.Append("test");
    private int DwmGetWindowAttribute(nint handle, int attribute, out int value, int size)
    { value = hidden == true ? 1 : 0; return hidden.HasValue ? 0 : -1; }
    private int GetWindowLongW(nint handle, int index) => toolWindow ? 0x80 : 0;
    private bool GetWindowRect(nint handle, out (int Left,int Top,int Right,int Bottom) r)
    {
        r = (-500, 40, -500 + (extent?.Width ?? 0), 40 + (extent?.Height ?? 0));
        return extent.HasValue;
    }
    private bool IsWindowVisible(nint handle) => shown;
    private static uint GetWindowThreadProcessId(nint handle, out int owner) { owner = 123; return 1; }
    private static bool IsIconic(nint handle) => false;
    private static bool IsZoomed(nint handle) => false;
    private static nint GetForegroundWindow() => 0;

    $($read[0])

    public static string Check()
    {
        var fixture = new Probe();
        var app = new AppInfo(123, "fixture", "start", false, []);
        var json = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        int visible = 0, unknown = 0, total = 0;
        foreach (bool shown in new[] { true, false })
        foreach (bool? desktop in new bool?[] { true, false, null })
        foreach (bool? cloaked in new bool?[] { true, false, null })
        foreach (bool tool in new[] { true, false })
        foreach (var size in new (int,int)?[] { (80,50), (1,1), (0,50), (80,0), (-1,50), null })
        {
            fixture.shown = shown;
            fixture.hidden = cloaked;
            fixture.toolWindow = tool;
            fixture.extent = size;
            var result = fixture.Read(42, 123, 1, "test", app,
                desktop.HasValue ? new IVirtualDesktopManager(desktop.Value) : null)
                ?? throw new InvalidOperationException("Synthetic window disappeared.");
            var row = JsonSerializer.SerializeToElement(result, json);
            var bounds = row.GetProperty("bounds");
            if (size is { } dimensions &&
                (bounds.GetProperty("x").GetInt32() != -500 || bounds.GetProperty("y").GetInt32() != 40 ||
                 bounds.GetProperty("width").GetInt32() != dimensions.Item1 ||
                 bounds.GetProperty("height").GetInt32() != dimensions.Item2))
                throw new Exception($"Incorrect coordinates or dimensions for size={size}");
            bool eligible = shown && desktop is true && cloaked is false && !tool;
            bool expected = eligible && size is (> 0, > 0);
            string? reason = eligible && size is null ? "bounds_unavailable" : null;
            if (result.IsShown != shown || row.TryGetProperty("is_shown", out _) ||
                row.GetProperty("is_visible").GetBoolean() != expected ||
                row.GetProperty("visibility_unknown_reason").GetString() != reason ||
                (bounds.ValueKind == JsonValueKind.Null) != (size is null))
                throw new Exception($"Unexpected state for shown={shown}, desktop={desktop}, cloaked={cloaked}, tool={tool}, size={size}");
            total++;
            if (expected) visible++;
            if (reason != null) unknown++;
        }
        return $"PASS synthetic visibility: {total} cases, {visible} visible, {unknown} bounds unavailable, {total-visible-unknown} other false";
    }
}
"@
Add-Type -TypeDefinition $fixture -ReferencedAssemblies System.Collections,System.Text.Json,System.Threading
[OfflineVisibility.Probe]::Check()
