using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Headless STEP-RESPONSE probe for the flight control loops at a chosen speed
/// (the interactive test flies at 300 m/s — the headless flytests at 120 m/s
/// can't see that regime). Axis selected with the Probe export:
///   * pitch — aim steps up StepDeg (elevator)
///   * yaw   — aim steps left/right StepDeg (rudder)
///   * roll  — aim steps StepDeg to one side → the pilot banks → measures the
///     BANK response (aileron)
/// Reports per axis: overshoot, settle time, zero crossings (oscillation
/// half-cycles), steady p-p, peak rate, peak surface command.
///
/// Run:  godot --headless res://src/scenes/step_probe.tscn
/// Env overrides for sweeps: SP_Kp/SP_Ki/SP_Kd/SP_Rate (pitch),
/// SY_Kp/SY_Ki/SY_Kd/RY_Kp (yaw/roll), PROBE_AXIS.
/// </summary>
public partial class StepProbeDriver : Node
{
    [Export] public PackedScene AircraftScene;

    [Export] public float StartAltitude { get; set; } = 800f;
    [Export] public float StartSpeed { get; set; } = 300f;
    [Export] public float Throttle { get; set; } = 1f;
    [Export] public float HoldSec { get; set; } = 2f;
    [Export] public float StepDeg { get; set; } = 10f;
    [Export] public float StepSec { get; set; } = 2f;
    [Export] public float SettleSec { get; set; } = 8f;
    [Export] public float SettleBandDeg { get; set; } = 0.5f;

    /// <summary>Which loop to step: "pitch" (default), "yaw" or "roll".</summary>
    [Export] public string ProbeAxis { get; set; } = "pitch";

    /// <summary>OPEN-LOOP plant probe: hold the given surface at a fixed
    /// deflection and report the achieved heading (yaw) / pitch / bank after
    /// SettleSec. Bypasses the PID entirely — measures raw control authority.</summary>
    [Export] public string OpenLoopSurface { get; set; } = "";
    [Export] public float OpenLoopDeflectionDeg { get; set; } = 15f;
    [Export] public float OpenLoopReportAt { get; set; } = 6f;

    private bool _openLoopDone;

    private static string Env(string name, string fallback)
    {
        string v = OS.GetEnvironment(name);
        return string.IsNullOrEmpty(v) ? fallback : v;
    }

    private AirplaneRig _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private string _axis = "pitch";

    private float _t;
    private float _printTimer;

    // Step-window analysis (generic across axes: err = target − actual).
    private bool _stepping;
    private float _stepStartT;
    private float _maxOvershoot;      // deg past the target
    private float _minOvershoot;      // deg short of it (undershoot side)
    private float _peakRate;          // max |angular rate| on the probed axis
    private float _peakCmd;           // max |surface command| on the probed axis
    private float _peakBank;          // max |bank| (roll axis interest)
    private float _peakBeta;          // max |sideslip| (yaw axis interest)
    private int _zeroCrossings;
    private float _lastErr;
    private bool _lastErrValid;
    private float _settleTime = float.NaN;

    // Steady-window (after settle) p-p.
    private float _steadyErrMin = float.MaxValue;
    private float _steadyErrMax = float.MinValue;
    private bool _steadyStarted;

    private const float TotalDuration = 30f;

