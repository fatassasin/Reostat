using System.Diagnostics;
using System.IO;
using System.Text;
using Reostat.Displays;

namespace Reostat;

/// <summary>`Reostat.exe --probe [--write]`: prints what each display answers over DDC/CI.</summary>
internal static class Diagnostics
{
    public static void Run(bool testWrite)
    {
        using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        var clock = Stopwatch.StartNew();
        Topology? topology = Topology.Capture();
        output.WriteLine($"topology: {clock.ElapsedMilliseconds} ms");
        if (topology == null) { output.WriteLine("Windows returned no display configuration"); return; }

        foreach (DisplayPath d in topology.Displays)
        {
            output.WriteLine();
            output.WriteLine($"{d.Name}  {d.GdiName}  virtual={d.IsVirtual}  tech={d.OutputTechnology}  hmon={d.HMonitor:x}");
            output.WriteLine($"  key     {d.Key}");
            output.WriteLine($"  adapter {d.AdapterPath}");
            output.WriteLine($"  bounds  {d.Bounds.Left},{d.Bounds.Top} {d.Bounds.Right - d.Bounds.Left}x{d.Bounds.Bottom - d.Bounds.Top}");

            clock.Restart();
            using DdcMonitor? monitor = DdcMonitor.Open(d.HMonitor, d.PhysicalIndex, out int error);
            if (monitor == null) { output.WriteLine($"  open failed 0x{error:x8} ({clock.ElapsedMilliseconds} ms)"); continue; }
            output.WriteLine($"  open ok '{monitor.Description}' ({clock.ElapsedMilliseconds} ms)");

            int? level = null;
            for (int i = 0; i < 4; i++)
            {
                clock.Restart();
                level = monitor.Read();
                output.WriteLine(level is int v
                    ? $"  read {v}% (max {monitor.Max}, {clock.ElapsedMilliseconds} ms)"
                    : $"  read failed 0x{monitor.LastError:x8} ({clock.ElapsedMilliseconds} ms)");
            }

            if (testWrite && level is int original)
            {
                int changed = original >= 10 ? original - 5 : original + 5;
                clock.Restart();
                bool wrote = monitor.Write(changed);
                long writeMs = clock.ElapsedMilliseconds;
                Thread.Sleep(150);
                int? readBack = monitor.Read();
                bool restored = monitor.Write(original);
                Thread.Sleep(150);
                output.WriteLine($"  write {changed}%: {wrote} ({writeMs} ms), read back {readBack}%, restored={restored}, now {monitor.Read()}%");
            }
        }
    }
}
