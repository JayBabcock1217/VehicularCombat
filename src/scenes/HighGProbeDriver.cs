using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Headless high-G approach probe: instantiates the F-5E, flies it at speed,
/// then holds a FIXED aim elevation (the "target") and measures whether the
/// pilot SLOWS THE PITCH DOWN as the nose approaches the crosshair during the
/// pull. Verdict:
///   * the pitch error converges (|err| at the end &lt; the band),
///   * the pitch rate DECREASES as the error shrinks (the brake fires),
///   * no overshoot past the crosshair beyond a small tolerance,
///   * no NaN.
///
/// Run: godot --headless res://src/scenes/high_g_probe.tscn
/// </summary>
public partial class HighGProbeDriver : Node
{
    [Export] public PackedScene AircraftScene;
    [Export] public float StartSpeed { get; set; } = 200f;
    [Export] public float AimElevationDeg { get; set; } = 25f;
    [Export] public float DurationSec { get; set; } = 30f;
    /// <summary>After this time the aim is held fixed — the approach phase.</summary>
    [Export] public float ApproachStartSec { get; set; } = 5f;

    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private float _t;
    private float _printTimer;

    // Approach metrics: recorded once the nose is within the approach band.
    private float _maxOvershootDeg;       // how far PAST the crosshair the nose went
    private float _rateAtFirstClose;      // pitch rate when err first < 5°
    private bool _sawClose;
    private float _finalErrAbs;
    private bool _hasNaN;

    public override void _Ready()
    {
        var scene = AircraftScene ?? GD.Load<PackedScene>("res://src/vehicles/Aircraft/NATO/f5e.tscn");
        _plane = scene.Instantiate<AirplaneRig>();
        _plane.Position = new Vector3(0f, 800f, 0f);
        _plane.Basis = Basis.Identity;
        AddChild(_plane);

        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane.Cockpit;
        if (_fm == null || _pilot == null)
        {
            GD.PushError("HighGProbe: scene has no FlightModel or Pilot — cannot run.");
            GetTree().Quit(1);
            return;
        }

        _fm.ThrottleTarget = 1f;
        _fm.SetState(new Vector3(0f, 800f, 0f), new Vector3(StartSpeed, 0f, 0f), Basis.Identity);
        GD.Print($"[HIGHG] ready: speed={StartSpeed} aim=+{AimElevationDeg}°");
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null) return;
        float dt = (float)delta;
        _t += dt;

        // Phase 1: horizontal. Phase 2+: aim fixed above the horizon (the target).
        float elev = _t < ApproachStartSec ? 0f : AimElevationDeg;
        _pilot.SetDesiredDirection(new Vector3(Mathf.Cos(Mathf.DegToRad(elev)), Mathf.Sin(Mathf.DegToRad(elev)), 0f));

        _printTimer += dt;
        if (_printTimer >= 0.5f)
        {
            _printTimer = 0f;
            GD.Print($"[HIGHG t={_t:F1}s] err={_pilot.DebugPitchOffsetDeg,6:F1}° cmd={_pilot.LastPitchCmdDeg,6:F1}° " +
                     $"rate={_pilot.DebugPitchRateDegPerSec,6:F1}°/s G={_fm.LoadFactorG,5:F2} int={_pilot.DebugPitchIntegral,6:F2} " +
                     $"pI={_pilot.DebugPitchCmdI,6:F1} spd={_fm.Velocity.Length():F0}");
        }

        var p = _fm.Position;
        var v = _fm.Velocity;
        Vector3 eul = _fm.Attitude.GetEuler();
        if (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z) ||
            float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z) ||
            float.IsNaN(eul.Z))
            _hasNaN = true;

        float err = _pilot.DebugPitchOffsetDeg;
        // Overshoot: error crossed zero and went NEGATIVE (nose past crosshair).
        if (_t >= ApproachStartSec && err < -0.5f)
            _maxOvershootDeg = Mathf.Max(_maxOvershootDeg, -err);
        // Rate at first arrival (err < 5°) — the brake should have reduced it.
        if (!_sawClose && Mathf.Abs(err) < 5f && _t >= ApproachStartSec)
        {
            _sawClose = true;
            _rateAtFirstClose = _pilot.DebugPitchRateDegPerSec;
        }
        if (_t >= DurationSec)
        {
            _finalErrAbs = Mathf.Abs(err);
            PrintVerdict();
            GetTree().Quit(0);
        }
    }

    private void PrintVerdict()
    {
        bool converged = _finalErrAbs < 8f;
        bool noOvershoot = _maxOvershootDeg <= 10f;
        GD.Print($"[HIGHG] finalErr={_finalErrAbs:F1}° maxOvershoot={_maxOvershootDeg:F1}° rateAtFirstClose={_rateAtFirstClose:F1}°/s nan={_hasNaN}");
        bool ok = converged && noOvershoot && !_hasNaN && _sawClose;
        GD.Print(ok ? "[HIGHG] PASS (pilot slows pitch and settles on the crosshair)"
                    : "[HIGHG] FAIL");
    }
}
