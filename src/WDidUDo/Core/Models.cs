using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

[assembly: InternalsVisibleTo("WDidUDo.Tests")]

namespace WDidUDo.Core;

[JsonConverter(typeof(JsonStringEnumConverter<SocdMode>))]
public enum SocdMode
{
    /// <summary>GGST native PC keyboard: Left+Right = 5, Up+Down = 5.</summary>
    Neutral,
    /// <summary>Standard Hitbox / Leverless tournament rule: Left+Right = 5, Up+Down = 8.</summary>
    UpPriority,
    /// <summary>Last pressed opposing cardinal direction wins.</summary>
    LastInput
}

public static class ActionIds
{
    // 4 Leverless / Hitbox directional inputs
    public const string Left = "Left";
    public const string Down = "Down";
    public const string Right = "Right";
    public const string Up = "Up";

    // 9 GGST attack & system function buttons (exact reference order)
    public const string P = "P";
    public const string K = "K";
    public const string S = "S";
    public const string HS = "HS";
    public const string D = "D";
    public const string Dash = "Dash";
    public const string RC = "RC";
    public const string Taunt = "Taunt";
    public const string FD = "FD";

    public static readonly string[] DirectionActions = [Left, Down, Right, Up];

    public static readonly string[] ButtonActions = [P, K, S, HS, D, Dash, RC, Taunt, FD];

    public static readonly string[] AllActions = [Left, Down, Right, Up, P, K, S, HS, D, Dash, RC, Taunt, FD];

    public static string? TryGetCanonical(string? actionId)
    {
        if (string.IsNullOrWhiteSpace(actionId)) return null;
        foreach (string canonical in AllActions)
        {
            if (string.Equals(canonical, actionId, StringComparison.OrdinalIgnoreCase))
            {
                return canonical;
            }
        }
        return null;
    }
}

public sealed class OverlayAppearance
{
    /// <summary>Outer translucent panel background opacity (0.0 to 1.0).</summary>
    public double PanelOpacity { get; set; } = 0.44;

    /// <summary>Visual scale multiplier (0.5 to 2.5).</summary>
    public double Scale { get; set; } = 1.0;

    /// <summary>Stick trail fade duration in milliseconds (matches GGST ~340ms / ~20F at 60fps).</summary>
    public int TrailDurationMs { get; set; } = 340;

    /// <summary>Show authentic GGST red->purple->blue polyline motion trail.</summary>
    public bool ShowStickTrail { get; set; } = true;

    /// <summary>
    /// Overlay active button icons (P/K/S/HS/D/Dash/RC/Taunt/FD) directly onto the moving red stick ball-top
    /// so any pressed button follows the stick everywhere (authentic GGST behavior).
    /// </summary>
    public bool ShowDashOnBall { get; set; } = true;

    /// <summary>Desktop floating window X coordinate (null = default top-left 40px).</summary>
    public double? WindowLeft { get; set; }

    /// <summary>Desktop floating window Y coordinate (null = default top-left 40px).</summary>
    public double? WindowTop { get; set; }

    /// <summary>Whether desktop floating overlay starts locked (mouse click-through).</summary>
    public bool ClickThrough { get; set; } = false;

    /// <summary>Whether desktop floating overlay is shown on startup.</summary>
    public bool ShowDesktopOverlay { get; set; } = true;
}

public sealed class AppConfig
{
    public int Port { get; set; } = 17890;

    public SocdMode SocdMode { get; set; } = SocdMode.Neutral;

    /// <summary>
    /// Maps canonical ActionId (Left, Down, Right, Up, P, K, S, HS, D, Dash, RC, Taunt, FD)
    /// to a Windows Virtual-Key code (VK_*).
    /// </summary>
    public Dictionary<string, int> Bindings { get; set; } = CreateDefaultBindings();

    public OverlayAppearance Appearance { get; set; } = new();