    public override void _Ready()
    {
        var scene = AircraftScene ?? GD.Load<PackedScene>("res://src/vehicles/Aircraft/f5e.tscn");
        _plane = scene.Instantiate<AirplaneRig>();
        _plane.Position = new Vector3(0f, StartAltitude, 0f);
        _plane.Basis = Basis.Identity;
        AddChild(_plane);

        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane.Cockpit;
        if (_fm == null || _pilot == null)
        {
            GD.PushError("StepProbe: scene has no FlightModel or Pilot — cannot run.");
            GetTree().Quit(1);
            return;
        }

        _fm.ThrottleTarget = Throttle;
        _fm.SetState(new Vector3(0f, StartAltitude, 0f), new Vector3(StartSpeed, 0f, 0f), Basis.Identity);

        _axis = (ProbeAxis ?? "pitch").Trim().ToLowerInvariant();
        string axisEnv = OS.GetEnvironment("PROBE_AXIS");
        if (!string.IsNullOrEmpty(axisEnv)) _axis = axisEnv.Trim().ToLowerInvariant();
        if (_axis != "pitch" && _axis != "yaw" && _axis != "roll")
        {
            GD.PushError($"StepProbe: unknown ProbeAxis '{ProbeAxis}' (use pitch/yaw/roll).");
            GetTree().Quit(1);
            return;
        }

        // Env overrides for the open-loop plant probe (no scene edits needed).
        string olSurface = Env("OL_Surface", OpenLoopSurface);
        string olDefl = Env("OL_Defl", OpenLoopDeflectionDeg.ToString());
        string olAt = Env("OL_At", OpenLoopReportAt.ToString());
        if (float.TryParse(olDefl, out var olD) && float.TryParse(olAt, out var olA))
        {
            OpenLoopSurface = olSurface;
            OpenLoopDeflectionDeg = olD;
            OpenLoopReportAt = olA;
        }

        // Debug: dump the rudder surface's live properties after scene load.
        if (!string.IsNullOrEmpty(OS.GetEnvironment("DUMP_RUDDER")))
        {
            int n = 0;
            foreach (var af in _plane.Airfoils)
                foreach (var s in af.Surfaces)
                    if (s != null && s.Kind == VehicularCombat.Shared.Components.ControlSurfaceKind.Rudder)
                    {
                        GD.Print($"[DUMP_RUDDER #{n}] af={af.Label} Label={s.Label} Kind={s.Kind} PilotAxis={s.PilotAxis} " +
                                 $"EffectSign={s.EffectSign} Min={s.MinDeflectionDeg} Max={s.MaxDeflectionDeg} " +
                                 $"ServoRate={s.ServoRateDegPerSec} Chord={s.ChordStart}..{s.ChordEnd} " +
                                 $"Target={s.TargetDeflectionDeg} Current={s.CurrentDeflectionDeg}");
                        n++;
                    }
            GD.Print($"[DUMP_RUDDER] pilot: YawKp={_pilot.YawKp} YawKi={_pilot.YawKi} YawKd={_pilot.YawKd} " +
                     $"CmdRate={_pilot.CommandRateDegPerSec} MaxCmd={_pilot.MaxCommandDeg} " +
                     $"finDamp={_fm.YawRateDampingRatio} yawStiff={_fm.YawStiffness}");
        }

        // Optional env-var overrides for fast parameter sweeps without editing
        // the scene. Pitch: SP_Kp/SP_Ki/SP_Kd/SP_Rate.
        // Yaw: SY_Kp/SY_Ki/SY_Kd/SY_Rate. Roll: SR_Kp/SR_Ki/SR_Kd.
        float P(string name, float fallback)
        {
            string v = OS.GetEnvironment(name);
            return float.TryParse(v, out var parsed) ? parsed : fallback;
        }
        if (_axis == "pitch")
        {
            _pilot.PitchKp = P("SP_Kp", _pilot.PitchKp);
            _pilot.PitchKi = P("SP_Ki", _pilot.PitchKi);
            _pilot.PitchKd = P("SP_Kd", _pilot.PitchKd);
            _pilot.CommandRateDegPerSec = P("SP_Rate", _pilot.CommandRateDegPerSec);
        }
        else if (_axis == "yaw")
        {
            _pilot.YawKp = P("SY_Kp", _pilot.YawKp);
            _pilot.YawKi = P("SY_Ki", _pilot.YawKi);
            _pilot.YawKd = P("SY_Kd", _pilot.YawKd);
            _pilot.CommandRateDegPerSec = P("SY_Rate", _pilot.CommandRateDegPerSec);
            _fm.YawRateDampingRatio = P("SY_FinDamp", _fm.YawRateDampingRatio);
            _fm.YawStiffness = P("SY_FinStiff", _fm.YawStiffness);
        }
        else
        {
            _pilot.RollKp = P("SR_Kp", _pilot.RollKp);
            _pilot.RollKi = P("SR_Ki", _pilot.RollKi);
            _pilot.RollKd = P("SR_Kd", _pilot.RollKd);
        }

        GD.Print($"[STEPPROBE] ready: axis={_axis} v={StartSpeed} throttle={Throttle} step={StepDeg}° at t={HoldSec}s  " +
                 (_axis == "pitch"
                     ? $"Kp={_pilot.PitchKp} Ki={_pilot.PitchKi} Kd={_pilot.PitchKd} cmdRate={_pilot.CommandRateDegPerSec}"
                     : _axis == "yaw"
                         ? $"Kp={_pilot.YawKp} Ki={_pilot.YawKi} Kd={_pilot.YawKd} cmdRate={_pilot.CommandRateDegPerSec}"
                         : $"Kp={_pilot.RollKp} Ki={_pilot.RollKi} Kd={_pilot.RollKd} cmdRate={_pilot.CommandRateDegPerSec}"));
    }

