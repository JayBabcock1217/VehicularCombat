using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Headless FLIGHT-TEST DRIVER: no network, no rendering. Instantiates the F-5E
/// scene, gives it speed + throttle, and flies it through a scripted sequence
/// (level → left turn → climb → level) by feeding the <see cref="Pilot"/> a
/// desired direction — exactly what the client does from the mouse. Every second
/// it prints telemetry (position, speed, heading, AoA, pilot commands, attitude)
/// and at the end prints a PASS/FAIL verdict:
///   * no NaN in position / velocity / attitude,
///   * altitude stays within bounds (didn't crash / fly off),
///   * the turn actually executed (heading change ≥ MinTurnDegrees).
///
/// Run:  godot --headless res://src/scenes/flytest.tscn
/// </summary>
public partial class FlyTestDriver : Node
{
    /// <summary>The aircraft scene to fly (defaults to the F-5E).</summary>
    [Export] public PackedScene AircraftScene;

    [Export] public float StartAltitude { get; set; } = 60f;
    [Export] public float StartSpeed { get; set; } = 60f;
    [Export] public float Throttle { get; set; } = 1f;
    [Export] public float DurationSec { get; set; } = 60f;
    [Export] public float TurnDegrees { get; set; } = 45f;
    [Export] public float ClimbDegrees { get; set; } = 20f;
    [Export] public float MinAltitude { get; set; } = 20f;
    [Export] public float MaxAltitude { get; set; } = 250f;
    [Export] public float MinTurnDegrees { get; set; } = 30f;

    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;

    private float _t;
    private float _printTimer;

    // Verdict bookkeeping.
    private bool _hasNaN;
    private float _minAlt = float.MaxValue;
    private float _maxAlt = float.MinValue;
    private float _turnStartHeading;
    private float _turnEndHeading;

    // Tracking quality: how closely the plane follows the desired direction.
    //   velErr  = angle between the VELOCITY direction and the desired direction
    //              (is the plane actually going where it's pointed?)
    //   noseErr = angle between the NOSE (attitude +X) and the desired direction
    //              (is the plane pointing where it's pointed?)
    // Averaged over the whole run (including the level-out settle at the end).
    private float _velErrSum;
    private float _noseErrSum;
    private int _errCount;
    private float _velErrMax;
    private float _noseErrMax;

    // STEADY-STATE error: measured only after the target has stopped moving
    // (t ≥ 45 s, the level-out phase). This is the true "does the plane converge
    // to where the camera points" number — the turn transient (where the target
    // is moving fast and the velocity necessarily lags the nose by the slip angle)
    // is excluded. The OUTER loop is a FLIGHT-PATH controller (it drives the
    // VELOCITY direction to the target), so the steady-state VELOCITY error is the
    // meaningful convergence number. (The nose is offset from the flight path by
    // the trim AoA — the nose must point up to generate lift — so steady-state
    // nose error is NOT a tracking error; we report it for reference only.)
    private float _steadyVelErrSum;
    private float _steadyNoseErrSum;
    private int _steadyCount;

    public override void _Ready()
    {
        var scene = AircraftScene ?? GD.Load<PackedScene>("res://src/vehicles/Aircraft/NATO/f5e.tscn");
        _plane = scene.Instantiate<AirplaneRig>();
        _plane.Position = new Vector3(0f, StartAltitude, 0f);
        _plane.Basis = Basis.Identity;
        AddChild(_plane); // subtree gets _Ready'd here; FlightModel schedules its deferred init

        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane.Cockpit;
        if (_fm == null || _pilot == null)
        {
            GD.PushError("FlyTest: scene has no FlightModel or Pilot — cannot run.");
            GetTree().Quit(1);
            return;
        }

        _fm.ThrottleTarget = Throttle;
        // Seed velocity + attitude now. The FlightModel's deferred init re-reads
        // position/attitude from the node (which we set above) but never touches
        // velocity, so this seed survives.
        _fm.SetState(new Vector3(0f, StartAltitude, 0f), new Vector3(StartSpeed, 0f, 0f), Basis.Identity);
        _turnStartHeading = HeadingOf(new Vector3(StartSpeed, 0f, 0f));
        GD.Print($"[FLYTEST] ready: throttle={Throttle} pilot={_pilot.Name} airfoils={_plane.Airfoils.Count}");
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null) return;
        float dt = (float)delta;
        _t += dt;

