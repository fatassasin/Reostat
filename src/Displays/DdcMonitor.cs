using System.Runtime.InteropServices;
using static Reostat.Displays.DisplayNative;

namespace Reostat.Displays;

/// <summary>An open DDC/CI handle to one physical monitor. Calls block for tens of milliseconds.</summary>
internal sealed class DdcMonitor : IDisposable
{
    private const byte VcpBrightness = 0x10, VcpContrast = 0x12;
    private uint _contrastMax = 100;
    private IntPtr _handle;

    public string Description { get; }
    public uint Max { get; private set; } = 100;
    public int LastError { get; private set; }

    private DdcMonitor(IntPtr handle, string description)
    {
        _handle = handle;
        Description = description;
    }

    public static DdcMonitor? Open(IntPtr hMonitor, int index, out int error)
    {
        error = 0;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }
        var monitors = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, monitors))
        {
            error = Marshal.GetLastWin32Error();
            return null;
        }
        DdcMonitor? result = null;
        for (int i = 0; i < monitors.Length; i++)
        {
            if (i == index) result = new DdcMonitor(monitors[i].handle, monitors[i].description);
            else DestroyPhysicalMonitor(monitors[i].handle);
        }
        return result;
    }

    /// <summary>Reads brightness as 0-100, or null when the monitor did not give a usable reply.</summary>
    public int? Read()
    {
        if (Read(VcpBrightness) is not var (percent, max)) return null;
        Max = max;
        return percent;
    }

    /// <summary>Not every monitor offers this, and some lock it in certain picture modes.</summary>
    public int? ReadContrast()
    {
        if (Read(VcpContrast) is not var (percent, max)) return null;
        _contrastMax = max;
        return percent;
    }

    public bool Write(int percent) => Write(VcpBrightness, percent, Max);
    public bool WriteContrast(int percent) => Write(VcpContrast, percent, _contrastMax);

    private (int Percent, uint Max)? Read(byte feature)
    {
        if (!GetVCPFeatureAndVCPFeatureReply(_handle, feature, out _, out uint current, out uint max))
        {
            LastError = Marshal.GetLastWin32Error();
            return null;
        }
        // A monitor that is still waking up can answer successfully with an all-zero range.
        if (max == 0 || current > max) return null;
        return ((int)Math.Round(current * 100.0 / max), max);
    }

    private bool Write(byte feature, int percent, uint max)
    {
        bool ok = SetVCPFeature(_handle, feature, (uint)Math.Round(percent * max / 100.0));
        if (!ok) LastError = Marshal.GetLastWin32Error();
        return ok;
    }

    public void Dispose()
    {
        IntPtr handle = Interlocked.Exchange(ref _handle, IntPtr.Zero);
        if (handle != IntPtr.Zero) DestroyPhysicalMonitor(handle);
    }
}