    public static Dictionary<string, int> CreateDefaultBindings() => new(StringComparer.OrdinalIgnoreCase)
    {
        // Left-hand Leverless directions: A=4, S=2, D=6, Space=8
        [ActionIds.Left] = 0x41,      // A
        [ActionIds.Down] = 0x53,      // S
        [ActionIds.Right] = 0x44,     // D
        [ActionIds.Up] = 0x20,        // Space

        // GGST 9-button bindings:
        [ActionIds.P] = 0x55,         // U -> P
        [ActionIds.K] = 0x4A,         // J -> K
        [ActionIds.S] = 0x49,         // I -> S
        [ActionIds.HS] = 0x4B,        // K -> HS
        [ActionIds.D] = 0x4F,         // O -> D
        [ActionIds.Dash] = 0x4C,      // L -> Dash
        [ActionIds.RC] = 0x50,        // P -> RC
        [ActionIds.Taunt] = 0x08,     // Backspace -> Taunt
        [ActionIds.FD] = 0x48,        // H -> FD
    };

    public AppConfig Clone()
    {
        return new AppConfig
        {
            Port = Port,
            SocdMode = SocdMode,
            Bindings = new Dictionary<string, int>(Bindings, StringComparer.OrdinalIgnoreCase),
            Appearance = new OverlayAppearance
            {
                PanelOpacity = Appearance.PanelOpacity,
                Scale = Appearance.Scale,
                TrailDurationMs = Appearance.TrailDurationMs,
                ShowStickTrail = Appearance.ShowStickTrail,
                ShowDashOnBall = Appearance.ShowDashOnBall,
                WindowLeft = Appearance.WindowLeft,
                WindowTop = Appearance.WindowTop,
                ClickThrough = Appearance.ClickThrough,
                ShowDesktopOverlay = Appearance.ShowDesktopOverlay,
            }
        };
    }

    public void EnsureDefaults()
    {
        if (Port is < 1024 or > 65535) Port = 17890;

        var normalized = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (Bindings is not null)
        {
            foreach (var kv in Bindings)
            {
                string? canonical = ActionIds.TryGetCanonical(kv.Key);
                if (canonical is not null && kv.Value is > 0 and < 0xFF)
                {
                    normalized[canonical] = kv.Value;
                }
            }
        }

        foreach (var kv in CreateDefaultBindings())
        {
            if (!normalized.ContainsKey(kv.Key))
            {
                normalized[kv.Key] = kv.Value;
            }
        }
        Bindings = normalized;

        Appearance ??= new OverlayAppearance();
        Appearance.PanelOpacity = Math.Clamp(Appearance.PanelOpacity, 0.0, 1.0);
        Appearance.Scale = Math.Clamp(Appearance.Scale, 0.5, 2.5);
        Appearance.TrailDurationMs = Math.Clamp(Appearance.TrailDurationMs, 60, 1200);
        if (Appearance.WindowLeft.HasValue && (double.IsNaN(Appearance.WindowLeft.Value) || double.IsInfinity(Appearance.WindowLeft.Value)))
        {
            Appearance.WindowLeft = null;
        }
        if (Appearance.WindowTop.HasValue && (double.IsNaN(Appearance.WindowTop.Value) || double.IsInfinity(Appearance.WindowTop.Value)))
        {
            Appearance.WindowTop = null;
        }
    }

    /// <summary>
    /// Returns canonical action IDs that share the same physical Virtual-Key with another action.
    /// </summary>
    public static IReadOnlyList<string> FindConflictingActions(IReadOnlyDictionary<string, int> bindings)
    {
        var vkCounts = new Dictionary<int, int>();
        foreach (string action in ActionIds.AllActions)
        {
            if (bindings.TryGetValue(action, out int vk) && vk > 0)
            {
                vkCounts[vk] = vkCounts.TryGetValue(vk, out int c) ? c + 1 : 1;
            }
        }

        var conflicts = new List<string>();
        foreach (string action in ActionIds.AllActions)
        {
            if (bindings.TryGetValue(action, out int vk) && vk > 0 &&
                vkCounts.TryGetValue(vk, out int count) && count > 1)
            {
                conflicts.Add(action);
            }
        }
        return conflicts;
    }
}

public sealed record InputSnapshot(
    int Direction,
    IReadOnlyList<string> ActiveButtons,
    IReadOnlyList<string> ActiveDirections,
    long TimestampMs,
    long Sequence
);

public sealed record BindingCaptureEvent(
    string ActionId,
    int VirtualKey,
    string KeyLabel
);

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(AppConfig))]
internal partial class ConfigJsonContext : JsonSerializerContext
{
}
