using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>Headless diagnostic probe. Phases:
///   0 (t&lt;2s):  level flight, aim ahead.
///   1 (2–6s):    aim 3° right — inside the cone (wings-level pitch+yaw).
///   2 (6–10s):   hold 3° right, add 10° up.
///   3 (10–14s):  aim 45° right — the aircraft rolls onto the bank.
///   4 (14–20s):  aim 45° right + 30° up — bank-hold-under-pitch test.
/// The only log is the pilot's [BANKHOLD] trace (tgt vs act while banked).
/// Run: godot --headless res://src/scenes/command_probe.tscn</summary>
public partial class CommandProbe : Node
{
    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private float _t;
    private float _peakG;

    public override void _Ready()
    {
        var scene = GD.Load<PackedScene>("res://src/vehicles/Aircraft/NATO/f5e.tscn");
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
        // Match the GAME's flight condition exactly: the flytest spawns the
        // F-5E at 300 m/s, throttle 1.0 (see the AircraftTest spawn in the
        // log). Aero moments scale ~v², so gains stable at 200 m/s are
        // over-gained at 300 — the probe MUST fly the same condition or it
        // disagrees with the game (it did: probe stable, game limit-cycling).
        _fm.ThrottleTarget = 1.0f;
        _fm.SetState(new Vector3(0f, 500f, 0f), new Vector3(300f, 0f, 0f), Basis.Identity);
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null || !_fm.ManualMode) return;
        _t += (float)delta;
        if (_t >= 20f) { GetTree().Quit(0); return; }

        // Aim script:
        //   phase 0 (t<2s):        level flight, aim ahead.
        //   phase 1 (2–6s):        3° right — INSIDE the cone (AimOnRangeDeg=5),
        //                          so the pilot flies with PITCH+YAW only, wings
        //                          level. This isolates the YAW axis (the previous
        //                          45° aim kept the mode in ROLL the whole run and
        //                          never tested in-cone yaw).
        //   phase 2 (6–10s):       hold 3° right, add 10° up — yaw tracking under
        //                          a mild pitch change, still wings-level.
        //   phase 3 (10–14s):      45° right — the bank-hold test (outside cone).
        //   phase 4 (14–20s):      45° right + 30° up — bank-hold-under-pitch.
        float lat, elev;
        string phase;
        if (_t < 2f) { lat = 0f; elev = 0f; phase = "level"; }
        else if (_t < 6f) { lat = 3f; elev = 0f; phase = "IN-CONE-YAW"; }
        else if (_t < 10f) { lat = 3f; elev = 10f; phase = "IN-CONE+PITCH"; }
        else if (_t < 14f) { lat = 45f; elev = 0f; phase = "ROLL "; }
        else { lat = 45f; elev = 60f; phase = "BANK+PITCH"; }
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
    }
}
