using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;

namespace Reostat.Home;

/// <summary>
/// Talks to Mi Home through the locally installed xgg package.
/// A node process does it because xgg owns the account authorisation and its renewal. UI thread only.
/// </summary>
internal sealed class MiHome : IDisposable
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private readonly DispatcherTimer _restart = new() { Interval = TimeSpan.FromSeconds(20) };
    private Process? _bridge;
    private string[] _lamps = Array.Empty<string>(), _open = Array.Empty<string>();
    private string? _sensor;
    private bool _wantDevices;

    public MiHome() => _restart.Tick += (_, _) =>
    {
        _restart.Stop();
        if (Needed) Start();
    };

    public IReadOnlyList<Device> Devices { get; private set; } = Array.Empty<Device>();
    public IReadOnlyDictionary<string, LampState> Lamps { get; private set; } = new Dictionary<string, LampState>();
    public LuxReading? Lux { get; private set; }

    /// <summary>Shown to the user; null while everything works. Old readings stay valid during an outage.</summary>
    public string? Problem { get; private set; }

    public event Action? Changed;
    public event Action<IReadOnlyList<DeviceControls>>? ControlsChanged;
    /// <summary>Target device, siid, piid and the value now in force.</summary>
    public event Action<string, int, int, JsonElement>? ValueRead;
    /// <summary>Target device, siid, piid and what went wrong, or null when the device accepted the value.</summary>
    public event Action<string, int, int, string?>? ValueSet;

    private bool Needed => _lamps.Length > 0 || _sensor != null || _open.Length > 0 || _wantDevices;

    public void Discover()
    {
        _wantDevices = true;
        if (_bridge == null) Start();
        else Send(new { cmd = "discover" });
    }

    /// <summary>What automatic brightness follows: a sensor, or else these lamps.</summary>
    public void Watch(IEnumerable<string> lamps, string? sensor)
    {
        string[] next = sensor == null ? lamps.ToArray() : Array.Empty<string>();
        if (next.SequenceEqual(_lamps) && sensor == _sensor) return;
        _lamps = next;
        _sensor = sensor;
        if (Lux?.Did != sensor) Lux = null;
        if (_bridge != null) SendWatch();
        else if (Needed) Start();
    }

    /// <summary>Devices the user is looking at. They are read every few seconds until this is called with none.</summary>
    public void Open(IEnumerable<string> dids)
    {
        string[] next = dids.ToArray();
        if (next.SequenceEqual(_open)) return;
        _open = next;
        if (_bridge != null) Send(new { cmd = "open", dids = _open });
        else if (Needed) Start();
    }

    public void Set(string target, int siid, int piid, object value) => Send(new { cmd = "set", did = target, siid, piid, value });

    private void SendWatch() => Send(new { cmd = "watch", lamps = _lamps, sensor = _sensor });

    private void Start()
    {
        if (_bridge != null) return;
        string? core = FindCore();
        if (core == null)
        {
            Report("没有找到 xgg（米家命令行工具），无法连接米家");
            return;
        }
        var info = new ProcessStartInfo("node")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
        };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(BridgeScript());
        info.Environment["REOSTAT_XGG_CORE"] = new Uri(core).AbsoluteUri;

        try
        {
            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, e) => { if (e.Data != null) _dispatcher.BeginInvoke(() => Receive(process, e.Data)); };
            process.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) Log.Write($"mi home: {e.Data}"); };
            process.Exited += (_, _) => _dispatcher.BeginInvoke(() => Lost(process));
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _bridge = process;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Log.Write($"node not started: {e.Message}");
            Report("没有找到 Node.js，无法连接米家");
            return;
        }
        if (_wantDevices) Send(new { cmd = "discover" });
        if (_lamps.Length > 0 || _sensor != null) SendWatch();
        if (_open.Length > 0) Send(new { cmd = "open", dids = _open });
    }

    private void Receive(Process from, string line)
    {
        if (from != _bridge) return;
        try
        {
            using JsonDocument message = JsonDocument.Parse(line);
            JsonElement root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "devices":
                    _wantDevices = false;
                    Devices = root.GetProperty("devices").Deserialize<Device[]>(Json) ?? Array.Empty<Device>();
                    Working();
                    Changed?.Invoke();
                    break;
                case "lamps":
                    var lamps = (root.GetProperty("lamps").Deserialize<LampState[]>(Json) ?? Array.Empty<LampState>()).ToDictionary(l => l.Did);
                    bool same = lamps.Count == Lamps.Count && lamps.All(s => Lamps.TryGetValue(s.Key, out LampState old) && old == s.Value);
                    if (!Working() && same) break;
                    Lamps = lamps;
                    Changed?.Invoke();
                    break;
                case "lux":
                    var lux = root.Deserialize<LuxReading>(Json);
                    if (!Working() && lux == Lux) break;
                    Lux = lux;
                    Changed?.Invoke();
                    break;
                case "controls":
                    ControlsChanged?.Invoke(root.GetProperty("devices").Deserialize<DeviceControls[]>(Json) ?? Array.Empty<DeviceControls>());
                    break;
                case "values":
                    if (Working()) Changed?.Invoke();
                    foreach (JsonElement v in root.GetProperty("values").EnumerateArray())
                        ValueRead?.Invoke(v.GetProperty("did").GetString()!, v.GetProperty("siid").GetInt32(), v.GetProperty("piid").GetInt32(), v.GetProperty("value"));
                    break;
                case "set":
                    string? refused = root.GetProperty("ok").GetBoolean() ? null : Explain(root, "设备没有接受");
                    ValueSet?.Invoke(root.GetProperty("did").GetString()!, root.GetProperty("siid").GetInt32(), root.GetProperty("piid").GetInt32(), refused);
                    break;
                case "error":
                    Report(Explain(root, "暂时连不上米家，正在重试"));
                    break;
            }
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log.Write($"mi home: unexpected reply: {e.Message}");
        }
    }

    private static string Explain(JsonElement error, string otherwise)
    {
        Log.Write($"mi home: {error.GetProperty("message").GetString()}");
        return error.GetProperty("auth").GetBoolean() ? "米家授权已失效，请运行 xgg cloud login --wait 重新扫码" : otherwise;
    }

    /// <summary>Returns true when this ends an outage.</summary>
    private bool Working()
    {
        if (Problem == null) return false;
        Log.Write("mi home: answering again");
        Problem = null;
        return true;
    }

    private void Lost(Process process)
    {
        if (process != _bridge) return;
        Log.Write($"mi home: bridge exited with code {process.ExitCode}, restarting in {_restart.Interval.TotalSeconds:0} s");
        process.Dispose();
        _bridge = null;
        Report("米家连接已中断，正在重连");
        _restart.Start();
    }

    private void Report(string problem)
    {
        if (Problem == problem) return;
        Problem = problem;
        Changed?.Invoke();
    }

    private void Send(object message)
    {
        try
        {
            _bridge?.StandardInput.WriteLine(JsonSerializer.Serialize(message));
            _bridge?.StandardInput.Flush();
        }
        catch (IOException) { }
    }

    private static string BridgeScript()
    {
        using Stream stream = typeof(MiHome).Assembly.GetManifestResourceStream("bridge.mjs")!;
        return new StreamReader(stream).ReadToEnd();
    }

    private static string? FindCore()
    {
        const string core = @"xgg-core\dist\index.js";
        IEnumerable<string> folders = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (string folder in folders)
        {
            string scope = Path.Combine(folder.Trim('"'), @"node_modules\@eyaeya");
            foreach (string candidate in new[] { Path.Combine(scope, @"xgg-cli\node_modules\@eyaeya", core), Path.Combine(scope, core) })
                if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public void Dispose()
    {
        _restart.Stop();
        Process? bridge = _bridge;
        _bridge = null;
        try { bridge?.StandardInput.Close(); }
        catch (IOException) { }
    }
}
