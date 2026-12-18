using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Headless cone-entry gate diagnostic: flies a banked turn, returns the aim
/// to straight ahead, and logs the GATE STATE (mode, lateral error, cone
/// radius, bank, bank target) every 0.1 s to see EXACTLY what blocks the
/// ROLL→YAW transition at cone entry. Run: godot --headless res://src/scenes/gate_diag.tscn
/// </summary>
public partial class GateDiagDriver : Node
{
    [Export] public PackedScene AircraftScene;
    [Export] public float StartSpeed { get; set; } = 250f;
    [Export] public float BankAimOffsetDeg { get; set; } = 15f;
    [Export] public float BankPhaseEndSec { get; set; } = 8f;
    [Export] public float DurationSec { get; set; } = 30f;

    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private float _t;
    private float _printTimer;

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
            GD.PushError("GateDiag: scene has no FlightModel or Pilot — cannot run.");
            GetTree().Quit(1);
            return;
        }

        _fm.ThrottleTarget = 1f;
        _fm.SetState(new Vector3(0f, 1000f, 0f), new Vector3(StartSpeed, 0f, 0f), Basis.Identity);
        GD.Print($"[GATEDIAG] ready: speed={StartSpeed} bankAim={BankAimOffsetDeg}° until t={BankPhaseEndSec}s");
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null) return;
        float dt = (float)delta;
        _t += dt;

        float w;
        if (_t < 2f) w = _t / 2f;
        else if (_t < BankPhaseEndSec) w = 1f;
        else w = Mathf.Clamp(1f - (_t - BankPhaseEndSec) / 2f, 0f, 1f);
        float yawOff = BankAimOffsetDeg * w;
        float yawRad = Mathf.DegToRad(yawOff);
        _pilot.SetDesiredDirection(new Vector3(Mathf.Cos(yawRad), 0f, Mathf.Sin(yawRad)));

        _printTimer += dt;
        if (_printTimer >= 0.1f)
        {
            _printTimer = 0f;
            // Only log around the cone-entry window (t >= 7s) to keep it readable.
            if (_t >= BankPhaseEndSec - 1f)
                GD.Print($"[GATEDIAG t={_t:F2}s] mode={(_pilot.DebugTurnModeWeight > 0.5f ? "ROLL" : "YAW")} latErr={_pilot.DebugYawOffsetDeg,7:F1}° bank={_pilot.DebugBankActualDeg,7:F1}° bankTarget={_pilot.DebugBankTargetDeg,7:F1}° demand={_pilot.DebugBankDemandDeg,7:F1}° spd={_fm.Velocity.Length():F0}");
        }

        if (_t >= DurationSec) GetTree().Quit(0);
    }
}