    public override void _Process(double delta)
    {
        if (_fm == null || _pilot == null) return;
        float dt = (float)delta;
        _t += dt;

        // OPEN-LOOP plant probe: hold one surface at a fixed deflection, no PID.
        if (!string.IsNullOrEmpty(OpenLoopSurface))
        {
            _pilot.SetDesiredDirection(Vector3.Right); // keep aim neutral (rudder idle)
            var kind = OpenLoopSurface.Trim().ToLowerInvariant() switch
            {
                "rudder" => VehicularCombat.Shared.Components.ControlSurfaceKind.Rudder,
                "elevator" => VehicularCombat.Shared.Components.ControlSurfaceKind.Elevator,
                "aileron" => VehicularCombat.Shared.Components.ControlSurfaceKind.Aileron,
                _ => VehicularCombat.Shared.Components.ControlSurfaceKind.None,
            };
            if (kind == VehicularCombat.Shared.Components.ControlSurfaceKind.None)
            {
                GD.PushError($"StepProbe: unknown OpenLoopSurface '{OpenLoopSurface}'.");
                GetTree().Quit(1);
                return;
            }
            _pilot.RouteCommandsForProbe(_plane, kind, OpenLoopDeflectionDeg);
            _printTimer += dt;
            if (_printTimer >= 0.5f)
            {
                _printTimer = 0f;
                Vector3 eul = _fm.Attitude.GetEuler();
                Vector3 vBody = _fm.Attitude.Transposed() * _fm.Velocity;
                float beta = _fm.Velocity.Length() > 5f
                    ? Mathf.RadToDeg(Mathf.Atan2(-vBody.Z, Mathf.Max(vBody.X, 0.01f))) : 0f;
                float hdg = Mathf.RadToDeg(Mathf.Atan2(_fm.Attitude.X.Z, _fm.Attitude.X.X));
                float defl = 0f;
                foreach (var af in _plane.Airfoils)
                    foreach (var s in af.Surfaces)
                        if (s != null && s.Kind == kind) defl = s.CurrentDeflectionDeg;
                GD.Print($"[STEPPROBE open] t={_t:F1}s spd={_fm.Velocity.Length():F0} hdg={hdg:F2}° " +
                         $"pitch={Mathf.RadToDeg(eul.Z):F2}° bank={Mathf.RadToDeg(eul.X):F2}° beta={beta:F2}° " +
                         $"rateY={Mathf.RadToDeg(_fm.AngularVelocity.Y):F2}°/s rateZ={Mathf.RadToDeg(_fm.AngularVelocity.Z):F2}°/s defl={defl:F1}°");
            }
            if (_t >= OpenLoopReportAt + HoldSec)
            {
                Vector3 eul = _fm.Attitude.GetEuler();
                float hdg = Mathf.RadToDeg(Mathf.Atan2(_fm.Attitude.X.Z, _fm.Attitude.X.X));
                GD.Print($"[STEPPROBE open] FINAL t={_t:F1}s hdg={hdg:F2}° pitch={Mathf.RadToDeg(eul.Z):F2}° bank={Mathf.RadToDeg(eul.X):F2}°");
                GetTree().Quit(0);
            }
            return;
        }

        // Aim: level until HoldSec, then step on the probed axis (held).
        //   pitch → aim elevation +StepDeg (measures the ELEVATOR response)
        //   yaw   → aim heading +StepDeg (measures the RUDDER response)
        //   roll  → aim heading +StepDeg (measures the AILERON/BANK response —
        //           the user-visible outcome is the same heading convergence)
        Vector3 aim = Vector3.Right;
        float stepRad = Mathf.DegToRad(StepDeg);
        if (_t >= HoldSec)
        {
            if (!_stepping) { _stepping = true; _stepStartT = _t; }
            if (_axis == "pitch")
                aim = new Vector3(Mathf.Cos(stepRad), Mathf.Sin(stepRad), 0f);
            else
                aim = new Vector3(Mathf.Cos(stepRad), 0f, Mathf.Sin(stepRad));
        }
        _pilot.SetDesiredDirection(aim);

        _printTimer += dt;
        if (_printTimer >= 0.25f)
        {
            _printTimer = 0f;
            PrintTelemetry();
        }

        // Debug: trace the routed rudder command vs actual deflection.
        if (!string.IsNullOrEmpty(OS.GetEnvironment("TRACE_RUDDER")))
        {
            foreach (var af in _plane.Airfoils)
                foreach (var s in af.Surfaces)
                    if (s != null && s.Kind == VehicularCombat.Shared.Components.ControlSurfaceKind.Rudder)
                        GD.Print($"[TRACE] t={_t:F2}s pilotYaw={_pilot.LastYawCmdDeg:F2} target={s.TargetDeflectionDeg:F2} current={s.CurrentDeflectionDeg:F2}");
        }

        // --- Analysis (only while stepping) -----------------------------------
        if (_stepping)
        {
            Vector3 eul = _fm.Attitude.GetEuler();
            float actual;   // the attitude quantity the loop is chasing
            float target;
            if (_axis == "pitch")
            {
                actual = Mathf.RadToDeg(eul.Z);
                target = StepDeg;
                _peakRate = Mathf.Max(_peakRate, Mathf.Abs(Mathf.RadToDeg(_fm.AngularVelocity.Z)));
                _peakCmd = Mathf.Max(_peakCmd, Mathf.Abs(_pilot.LastPitchCmdDeg));
            }
            else if (_axis == "yaw")
            {
                Vector3 fwd = _fm.Attitude.X;
                float hdg = Mathf.RadToDeg(Mathf.Atan2(fwd.Z, fwd.X));
                actual = Mathf.Wrap(hdg, -180f, 180f);
                target = StepDeg;
                _peakRate = Mathf.Max(_peakRate, Mathf.Abs(Mathf.RadToDeg(_fm.AngularVelocity.Y)));
                _peakCmd = Mathf.Max(_peakCmd, Mathf.Abs(_pilot.LastYawCmdDeg));
                // Sideslip: angle of the velocity off the nose (the rudder's
                // actual working variable — the weathercock model responds to it).
                Vector3 vBody = _fm.Attitude.Transposed() * _fm.Velocity;
                float spd = _fm.Velocity.Length();
                float beta = spd > 5f ? Mathf.Atan2(-vBody.Z, Mathf.Max(vBody.X, 0.01f)) : 0f;
                _peakBeta = Mathf.Max(_peakBeta, Mathf.Abs(Mathf.RadToDeg(beta)));
            }
            else
            {
                // Roll: same heading-convergence outcome as yaw, but the TURN is
                // made by the bank/aileron loop — track the heading AND the bank.
                Vector3 fwd = _fm.Attitude.X;
                float hdg = Mathf.RadToDeg(Mathf.Atan2(fwd.Z, fwd.X));
                actual = Mathf.Wrap(hdg, -180f, 180f);
                target = StepDeg;
                _peakRate = Mathf.Max(_peakRate, Mathf.Abs(Mathf.RadToDeg(_fm.AngularVelocity.X)));
                _peakCmd = Mathf.Max(_peakCmd, Mathf.Abs(_pilot.LastRollCmdDeg));
                _peakBank = Mathf.Max(_peakBank, Mathf.Abs(Mathf.RadToDeg(eul.X)));
            }
            float err = target - actual;   // + = actual lags behind the target

            // Overshoot tracking (after the first 0.3 s of the step, so the
            // initial transient toward the step isn't counted as overshoot).
            float sinceStep = _t - _stepStartT;
            if (sinceStep > 0.3f)
            {
                _maxOvershoot = Mathf.Max(_maxOvershoot, actual - target);
                _minOvershoot = Mathf.Min(_minOvershoot, actual - target);
            }

            // Zero crossings of the error = oscillation half-cycles.
            if (_lastErrValid && Mathf.Abs(_lastErr) > SettleBandDeg &&
                Mathf.Abs(err) > SettleBandDeg && _lastErr * err < 0f)
                _zeroCrossings++;
            _lastErr = err;
            _lastErrValid = true;

            // Settle time: first moment the error stays inside the band.
            if (float.IsNaN(_settleTime) && Mathf.Abs(err) <= SettleBandDeg && sinceStep > 0.5f)
                _settleTime = sinceStep;

            // Steady window p-p (after the step has settled).
            if (sinceStep >= SettleSec)
            {
                _steadyStarted = true;
                _steadyErrMin = Mathf.Min(_steadyErrMin, err);
                _steadyErrMax = Mathf.Max(_steadyErrMax, err);
            }
        }

        if (_t >= TotalDuration)
        {
            PrintVerdict();
            GetTree().Quit(0);
        }
    }

