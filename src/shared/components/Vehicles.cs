using VehicularCombat;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// Small shared helper: tells component/rig code whether it is running on the
/// CLIENT (rendering, local player) or the headless SERVER. Set once at startup
/// by <see cref="VehicularCombat.Bootstrap"/> from <see cref="GameConfig"/>.
///
/// The component system is built so the SAME node classes run on both sides:
/// the server reads their stats (authoritative sim), the client also animates
/// and behaves them. Code that should only run with rendering checks
/// <see cref="IsClient"/>.
/// </summary>
public static class Vehicles
{
    /// <summary>True when running as the (rendering) client. False on the headless server.</summary>
    public static bool IsClient { get; private set; }

    /// <summary>True when running as the headless server. Behavior/visual code checks this.</summary>
    public static bool IsServer { get; private set; }

    /// <summary>The resolved run mode (Unknown in editor / standalone tests).</summary>
    public static Mode Mode { get; private set; } = Mode.Unknown;

    /// <summary>Set once at startup from the resolved mode. Call from Bootstrap._Ready.</summary>
    public static void Init(Mode mode)
    {
        Mode = mode;
        IsClient = mode == Mode.Client;
        IsServer = mode == Mode.Server;
    }
}