        // Scripted flight path: feed the Pilot the desired direction (what the
        // client does from the mouse each frame).
        _pilot.SetDesiredDirection(DesiredDirection(_t));

        // Telemetry every second.
        _printTimer += dt;
        if (_printTimer >= 1f)
        {
            _printTimer = 0f;
            PrintTelemetry();
        }

        // Verdict bookkeeping.
        var p = _fm.Position;
        var v = _fm.Velocity;
        Vector3 eul = _fm.Attitude.GetEuler();
        if (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z) ||
            float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z) ||
            float.IsNaN(eul.X) || float.IsNaN(eul.Y) || float.IsNaN(eul.Z))
            _hasNaN = true;
        _minAlt = Mathf.Min(_minAlt, p.Y);
        _maxAlt = Mathf.Max(_maxAlt, p.Y);

        // Tracking quality vs the desired direction (the "camera pointing" target).
        Vector3 desired = DesiredDirection(_t);
        float velErr = Mathf.RadToDeg(v.Normalized().AngleTo(desired));
        float noseErr = Mathf.RadToDeg(_fm.Attitude.X.AngleTo(desired));
        _velErrSum += velErr;
        _noseErrSum += noseErr;
        _velErrMax = Mathf.Max(_velErrMax, velErr);
        _noseErrMax = Mathf.Max(_noseErrMax, noseErr);
        _errCount++;
        if (_t >= 45f)
        {
            _steadyVelErrSum += velErr;
            _steadyNoseErrSum += noseErr;
            _steadyCount++;
        }

        // Track the heading span during the turn phase (10..25 s).
        if (_t >= 10f && _t < 25f)
        {
            _turnStartHeading = Mathf.Min(_turnStartHeading, HeadingOf(v));
            _turnEndHeading = Mathf.Max(_turnEndHeading, HeadingOf(v));
        }

        if (_t >= DurationSec)
        {
            PrintVerdict();
            GetTree().Quit(0);
        }
    }

    /// <summary>The scripted desired flight direction for time t (seconds).</summary>
    private Vector3 DesiredDirection(float t)
    {
        const float blend = 2.5f;
        float turnRad = Mathf.DegToRad(TurnDegrees);
        float climbRad = Mathf.DegToRad(ClimbDegrees);
        Vector3 turnDir = new Vector3(Mathf.Cos(turnRad), 0f, Mathf.Sin(turnRad));
        Vector3 climbDir = new Vector3(Mathf.Cos(climbRad), Mathf.Sin(climbRad), 0f);

        // Phases: level [0,10], left turn [10,25], climb [25,40], level out [40,∞].
        if (t < 10f)
            return Vector3.Right;

        if (t < 25f)
        {
            float wTurn = Mathf.Min(Mathf.Clamp((t - 10f) / blend, 0f, 1f), 1f - Mathf.Clamp((t - 25f) / blend, 0f, 1f));
            return Vector3.Right.Lerp(turnDir, wTurn).Normalized();
        }

        if (t < 40f)
        {
            float wClimb = Mathf.Min(Mathf.Clamp((t - 25f) / blend, 0f, 1f), 1f - Mathf.Clamp((t - 40f) / blend, 0f, 1f));
            return Vector3.Right.Lerp(climbDir, wClimb).Normalized();
        }

        // Level out.
        float wLevel = Mathf.Clamp((t - 40f) / blend, 0f, 1f);
        return climbDir.Lerp(Vector3.Right, wLevel).Normalized();
    }

    /// <summary>Horizontal heading (deg): 0 = +X, positive = toward +Z (left).</summary>
    private static float HeadingOf(Vector3 v) => Mathf.RadToDeg(Mathf.Atan2(v.Z, v.X));

    private void PrintTelemetry()
    {
        var p = _fm.Position;
        var v = _fm.Velocity;
        float heading = HeadingOf(v);
        float aoa = 0f;
        int n = 0;
        foreach (var af in _plane.Airfoils) { aoa += af.AoADeg; n++; }
        aoa = n > 0 ? aoa / n : 0f;
        GD.Print($"[FLYTEST t={_t:F0}s] pos=({p.X:F0},{p.Y:F0},{p.Z:F0}) " +
                 $"spd={v.Length():F0} m/s hdg={heading:F0}° aoa={aoa:F1}° " +
                 $"G={_fm.LoadFactorG:F2} " +
                 $"pitch={_pilot.LastPitchCmdDeg:F1}° roll={_pilot.LastRollCmdDeg:F1}° " +
                 $"yaw={_pilot.LastYawCmdDeg:F1}° {SurfacesSummary()} " +
                 $"axis[pErr={_pilot.DebugPitchOffsetDeg:F1} rErr={_pilot.DebugRollOffsetDeg:F1} yErr={_pilot.DebugYawOffsetDeg:F1} " +
                 $"roll={_pilot.DebugRollTargetDeg:F1}° bank={_pilot.DebugBankActualDeg:F1}° " +
                 $"mode={(_pilot.DebugTurnModeWeight > 0.5f ? "ROLL" : "YAW")}({_pilot.DebugTurnModeWeight:F2}) " +
                 $"pRate={_pilot.DebugPitchRateDegPerSec:F1} bRate={_pilot.DebugBankRateDegPerSec:F1}] " +
                 $"engaged={_pilot.Engaged} grounded={_fm.Grounded}");
    }

    /// <summary>Per-kind ACTUAL surface deflection (deg): elevator / aileron / rudder.</summary>
    private string SurfacesSummary()
    {
        float elev = 0f, ail = 0f, rud = 0f;
        int ne = 0, na = 0, nr = 0;
        foreach (var af in _plane.Airfoils)
        {
            if (af.Surfaces == null) continue;
            foreach (var s in af.Surfaces)
            {
                if (s == null || s.Kind == ControlSurfaceKind.None) continue;
                switch (s.Kind)
                {
                    case ControlSurfaceKind.Elevator: elev += s.CurrentDeflectionDeg; ne++; break;
                    case ControlSurfaceKind.Aileron: ail += s.CurrentDeflectionDeg; na++; break;
                    case ControlSurfaceKind.Rudder: rud += s.CurrentDeflectionDeg; nr++; break;
                }
            }
        }
        elev = ne > 0 ? elev / ne : 0f;
        ail = na > 0 ? ail / na : 0f;
        rud = nr > 0 ? rud / nr : 0f;
        return $"[elev={elev:F1} ail={ail:F1} rud={rud:F1}]";
    }

    private void PrintVerdict()
    {
        float turnDelta = _turnEndHeading - _turnStartHeading;
        bool altOk = _minAlt >= MinAltitude && _maxAlt <= MaxAltitude;
        bool turnOk = Mathf.Abs(turnDelta) >= MinTurnDegrees;
        bool ok = !_hasNaN && altOk && turnOk;
        float velErrAvg = _errCount > 0 ? _velErrSum / _errCount : 0f;
        float noseErrAvg = _errCount > 0 ? _noseErrSum / _errCount : 0f;
        GD.Print($"[FLYTEST] minAlt={_minAlt:F1} maxAlt={_maxAlt:F1} turnDelta={turnDelta:F1}° nan={_hasNaN}");
        float steadyVelErr = _steadyCount > 0 ? _steadyVelErrSum / _steadyCount : 0f;
        float steadyNoseErr = _steadyCount > 0 ? _steadyNoseErrSum / _steadyCount : 0f;
        GD.Print($"[FLYTEST] tracking: velErr avg={velErrAvg:F1}° max={_velErrMax:F1}°  noseErr avg={noseErrAvg:F1}° max={_noseErrMax:F1}°");
        GD.Print($"[FLYTEST] steady-state (t≥45s, target static): velErr avg={steadyVelErr:F1}° (convergence to camera aim)  noseErr avg={steadyNoseErr:F1}° (≈ trim AoA, expected)");
        GD.Print(ok ? "[FLYTEST] PASS" : "[FLYTEST] FAIL");
    }
}
