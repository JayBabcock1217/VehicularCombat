using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>Which pilot command drives this control surface (or none).</summary>
public enum ControlAxis
{
    /// <summary>Not a control surface (or a pure flap for performance only).</summary>
    None = 0,

    /// <summary>Driven by the pilot's pitch command (elevators, flaps-as-lift).</summary>
    Pitch = 1,

    /// <summary>Driven by the pilot's roll command (ailerons).</summary>
    Roll = 2,

    /// <summary>Driven by the pilot's yaw command (rudder).</summary>
    Yaw = 3,
}

/// <summary>What kind of trailing-edge device this surface is (drives its color,
/// its AoA effectiveness, and default authority).</summary>
public enum ControlSurfaceKind
{
    None = 0,
    Flap = 1,
    Aileron = 2,
    Elevator = 3,
    Rudder = 4,
}

/// <summary>
/// A CONFIGURABLE CONTROL SURFACE: a sub-region of an airfoil that deflects
/// (flap, aileron, elevator). Lives as a resource inside an
/// <see cref="Airfoil"/>'s <c>Surfaces</c> array, so each surface is its own
/// editable inspector block — no code to add a new one.
///
/// REGION: described as FRACTIONS of the airfoil quad, so it scales with the
/// geometry the user drags in the editor:
///   Chord 0 = leading edge → 1 = trailing edge
///   Span  0 = inboard      → 1 = outboard
/// e.g. an aileron covering the outer 60% of the span on the rear 30% of the
/// chord: SpanStart 0.4, SpanEnd 1.0, ChordStart 0.7, ChordEnd 1.0.
///
/// ACTUATION (the "ESC" part): <see cref="TargetDeflectionDeg"/> is the command
/// the pilot sends; the ACTUAL deflection only moves toward it at
/// <see cref="ServoRateDegPerSec"/> — a rate-limited servo, so surfaces never
/// teleport and feel physical.
///
/// PILOT MAPPING: <see cref="PilotAxis"/> picks which PID command drives this
/// surface. <see cref="EffectSign"/> handles the sign convention (elevators on
/// a normal-up tail use −1: pitch-up needs the tail pushed down; rudders on a
/// normal-RIGHT fin use +1: a positive deflection pushes the tail right and
/// yaws the nose left (the pilot's positive command), while a normal-LEFT fin
/// uses −1). Ailerons get
/// their wing-side sign automatically (override with
/// <see cref="AileronSignOverride"/> if the auto guess is wrong).
/// </summary>
[Tool]
[GlobalClass]
public partial class AirfoilControlSurface : Resource
{
    [Export] public string Label { get; set; } = "Surface";

    /// <summary>Device kind (color + AoA effectiveness + defaults).</summary>
    [Export] public ControlSurfaceKind Kind { get; set; } = ControlSurfaceKind.None;

    // --- Region (fractions of the airfoil quad) -----------------------------
    // NOTE: plain [Export] — this GodotSharp build has no ExportRange attribute,
    // so there is no range slider. Values are clamped to [0,1] where they're used.
    [Export] public float ChordStart { get; set; } = 0.6f;
    [Export] public float ChordEnd { get; set; } = 1.0f;
    [Export] public float SpanStart { get; set; } = 0f;
    [Export] public float SpanEnd { get; set; } = 1f;

    // --- Authority + actuation ----------------------------------------------
    /// <summary>Most nose-up the surface may deflect (deg, positive = TE down).</summary>
    [Export] public float MaxDeflectionDeg { get; set; } = 25f;

    /// <summary>Most nose-down the surface may deflect (deg, negative = TE up).</summary>
    [Export] public float MinDeflectionDeg { get; set; } = -15f;

    /// <summary>Servo/ESC travel rate (deg/s). The actual deflection approaches
    /// the command at this rate — this is the rate limit, not the command.</summary>
    [Export] public float ServoRateDegPerSec { get; set; } = 90f;

    // --- Pilot mapping --------------------------------------------------------
    [Export] public ControlAxis PilotAxis { get; set; } = ControlAxis.None;

    /// <summary>Multiplicator on the pilot command. −1 for elevators on a
    /// normal-up tail (pitch-up ⇒ tail force down ⇒ TE-up deflection).</summary>
    [Export] public float EffectSign { get; set; } = 1f;

    /// <summary>0 = auto (wing side: left airfoil ⇒ −1, right ⇒ +1). ±1 = manual override.</summary>
    [Export] public float AileronSignOverride { get; set; } = 0f;

    /// <summary>Sign applied to the VISUAL rotation only (physics untouched).
    /// +1 = the mesh rotates the direction the physics sign implies (default,
    /// no change); −1 flips the drawn deflection. Set −1 on a surface whose
    /// drawn direction is backwards (e.g. the F5's elevators drew mirrored
    /// with the physics sign).</summary>
    [Export] public float VisualSign { get; set; } = 1f;

    /// <summary>Commanded deflection (deg). Set by the Pilot each frame.</summary>
    public float TargetDeflectionDeg { get; set; }

    /// <summary>Actual deflection (deg), rate-limited toward the target. Read by
    /// the aero math and the visual.</summary>
    public float CurrentDeflectionDeg { get; internal set; }

    /// <summary>Fraction of the airfoil's area this surface occupies.</summary>
    public float AreaFraction
    {
        get
        {
            float chord = Mathf.Clamp(ChordEnd - ChordStart, 0f, 1f);
            float span = Mathf.Clamp(SpanEnd - SpanStart, 0f, 1f);
            return chord * span;
        }
    }

    /// <summary>
    /// Move the actual deflection toward the target at the servo rate. Called
    /// each frame by the host <see cref="Airfoil"/>.
    /// </summary>
    internal void StepServo(float dt)
    {
        float maxDelta = ServoRateDegPerSec * dt;
        CurrentDeflectionDeg = Mathf.MoveToward(CurrentDeflectionDeg, TargetDeflectionDeg, maxDelta);
    }

    /// <summary>Clamp a command into this surface's authority limits.</summary>
    internal float ClampCommand(float cmdDeg) =>
        Mathf.Clamp(cmdDeg, MinDeflectionDeg, MaxDeflectionDeg);
}