    private void PrintTelemetry()
    {
        var v = _fm.Velocity;
        Vector3 eul = _fm.Attitude.GetEuler();
        float aoaAvg = 0f;
        int nAf = 0;
        foreach (var af in _plane.Airfoils) { aoaAvg += af.AoADeg; nAf++; }
        aoaAvg = nAf > 0 ? aoaAvg / nAf : 0f;
        string attitude = _axis == "pitch"
            ? $"pitch={Mathf.RadToDeg(eul.Z):F2}° cmd={_pilot.LastPitchCmdDeg:F1}° rate={Mathf.RadToDeg(_fm.AngularVelocity.Z):F1}°/s G={_fm.LoadFactorG:F2}"
            : _axis == "yaw"
                ? $"hdg={Mathf.RadToDeg(Mathf.Atan2(_fm.Attitude.X.Z, _fm.Attitude.X.X)):F2}° cmd={_pilot.LastYawCmdDeg:F1}° rate={Mathf.RadToDeg(_fm.AngularVelocity.Y):F1}°/s beta={BetaDeg():F1}° G={_fm.LoadFactorG:F2}"
                : $"bank={Mathf.RadToDeg(eul.X):F2}° cmd={_pilot.LastRollCmdDeg:F1}° rate={Mathf.RadToDeg(_fm.AngularVelocity.X):F1}°/s G={_fm.LoadFactorG:F2}";
        GD.Print($"[STEPPROBE t={_t:F1}s] spd={v.Length():F0} m/s {attitude} aoa={aoaAvg:F1}°");
    }

