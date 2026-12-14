using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>Headless diagnostic probe. Phases:
///   0 (t&lt;2s):  level flight, aim ahead.
///   1 (2–6s):    aim 60° RIGHT — the aircraft rolls onto the bank.
///   2 (6–14s):   aim 60° right + 30° UP — the aircraft must HOLD the bank
///                while it pitches up. This is the bank-hold-under-pitch test.
/// Tracks bank target vs actual, the raw bank demand, the gate mode, and the
/// pitch command every 0.25 s so we can see exactly what drags the bank.
/// Run: godot --headless res://src/scenes/command_probe.tscn</summary>
public partial class CommandProbe : Node
{
    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private float _t;
    private float _nextPrint;
    private float _peakG;

    public override void _Ready()
    {
        var scene = GD.Load<PackedScene>("res://src/vehicles/Aircraft/f5e.tscn");
        _plane = scene.Instantiate<AirplaneRig>();
        AddChild(_plane);
        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane.Cockpit;
        if (_fm == null || _pilot == null) { GD.Print("PROBE: missing parts"); GetTree().Quit(1); return; }
        Callable.From(Start).CallDeferred();
    }

    private void Start()
    {
        _fm.ManualMode = true;
        _pilot.ManualMode = true;
        _fm.ThrottleTarget = 0.7f;
        _fm.SetState(new Vector3(0f, 500f, 0f), new Vector3(200f, 0f, 0f), Basis.Identity);
        GD.Print($"[PROBE] bank-hold test: Kp={_pilot.PitchKp} Ki={_pilot.PitchKi} Kd={_pilot.PitchKd} MaxG={_pilot.MaxLoadFactorG} MaxBank={_pilot.MaxBankDeg}");
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null || !_fm.ManualMode) return;
        _t += (float)delta;
        if (_t >= 14f) { GetTree().Quit(0); return; }

        // Aim script: phase 1 = 45° right; phase 2 = 45° right + 30° up.
        // (45° bank is physically sustainable at 200 m/s — 90° bank needs 19g
        // to hold altitude, which the aircraft can't produce, so the bank
        // unwinds no matter what the control law does. 45° bank + 30° climb
        // needs ~1.4g, well within the 9g limit.)
        float lat = _t >= 2f ? 45f : 0f;
        float elev = _t >= 6f ? 30f : 0f;
        float latRad = Mathf.DegToRad(lat);
        float elevRad = Mathf.DegToRad(elev);
        Vector3 aim = new Vector3(
            Mathf.Cos(latRad) * Mathf.Cos(elevRad),
            Mathf.Sin(elevRad),
            -Mathf.Sin(latRad) * Mathf.Cos(elevRad)); // right = -Z
        _pilot.SetDesiredDirection(aim);

        _fm.ManualStep(1f / 240f);
        foreach (var af in _plane.Airfoils) af.ManualStep(1f / 240f);
        _pilot.ManualStep(1f / 240f);
        _peakG = Mathf.Max(_peakG, _fm.LoadFactorG);

        if (_t >= _nextPrint)
        {
            _nextPrint += 0.25f;
            float noseElev = Mathf.RadToDeg(Mathf.Asin(_fm.Attitude.X.Y));
            string phase = _t < 2f ? "level" : (_t < 6f ? "ROLL " : "BANK+PITCH");
            Vector3 nose = _fm.Attitude.X.Normalized();
            float headingDeg = Mathf.RadToDeg(Mathf.Atan2(-nose.Z, nose.X));
            float rollErr = _pilot.DebugBankTargetDeg - _pilot.DebugBankActualDeg;
            GD.Print($"[PROBE {phase} t={_t:F2}s] bank={_pilot.DebugBankActualDeg,7:F1}° tgt={_pilot.DebugBankTargetDeg,7:F1}° err={rollErr,6:F1}° demand={_pilot.DebugBankDemandDeg,7:F1}° mode={(_pilot.DebugTurnModeWeight > 0.5f ? "ROLL" : "YAW")} rCmd={_pilot.LastRollCmdDeg,6:F1}° bRate={_pilot.DebugBankRateDegPerSec,7:F1}°/s | noseElev={noseElev,6:F1}° noseHdg={headingDeg,6:F1}° pCmd={_pilot.LastPitchCmdDeg,6:F1}° pRate={_pilot.DebugPitchRateDegPerSec,7:F1}°/s G={_fm.LoadFactorG:F2} spd={_fm.Velocity.Length():F0}");
        }
    }

    public override void _ExitTree()
    {
        GD.Print($"[PROBE] peakG={_peakG:F2}");
    }
}
