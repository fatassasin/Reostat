using System.Text.Json.Serialization;

namespace Reostat.Home;

internal sealed record Device(string Did, string Name, string Model, string Home, string Room,
    string Kind = "", bool Online = true, bool Controllable = false, bool Lux = false)
{
    [JsonIgnore] public string Place => $"{Home} / {Room}";
    [JsonIgnore] public bool IsLamp => Kind == "light";

    /// <summary>How much of the room this kind of lamp lights at full power, relative to a ceiling light.</summary>
    [JsonIgnore] public double Weight => Model.Contains("ceil") || Model.Contains("btlm") ? 1 : 0.35;
}

internal readonly record struct LampState(string Did, bool Reachable, bool On, int Brightness, int Kelvin)
{
    /// <summary>A lamp cut off at the wall switch drops off the network, so unreachable means dark.</summary>
    public bool Lit => Reachable && On;
}

internal readonly record struct LuxReading(string Did, double Lux, long At)
{
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(At).LocalDateTime;
}

/// <summary>One property as the bridge describes it. Target differs from the device for one gang of a wall switch.</summary>
internal sealed record ControlSpec(string Target, int Siid, int Piid, string Role, string Type, bool Readable,
    double Min, double Max, double Step, ChoiceSpec[]? Options);
internal sealed record ChoiceSpec(double Value, string Name, string Comment);
internal sealed record DeviceControls(string Did, bool Online, ControlSpec[] Controls);
