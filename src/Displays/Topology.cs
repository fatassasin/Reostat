using System.Runtime.InteropServices;
using static Reostat.Displays.DisplayNative;

namespace Reostat.Displays;

/// <summary>One active display output as Windows sees it right now.</summary>
internal sealed record DisplayPath(
    string Key,
    string Name,
    string GdiName,
    IntPtr HMonitor,
    int PhysicalIndex,
    bool IsVirtual,
    string AdapterPath,
    LUID AdapterId,
    uint OutputTechnology,
    RECT Bounds);

/// <summary>Snapshot of the active displays. Holds no handles, so it can be taken as often as needed.</summary>
internal sealed class Topology
{
    public IReadOnlyList<DisplayPath> Displays { get; }

    /// <summary>Changes whenever previously opened monitor handles can no longer be trusted.</summary>
    public string Signature { get; }

    private Topology(List<DisplayPath> displays)
    {
        Displays = displays;
        Signature = string.Join("|", displays
            .OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase)
            .Select(d => $"{d.Key},{d.GdiName},{d.HMonitor:x},{d.AdapterId}"));
    }

    /// <summary>Returns null when Windows is mid-switch and cannot give a consistent answer.</summary>
    public static Topology? Capture()
    {
        PATH_INFO[]? paths = QueryActivePaths();
        if (paths == null) return null;

        var monitors = new Dictionary<string, (IntPtr Handle, RECT Bounds)>(StringComparer.OrdinalIgnoreCase);
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(h, ref info)) monitors[info.szDevice] = (h, info.rcMonitor);
            return true;
        }, IntPtr.Zero);

        var displays = new List<DisplayPath>();
        var clones = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (PATH_INFO path in paths)
        {
            var source = new SOURCE_DEVICE_NAME { header = Header<SOURCE_DEVICE_NAME>(INFO_SOURCE_NAME, path.source.adapterId, path.source.id) };
            if (DisplayConfigGetDeviceInfo(ref source) != 0) continue;
            if (!monitors.TryGetValue(source.gdiName, out var monitor)) continue;

            var target = new TARGET_DEVICE_NAME { header = Header<TARGET_DEVICE_NAME>(INFO_TARGET_NAME, path.target.adapterId, path.target.id) };
            if (DisplayConfigGetDeviceInfo(ref target) != 0) continue;

            var adapter = new ADAPTER_NAME { header = Header<ADAPTER_NAME>(INFO_ADAPTER_NAME, path.target.adapterId, 0) };
            string adapterPath = DisplayConfigGetDeviceInfo(ref adapter) == 0 ? adapter.devicePath : "";

            int index = clones.GetValueOrDefault(source.gdiName);
            clones[source.gdiName] = index + 1;

            string name = string.IsNullOrWhiteSpace(target.friendlyName) ? ModelFromPath(target.devicePath) : target.friendlyName.Trim();
            string key = string.IsNullOrEmpty(target.devicePath) ? $"{source.gdiName}#{index}" : target.devicePath;
            displays.Add(new DisplayPath(
                key, name, source.gdiName, monitor.Handle, index,
                IsVirtualOutput(adapterPath, path.target.outputTechnology),
                adapterPath, path.target.adapterId, path.target.outputTechnology, monitor.Bounds));
        }
        return new Topology(displays);
    }

    private static PATH_INFO[]? QueryActivePaths()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint numPaths, out uint numModes) != 0) return null;
            var paths = new PATH_INFO[numPaths];
            var modes = new MODE_INFO[numModes];
            int result = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref numPaths, paths, ref numModes, modes, IntPtr.Zero);
            if (result == 0) return paths[..(int)numPaths];
            if (result != ERROR_INSUFFICIENT_BUFFER) return null;
        }
        return null;
    }

    // Virtual display drivers often claim to be HDMI, so the adapter's bus is the reliable tell:
    // software-only adapters are root-enumerated, real GPUs sit on PCI.
    private static bool IsVirtualOutput(string adapterPath, uint technology) =>
        technology == 17
        || adapterPath.Contains(@"\ROOT#", StringComparison.OrdinalIgnoreCase)
        || adapterPath.Contains(@"\SWD#", StringComparison.OrdinalIgnoreCase);

    private static string ModelFromPath(string devicePath)
    {
        string[] parts = devicePath.Split('#');
        return parts.Length > 1 ? parts[1] : "Display";
    }

    private static DEVICE_INFO_HEADER Header<T>(uint type, LUID adapter, uint id) where T : struct =>
        new() { type = type, size = (uint)Marshal.SizeOf<T>(), adapterId = adapter, id = id };
}
