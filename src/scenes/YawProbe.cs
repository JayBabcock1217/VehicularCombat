using Godot;
using System.Collections.Generic;
using VehicularCombat.Shared;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>TEMP probe. Phase 1 (t 3–5 s): pin rudder +25° open-loop and
/// least-squares-fit the yaw acceleration (plant measurement). Phase 2
/// (t ≥ 5.5 s): enable the PID and step the aim 30° LEFT; measure rise time,
/// overshoot and settling of the heading error.</summary>
public partial class YawProbe : Node
{
    private Pilot _pilot;
    private AirplaneRig _rig;
    private FlightModel _fm;
    private float _t;
    private float _maxDt;
    private readonly List<(float t, float w)> _samples = new();
    private bool _reported;
    private bool _closedLoop;
    private float _clStart;
    private float _peakOvershoot;   // most-negative heading (target is +30°)
    private float _riseT = -1f, _settleT = -1f;
    private float _lastErr;
    private const float StepDeg = 8f; // small aim step: the user's complaint case

    public override void _Ready()
    {
        Vehicles.Init(Mode.Client);
        _rig = GD.Load<PackedScene>("res://src/vehicles/Aircraft/f5e.tscn").Instantiate<AirplaneRig>();
        AddChild(_rig);
        _pilot = _rig.GetNode<Pilot>("Pilot");
        _fm = _rig.GetNode<FlightModel>("FlightModel");
        _fm.SetState(new Vector3(0f, 300f, 0f), new Vector3(300f, 0f, 0f), Basis.Identity);
        _fm.ThrottleTarget = 1.0f; // full throttle: hold speed high for the yaw test
        _pilot.Enabled = false;
    }

    public override void _Process(double delta)
    {
        _t += (float)delta;
        float dt = (float)delta;
        _maxDt = Mathf.Max(_maxDt, dt);

        Vector3 fwd = _fm.Attitude.X;
        float heading = Mathf.RadToDeg(Mathf.Wrap(Mathf.Atan2(fwd.Z, fwd.X), -Mathf.Pi, Mathf.Pi));
        float yawRate = Mathf.RadToDeg(_fm.AngularVelocity.Y);

        if (_t < 5.2f)
        {
            // --- Phase 1: open-loop pin ---
            bool pinned = _t > 3f && _t < 5f;
            _pilot.RouteCommandsForProbe(_rig, ControlSurfaceKind.Rudder, pinned ? 25f : 0f);
            if (pinned && _t > 3.2f)
                _samples.Add((_t, yawRate));

            if ((int)(_t * 5) != (int)((_t - delta) * 5))
                GD.Print($"[YAW1] t={_t:F2} {(pinned ? "PINNED" : "idle")} v={_fm.Velocity.Length():F0} heading={heading:F2}° ω={yawRate:F2}°/s");

            if (_t >= 5.05f && !_reported && _samples.Count > 10)
            {
                _reported = true;
                double st = 0, sw = 0, stt = 0, stw = 0;
                foreach (var (t, w) in _samples) { st += t; sw += w; stt += t * t; stw += t * w; }
                float n = _samples.Count;
                float slope = (float)((n * stw - st * sw) / (n * stt - st * st));
                GD.Print($"[YAW1] PLANT: +25° rudder -> {slope:F2}°/s² (n={n}, maxDt={_maxDt:F3}s)");
            }
        }
        else if (!_closedLoop)
        {
            // --- Phase 2: closed-loop step ---
            _closedLoop = true;
            _pilot.Enabled = true;
            // Kill the residual yaw rate from the open-loop pin so the D term
            // doesn't slam the rudder fighting a transient that isn't an error.
            _fm.SetAngularVelocity(Vector3.Zero);
            _clStart = _t + 0.4f; // give the PID a few frames to reset & settle
        }

        if (_closedLoop)
        {
            float step = StepDeg * Mathf.DegToRad(1f);
            _pilot.SetDesiredDirection(new Vector3(Mathf.Cos(step), 0f, Mathf.Sin(step)));

            float err = Mathf.Wrap(StepDeg - heading, -180f, 180f);
            float te = _t - _clStart;

            if (_riseT < 0f && heading >= StepDeg) _riseT = te;
            _peakOvershoot = Mathf.Min(_peakOvershoot, heading - StepDeg); // negative = past target
            if (_riseT >= 0f && Mathf.Abs(err) < 1f && Mathf.Abs(yawRate) < 2f)
            {
                if (_settleT < 0f) _settleT = te;
            }
            else if (_settleT < 0f && _riseT >= 0f && te > _riseT + 0.5f && Mathf.Abs(err) > 2f)
            {
                // left the settle band -> still oscillating; keep watching
            }

            if ((int)(_t * 5) != (int)((_t - delta) * 5))
                GD.Print($"[YAW2] t={te:F2} v={_fm.Velocity.Length():F0} heading={heading:F2}° err={err:F2}° ω={yawRate:F2}°/s cmd={_pilot.LastYawCmdDeg:F1}°");

            if (_t >= 16f)
            {
                GD.Print($"[YAW2] riseT={(_riseT >= 0 ? $"{_riseT:F2}s" : "NEVER")} overshoot={_peakOvershoot:F2}° settleT={(_settleT >= 0 ? $"{_settleT:F2}s" : "NEVER (>10s after rise)")}");
                GetTree().Quit(0);
            }
        }
    }
}
