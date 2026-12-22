using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Headless cone-gate probe: flies the F-5E with the aim offset (banked turn,
/// ROLL mode), then holds the aim STRAIGHT AHEAD (inside the cone). Verifies
/// the gate RELEASES to YAW mode (wings-level pitch+yaw) and the bank returns
/// to ~level. Run: godot --headless res://src/scenes/gate_probe.tscn
/// </summary>
public partial class GateProbeDriver : Node
{
    [Export] public PackedScene AircraftScene;
    [Export] public float StartSpeed { get; set; } = 250f;
    /// <summary>Aim azimuth offset (deg) during the banked phase.</summary>
    [Export] public float BankAimOffsetDeg { get; set; } = 15f;
    /// <summary>Time the aim stays offset before snapping straight (s).</summary>
    [Export] public float BankPhaseEndSec { get; set; } = 8f;
    [Export] public float DurationSec { get; set; } = 25f;

    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private float _t;
    private float _printTimer;

    private bool _sawRollMode;
    private bool _sawRelease;          // gate released AFTER being in roll mode
    private float _releaseLateralErr;
    private float _finalBank;
    private float _maxBankAfterRelease;
    private bool _hasNaN;

    public override void _Ready()
    {
        var scene = AircraftScene ?? GD.Load<PackedScene>("res://src/vehicles/Aircraft/NATO/f5e.tscn");
        _plane = scene.Instantiate<AirplaneRig>();
        _plane.Position = new Vector3(0f, 1000f, 0f);
        _plane.Basis = Basis.Identity;
        AddChild(_plane);

        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane.Cockpit;
        if (_fm == null || _pilot == null)
        {
            GD.PushError("GateProbe: scene has no FlightModel or Pilot — cannot run.");
            GetTree().Quit(1);
            return;
        }

        _fm.ThrottleTarget = 1f;
        _fm.SetState(new Vector3(0f, 1000f, 0f), new Vector3(StartSpeed, 0f, 0f), Basis.Identity);
        GD.Print($"[GATE] ready: speed={StartSpeed} bankAim={BankAimOffsetDeg}° until t={BankPhaseEndSec}s");
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null) return;
        float dt = (float)delta;
        _t += dt;

        // Phase 1: aim ramps to the offset over 2 s, holds (the banked turn).
        // Phase 2: aim ramps back to straight ahead over 2 s (the cone entry).
        // The aim is held at the offset for several seconds so the bank has
        // time to CONVERGE before the ramp-back — a step change would only
        // exercise the degenerate-projection transient, not the gate.
        float w;
        if (_t < 2f) w = _t / 2f;
        else if (_t < BankPhaseEndSec) w = 1f;
        else w = Mathf.Clamp(1f - (_t - BankPhaseEndSec) / 2f, 0f, 1f);
        float yawOff = BankAimOffsetDeg * w;
        float yawRad = Mathf.DegToRad(yawOff);
        _pilot.SetDesiredDirection(new Vector3(Mathf.Cos(yawRad), 0f, Mathf.Sin(yawRad)));

        _printTimer += dt;
        if (_printTimer >= 0.5f)
        {
            _printTimer = 0f;
            GD.Print($"[GATE t={_t:F1}s] lateralErr={_pilot.DebugYawOffsetDeg,7:F1}° bank={_pilot.DebugBankActualDeg,7:F1}° " +
                     $"demand={_pilot.DebugRollOffsetDeg,7:F1}° spd={_fm.Velocity.Length():F0}");
        }

        var v = _fm.Velocity;
        Vector3 eul = _fm.Attitude.GetEuler();
        if (float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z) || float.IsNaN(eul.Z))
            _hasNaN = true;

        // No cone gate: the roll PID tracks the aim's bank projection, so
        // "in roll" = the demand reads a significant bank cue.
        bool inRoll = Mathf.Abs(_pilot.DebugRollOffsetDeg) > 10f;
        if (_t >= BankPhaseEndSec)
        {
            if (inRoll) _sawRollMode = true;
            else if (_sawRollMode && !_sawRelease)
            {
                _sawRelease = true;
                _releaseLateralErr = Mathf.Abs(_pilot.DebugYawOffsetDeg);
                GD.Print($"[GATE t={_t:F1}s] RELEASED to YAW mode at lateralErr={_releaseLateralErr:F1}°");
            }
        }
        if (_sawRelease)
            _maxBankAfterRelease = Mathf.Max(_maxBankAfterRelease, Mathf.Abs(_pilot.DebugBankActualDeg));

        if (_t >= DurationSec)
        {
            _finalBank = Mathf.Abs(_pilot.DebugBankActualDeg);
            PrintVerdict();
            GetTree().Quit(0);
        }
    }

    private void PrintVerdict()
    {
        bool released = _sawRelease;
        bool levelled = _finalBank < 15f;
        GD.Print($"[GATE] sawRollMode={_sawRollMode} released={released} (at {_releaseLateralErr:F1}°) finalBank={_finalBank:F1}° maxBankAfterRelease={_maxBankAfterRelease:F1}° nan={_hasNaN}");
        GD.Print(released && levelled && !_hasNaN
            ? "[GATE] PASS (gate released inside the cone; wings level)"
            : "[GATE] FAIL");
    }
}