    private float BetaDeg()
    {
        Vector3 vBody = _fm.Attitude.Transposed() * _fm.Velocity;
        float spd = _fm.Velocity.Length();
        return spd > 5f ? Mathf.RadToDeg(Mathf.Atan2(-vBody.Z, Mathf.Max(vBody.X, 0.01f))) : 0f;
    }

    private void PrintVerdict()
    {
        float pp = _steadyStarted ? _steadyErrMax - _steadyErrMin : 0f;
        GD.Print($"[STEPPROBE {_axis}] overshoot={_maxOvershoot:F2}° / undershoot={_minOvershoot:F2}°  " +
                 $"settleTime={(float.IsNaN(_settleTime) ? -1f : _settleTime):F1}s  " +
                 $"zeroCrossings={_zeroCrossings}  steadyP2P={pp:F2}°  " +
                 $"peakRate={_peakRate:F1}°/s  peakCmd={_peakCmd:F1}°" +
                 (_axis == "roll" ? $"  peakBank={_peakBank:F1}°" : "") +
                 (_axis == "yaw" ? $"  peakBeta={_peakBeta:F1}°" : ""));
        bool clean = _maxOvershoot < StepDeg * 0.25f && _zeroCrossings <= 2 && pp < 1.5f;
        GD.Print(clean ? "[STEPPROBE] PASS" : "[STEPPROBE] FAIL (overshoot/oscillation)");
    }
}
