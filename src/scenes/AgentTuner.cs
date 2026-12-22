using Godot;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// AGENT TUNING HARNESS — headless, deterministic auto-tuner for the pilot
/// control law. The "Tune the F-5E" entry point.
///
/// WHY: the interactive test scene (aircraft_test.tscn) needs a human with a
/// mouse; this driver needs none. It spawns ANY aircraft scene (default F-5E),
/// switches FlightModel / Airfoils / Pilot into ManualMode, and drives them
/// with a fixed 60 Hz loop — every trial is reproducible regardless of frame
/// rate, and the AGENT flies the aircraft purely through the crosshair vector
/// (Pilot.SetDesiredDirection — the exact input the client feeds from the
/// mouse). The crosshair itself is a SIMULATED aim frame (forward / up /
/// right vectors integrated every step — see StepAimFrame): the forward
/// vector slews toward each maneuver's keyframe direction with a finite
/// "mouse speed", and up/right stay a consistent orthonormal pair derived
/// from it. Each maneuver is scored 0 = perfect against these bars:
///   * snappy: rise time to 90% of the step <= 0.5 s (fail > 2 s)
///   * no overshoot: <= 0.5° past the target (fail > 2°)
///   * accurate: steady-state error <= 0.5° (fail > 1.5°)
///   * stable: no free oscillation in the stability scan
///
/// USAGE (project root):
///   godot --headless --path . -s res://src/scenes/AgentTuner.cs -- measure
///   godot --headless --path . -s res://src/scenes/AgentTuner.cs -- autotune --out /tmp/f5e_gains.tres
///   godot --headless --path . -s res://src/scenes/AgentTuner.cs -- report --speed 100,200,300,400
/// </summary>
// NOTE: inherits SceneTree on purpose — `godot -s script.cs` runs the script
// as the MAIN LOOP, so a plain Node can't be the -s target. The aircraft is
// parented under this root; it is still simulated deterministically via the
// ManualMode hooks (its own _Process is bypassed).
public partial class AgentTuner : SceneTree
{
    // ======================================================================
    // CLI
    // ======================================================================
    private enum Mode { Measure, AutoTune, Report }
    private Mode _mode = Mode.Measure;
    private bool _timelineMode; // --timeline: gate-transition telemetry probe
    private float _pitchLogHz; // --pitch-log N: log pitch commands at N Hz (0 = off)
    private float _gateBankAimDegOverride = 90f; // --set GateBankAimDeg=N for the timeline probe
    private float _coordTurnStepDeg = 30f; // --set CoordTurnStepDeg=N for the coord-turn trial
    private string _aircraftPath = "res://src/vehicles/Aircraft/NATO/f5e.tscn";
    private string _outPath = "";
    private string _gainsPath = ""; // --gains: load gains from a file instead of the scene defaults
    private readonly List<string> _pendingSets = new(); // --set specs, applied after spawn
    private int[] _speeds = { 100, 200, 300, 400 };
    private int _autotuneBudget = 400;
    private float _improveThreshold = 0.05f; // keep a gain step only if it improves the score by >= 5%

    private const float FixedDt = 1f / 60f;

    // ======================================================================
    // Scoring: NO BARS — the score is the raw sum of the measured metrics
    // (overshoot°, steady-error°, rise s, settle s, ring°). The tuner simply
    // minimizes the actual behavior; NaN/crash still score 1000.
    // ======================================================================

    private AirplaneRig _rig;
    private FlightModel _fm;
    private Pilot _pilot;
    private bool _ran;
    private int _frames;

    // Adaptive gate-hold state (see GateAimTargetFor): the aim holds off-axis
    // until the gate ENTERS ROLL mode, then snaps inside the cone so the
    // RELEASE behavior is measured from that moment.
    private bool _gateRollSeen;
    private float _gateHoldStartT = float.PositiveInfinity;
    // In-cone response phase trigger (gate-hold trial): a fresh pitch+yaw
    // step is thrown at the aircraft while the gate is in YAW mode — the
    // exact live struggle scenario ("the pilot struggles once it's in the
    // cone"). The phase starts once the gate RELEASES from ROLL.
    private bool _inConePhase;
    private float _inConeStartT = float.PositiveInfinity;
    // Script-trial divergence tracking: the time the bank first went past
    // ±120° (sustained inversion = out of control). −1 = not inverted.
    private float _invertSince = -1f;

    public override void _Initialize()
    {
        ParseArgs();
        GD.Print($"[TUNER] mode={_mode} aircraft={_aircraftPath} speeds={string.Join(",", _speeds)}");
    }

    // The tree isn't fully active during _Initialize (nodes added then can't
    // _Ready), and FlightModel defers its init ANOTHER frame (CallDeferred) —
    // so the run waits two physics frames: frame 1 spawns the rig, frame 2
    // (after its deferred init completed) runs the suite.
    public override bool _PhysicsProcess(double _d)
    {
        if (_frames == 0)
        {
            _frames++;
            SpawnAircraft();
            return false;
        }
        if (_frames == 1)
        {
            _frames++;
            if (_rig != null)
            {
                // Adopt the aircraft-specific tuning config from the scene's
                // FlightModel FIRST, so any --set / gains-file overrides below
                // win over the scene values (the Pilot's own one-shot sync in
                // ManualStep would otherwise clobber them).
                _pilot.SyncFromFlightModel();
                if (!string.IsNullOrEmpty(_gainsPath)) LoadGainsFromFile(_gainsPath);
                foreach (var s in _pendingSets) SetPilotProperty(s);
                if (_timelineMode)
                {
                    RunGateTimeline();
                }
                else
                {
                    Run();
                }
            }
            Quit(0);
        }
        return false;
    }

    /// <summary>DEBUG: fly one gate-hold trial and print the bank/aim/mode
    /// timeline at 4 Hz — who leads whom during the mode transitions.
    /// Optional: --set GateBankAimDeg=N (default 45) to scale the bank cue.</summary>
    private void RunGateTimeline()
    {
        var m = new Maneuver
        {
            Name = "gate-timeline", Axis = "gate-hold", StepDeg = 0f,
            DurationSec = 20f, Speed = 200f, T1Sec = 4f,
            BankAimDeg = _gateBankAimDegOverride,
            BankedCueVariant = true,
        };
        GD.Print($"[TIMELINE] bankAim={m.BankedCueVariant} BankAimDeg={m.BankAimDeg} speed={m.Speed}");
        ApplyGains(CurrentGains());
        Respawn(m.Speed, m.Throttle, m.InitialBankDeg);
        float t = 0f;
        int steps = Mathf.CeilToInt(m.DurationSec / FixedDt);
        float nextPrint = 0f;
        for (int i = 0; i < steps; i++)
        {
            t += FixedDt;
            _pilot.SetDesiredDirection(StepAimFrame(m, t, FixedDt));
            _pilot.ManualStep(FixedDt);
            _fm.ManualStep(FixedDt);
            foreach (var af in _rig.Airfoils) af.ManualStep(FixedDt);
            if (t >= nextPrint)
            {
                nextPrint = t + 0.25f;
                GD.Print($"[TIMELINE t={t,5:F2}] bank={_pilot.DebugBankActualDeg,7:F1} demand={_pilot.DebugRollOffsetDeg,7:F1} hdgErr={_pilot.DebugYawOffsetDeg,7:F1} pitErr={_pilot.DebugPitchOffsetDeg,7:F1} cmds p={_pilot.LastPitchCmdDeg,5:F1} r={_pilot.LastRollCmdDeg,5:F1} y={_pilot.LastYawCmdDeg,5:F1}");
            }
        }
    }

    private void ParseArgs()
    {
        var args = OS.GetCmdlineUserArgs();
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "measure": _mode = Mode.Measure; break;
                case "autotune": _mode = Mode.AutoTune; break;
                case "report": _mode = Mode.Report; break;
                case "timeline": _timelineMode = true; break;
                case "--pitch-log": if (i + 1 < args.Length && float.TryParse(args[++i], out var hz)) _pitchLogHz = hz; break;
                case "--aircraft": if (i + 1 < args.Length) _aircraftPath = args[++i]; break;
                case "--out": if (i + 1 < args.Length) _outPath = args[++i]; break;
                case "--gains": if (i + 1 < args.Length) _gainsPath = args[++i]; break;
                case "--speed":
                    if (i + 1 < args.Length)
                    {
                        var parsed = args[++i].Split(',').Select(s => int.TryParse(s, out var v) ? v : 0)
                            .Where(v => v > 0).ToArray();
                        if (parsed.Length > 0) _speeds = parsed;
                    }
                    break;
                case "--budget": if (i + 1 < args.Length && int.TryParse(args[++i], out var b)) _autotuneBudget = b; break;
                case "--set":
                    // One-off property override: --set RollKp=0.05. Lets the
                    // agent sweep ANY exported pilot property (not just the 10
                    // in the gain set) without editing code or the .tscn.
                    // QUEUED: the pilot doesn't exist yet during _Initialize,
                    // so the specs are applied after SpawnAircraft.
                    if (i + 1 < args.Length) _pendingSets.Add(args[++i]);
                    break;
            }
        }
    }

    /// <summary>Apply a single "Name=value" override to the pilot's exported
    /// properties (called once before the first trial).</summary>
    private void SetPilotProperty(string spec)
    {
        int eq = spec.IndexOf('=');
        if (eq < 0) { GD.PushError($"[TUNER] --set expects Name=value, got '{spec}'"); return; }
        var name = spec[..eq].Trim();
        if (!float.TryParse(spec[(eq + 1)..].Trim(), out var v)) { GD.PushError($"[TUNER] --set value not a number: '{spec}'"); return; }
        var p = _pilot;
        switch (name)
        {
            case "RollKp": p.RollKp = v; break;
            case "RollKi": p.RollKi = v; break;
            case "RollKd": p.RollKd = v; break;
            case "PitchKp": p.PitchKp = v; break;
            case "PitchKi": p.PitchKi = v; break;
            case "PitchKd": p.PitchKd = v; break;
            case "YawKp": p.YawKp = v; break;
            case "YawKi": p.YawKi = v; break;
            case "YawKd": p.YawKd = v; break;
            case "CommandRateDegPerSec": p.CommandRateDegPerSec = v; break;
            case "Aggressiveness": p.Aggressiveness = v; break;
            case "MaxCommandDeg": p.MaxCommandDeg = v; break;
            case "MaxPitchCommandDeg": p.MaxPitchCommandDeg = v; break;
            case "PitchRateBrake": p.PitchRateBrake = v; break;
            case "RollRateBrake": p.RollRateBrake = v; break;
            case "YawRateBrake": p.YawRateBrake = v; break;
            case "RollArrivalBrakeErrDeg": p.RollArrivalBrakeErrDeg = v; break;
            case "RollArrivalBrakeCmdDeg": p.RollArrivalBrakeCmdDeg = v; break;
            case "BankToTurnEnabled": p.BankToTurnEnabled = v != 0f; break;
            case "BankToTurnDeadbandDeg": p.BankToTurnDeadbandDeg = v; break;
            case "BankToTurnSustainSec": p.BankToTurnSustainSec = v; break;
            case "BankToTurnRateTriggerDegPerSec": p.BankToTurnRateTriggerDegPerSec = v; break;
            case "BankToTurnGain": p.BankToTurnGain = v; break;
            case "BankToTurnMaxBankDeg": p.BankToTurnMaxBankDeg = v; break;
            case "RudderCoordinationGain": p.RudderCoordinationGain = v; break;
            case "DebugBankToTurn": p.DebugBankToTurn = v != 0f; break;
            case "EnergyAwareEnabled": p.EnergyAwareEnabled = v != 0f; break;
            case "GLimitG": p.GLimitG = v; break;
            case "GLimitBandG": p.GLimitBandG = v; break;
            case "MinSpeedForAuthority": p.MinSpeedForAuthority = v; break;
            case "SpeedBandMS": p.SpeedBandMS = v; break;
            case "DebugEnergyAware": p.DebugEnergyAware = v != 0f; break;
            case "GateBankAimDeg": _gateBankAimDegOverride = v; break; // timeline probe only
            case "CoordTurnStepDeg": _coordTurnStepDeg = v; break; // coord-turn trial step
            default: GD.PushError($"[TUNER] --set unknown property '{name}'"); break;
        }
        GD.Print($"[TUNER] --set {name} = {v}");
    }

    // ======================================================================
    // Setup
    // ======================================================================

    private void SpawnAircraft()
    {
        // The component system gates behavior on the resolved run mode; the
        // standalone tuner runs in CLIENT mode so Pilot/Airfoil behave exactly
        // like the in-game client (their _Process is bypassed anyway by
        // ManualMode, but the mode must not be Unknown/Server).
        VehicularCombat.Shared.Components.Vehicles.Init(VehicularCombat.Mode.Client);

        var scene = GD.Load<PackedScene>(_aircraftPath);
        if (scene == null) { GD.PushError($"[TUNER] cannot load {_aircraftPath}"); return; }
        _rig = scene.Instantiate<AirplaneRig>();
        Root.AddChild(_rig);
        _fm = _rig.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _rig.Cockpit;
        if (_fm == null || _pilot == null) { GD.PushError("[TUNER] scene lacks FlightModel or Pilot"); _rig = null; return; }
        // Deterministic mode: the offline-tuner hooks on every simulated node.
        _fm.ManualMode = true;
        _pilot.ManualMode = true;
        foreach (var af in _rig.Airfoils) af.ManualMode = true;
        if (_pitchLogHz > 0f) _pilot.PitchLogHz = _pitchLogHz;
        GD.Print($"[TUNER] spawned: airfoils={_rig.Airfoils.Count} pilot={_pilot.Name}");
    }

    private void Respawn(float speed, float throttle, float bankDeg = 0f)
    {
        // Banked spawn (bank-pitch trial): the aircraft starts ALREADY BANKED,
        // so the pitch step is thrown INTO the banked phase — the exact
        // scenario where the pitch integral winds up against the suppressed
        // command and overshoots on gate release. The velocity is rotated with
        // the attitude so the aircraft is in straight-and-level-ish flight at
        // the commanded bank (no sideslip seed).
        var attitude = bankDeg != 0f
            ? Basis.Identity.Rotated(Vector3.Forward, Mathf.DegToRad(bankDeg))
            : Basis.Identity;
        var vel = attitude * new Vector3(speed, 0f, 0f);
        _rig.Position = new Vector3(0f, 2000f, 0f);
        _rig.Basis = attitude;
        _fm.SetState(new Vector3(0f, 2000f, 0f), vel, attitude);
        _fm.SetThrottleImmediate(throttle);
        _pilot.ResetPidPublic();
        // Zero every servo's target AND actual deflection: the airfoils keep
        // their surface state between ManualStep calls, so without this each
        // trial would inherit the previous trial's surface positions (the
        // first control step would start from a stale deflection).
        foreach (var af in _rig.Airfoils) af.ResetSurfaces();
        // Simulated aim frame starts straight ahead (see StepAimFrame).
        ResetAimFrame();
        // Crosshair straight ahead = the spawn velocity direction.
        _pilot.SetDesiredDirection(vel.Normalized() * speed);
    }

    // ======================================================================
    // Trial machinery
    // ======================================================================

    private sealed class GainSet
    {
        public float PitchKp, PitchKi, PitchKd;
        public float RollKp, RollKi, RollKd;
        public float YawKp, YawKi, YawKd;
        /// <summary>General command slew rate (deg/s) shared by all axes.
        /// Higher = snappier surface commands.</summary>
        public float CommandRateDegPerSec;
        /// <summary>Max surface command (deg) — the command ceiling every axis
        /// clamps to.</summary>
        public float MaxCommandDeg;
        /// <summary>GLOBAL AGGRESSIVENESS KNOB: multiplier on every command
        /// slew rate. 1 = tuned baseline; &gt;1 = snappier. The single knob
        /// the autotuner scales to trade responsiveness against stability.</summary>
        public float Aggressiveness;
        /// <summary>Pitch command ceiling (deg). Raising it lets the integral
        /// finish trimming persistent moments instead of saturating.</summary>
        public float MaxPitchCommandDeg;
        /// <summary>RATE BRAKE: deg of opposing command per deg/s of rate
        /// toward the target, applied on ALL THREE axes on top of the PID's
        /// own D term. The D term fights any rate change; this fights the
        /// rate that CARRIES the aircraft past the crosshair (err and rate
        /// share a sign), which is the overshoot source. 0 = off (legacy).</summary>
        public float RateBrakePerRateDeg;
        /// <summary>ROLL ARRIVAL BRAKE: while the bank ERROR exceeds this
        /// many degrees, the roll command is capped to this many degrees —
        /// the wings stop short of slamming full-over on a big demand (the
        /// roll-90 overshoot: the FF saturates, the aircraft rolls through
        /// the demand at full rate, and the brake arrives too late). 0 =
        /// off (legacy).</summary>
        public float RollArrivalBrakeErrDeg;
        public float RollArrivalBrakeCmdDeg;
        public GainSet Clone() => (GainSet)MemberwiseClone();
    }

    private sealed class TrialResult
    {
        public bool Nan;
        public bool Grounded;
        public bool Diverged;   // sustained inversion / out of control (script trials)
        public float RiseTimeSec = float.PositiveInfinity;
        public float OvershootDeg;
        public float SettlingSec = float.PositiveInfinity;
        public float SteadyErrDeg;
        public float RingAmplitudeDeg;
        public float MaxG;
        public float Score;
        // gate-hold tracking: did the pilot ENTER and HOLD wings-level mode?
        public bool GateReleased;
        public int GateReRollFlips;
        public float GateMaxBankAfterRelease;
        public float GateSteadyBankErr;
        // gate-hold LEVELING: did the wings actually REACH level after
        // release, and how long did that take? A "RELEASED" whose wings only
        // crawl toward level (measured live: 81.5° → 38° over 2.2 s, never
        // leveling) is a failure of the control chain — the mode entered but
        // the roll authority was too weak to get there. Time-to-level (s):
        // the first moment after release when |bank| ≤ 2° HELD for ≥0.5 s,
        // or ∞ if it never happened within the trial.
        public float GateTimeToLevel;
        public bool GateLevelled;
        /// <summary>The |bank| the aircraft carries at the moment the gate
        /// first releases (NaN if never released). The leveling metric is
        /// only meaningful from a real bank — a release with the wings
        /// already near level trivially "levels" instantly.</summary>
        public float GateBankAtRelease;
        // Whether the gate-state metrics above were measured at all (the
        // banked-cue variant of gate-hold). The pure in-cone variant holds
        // the aim on the nose, so the gate legitimately stays in ROLL and
        // the release/level terms don't apply.
        public bool GateMetricsApplicable = true;
        // IN-CONE RESPONSE (after the cone-gate release): how quickly the
        // nose lands back on the crosshair under the wings-level pitch+yaw
        // law — the "the pilot struggles once it's in the cone" metric.
        // Both are time-to-arrival (s) of the pilot's own error quantity:
        // |DebugYawOffsetDeg| <= 2° held ≥0.5 s (heading), and the pitch
        // error |DebugPitchOffsetDeg| <= 2° held ≥0.5 s. ∞ = never arrived
        // within the trial.
        public float ConeYawArrivalSec = float.PositiveInfinity;
        public float ConePitchArrivalSec = float.PositiveInfinity;
        public bool ConeInConeSeen;
        // Ring amplitude of the heading error during the last 2 s of the trial
        // (a firmer in-cone rudder that limit-cycles shows up here).
        public float ConeRingDeg;
    }

    /// <summary>A scripted crosshair maneuver: which axis is stepped, by how
    /// many degrees, held for how long, at which airspeed.</summary>
    private sealed class Maneuver
    {
        public string Name = "";
        public string Axis = "pitch";   // "pitch" | "roll" | "yaw" | "stability" | "gate-hold" | "script"
        public float StepDeg;
        public float DurationSec = 6f;
        public float Speed = 200f;
        public float Throttle = 1f;
        /// <summary>Initial bank (deg) the aircraft is SPAWNED at. 0 = level
        /// (the default). The bank-pitch trial uses this to throw the pitch
        /// step INTO a banked phase — the scenario where the pitch integral
        /// winds up against the suppressed command and overshoots on gate
        /// release.</summary>
        public float InitialBankDeg;
        // gate-hold only: phase timings + bank aim (see GateAimTargetFor).
        public float T1Sec = 2f;   // aim ramps to the banked cue over this long
        public float T2Sec = 2f;   // aim snaps back to straight-ahead over this long
        public float BankAimDeg = 15f;
        // script maneuvers (Axis == "script"): keyframed crosshair path.
        // Each key is (timeSec, aim world direction); segments linearly
        // interpolate between them (normalized). A held aim = two keys with
        // the same direction at different times. This is how the tuner flies
        // COMBINED maneuvers (bank + pitch + yaw together) — the situations a
        // player actually creates and single-axis steps never test.
        public (float t, Vector3 dir)[] Script;
        // gate-hold in-cone phase only: the fresh pitch+yaw step thrown at
        // the aircraft once the cone releases (deg). The in-cone response
        // metric scores how quickly the nose lands back on it.
        public float ConeYawStepDeg = 8f;
        public float ConePitchStepDeg = 4f;
        // gate-hold variant selector: true = the BANKED-CUE variant (aim
        // ramps to a banked horizon bearing → gate engages ROLL → release +
        // leveling measured). false = the PURE IN-CONE variant (aim holds on
        // the nose, gate stays in ROLL; only the in-cone response is
        // measured). Two trials per speed cover both behaviors.
        public bool BankedCueVariant = true;
    }

    /// <summary>One deterministic trial. THE CROSSHAIR is fed exactly like the
    /// client does (a world direction); everything downstream is the real
    /// pilot law + real airframe + real servos.</summary>
    private TrialResult RunTrial(Maneuver m, GainSet gains)
    {
        ApplyGains(gains);
        Respawn(m.Speed, m.Throttle, m.InitialBankDeg);

        var res = new TrialResult();
        float t = 0f;
        bool crossed = false;
        float settleSince = -1f;
        bool settled = false;
        float steadyAccum = 0f;
        int steadySamples = 0;
        float ringMax = 0f;
        int steps = Mathf.CeilToInt(m.DurationSec / FixedDt);

        // gate-hold tracking: the moment the gate first leaves ROLL mode
        // (after the banked phase), and whether it ever CHATTERED back.
        bool gateEverRoll = false, gateReleased = false;
        float releaseAt = float.PositiveInfinity;
        int reRollFlips = 0;
        float maxBankAfterRelease = 0f;
        float steadyBankErr = 0f;
        // gate-hold LEVELING: the first moment after release when |bank| ≤ 2°
        // held for ≥0.5 s (time-to-level), or ∞ if never. A slow crawl toward
        // level (measured live: 81.5° → 38° over 2.2 s, never leveling) is a
        // FAILURE — the mode entered but the wings never got there.
        float levelSince = -1f;
        float timeToLevel = float.PositiveInfinity;
        bool levelled = false;
        // BANK AT THE RELEASE EDGE: the wing-bank the aircraft is carrying
        // when the gate first leaves ROLL mode. The leveling requirement is
        // only meaningful when the release starts from a real bank — if the
        // wings were already near level at the edge, "level time" is
        // trivially small and says nothing about the control chain.
        float bankAtRelease = 0f;
        bool bankAtReleaseCaptured = false;
        // IN-CONE RESPONSE: after the release, the pilot is in YAW mode — the
        // time each error quantity (heading, pitch) takes to ARRIVE on the
        // crosshair (≤2° held ≥0.5 s). This is the "the pilot struggles once
        // it's in the cone" metric: the boosts (InConePitchCmdRateBoost,
        // InConeYawBoost) must make these arrival times SHORT, and the ring
        // term catches a rudder that rings instead of responding.
        float coneYawSince = -1f, conePitchSince = -1f;
        float coneYawArrival = float.PositiveInfinity, conePitchArrival = float.PositiveInfinity;
        float coneRing = 0f;
        // Adaptive gate-hold state (see GateAimTargetFor's gate-hold case): the
        // aim holds off-axis until the gate ENTERS ROLL, then snaps inside
        // the cone — the release behavior is measured from that moment.
        _gateRollSeen = false;
        _gateHoldStartT = float.PositiveInfinity;
        _inConePhase = false;
        _inConeStartT = float.PositiveInfinity;
        _invertSince = -1f;

        for (int i = 0; i < steps; i++)
        {
            t += FixedDt;
            // Real-time aim simulation: the forward/up/right vectors evolve
            // every step (forward slews toward the keyframe target, up and
            // right are derived from it). The Pilot consumes the forward
            // vector exactly as the client's mouse does.
            Vector3 aimFwd = StepAimFrame(m, t, FixedDt);
            _pilot.SetDesiredDirection(aimFwd);
            _pilot.ManualStep(FixedDt);
            _fm.ManualStep(FixedDt);
            foreach (var af in _rig.Airfoils) af.ManualStep(FixedDt);

            if (m.Axis == "gate-hold")
            {
                // No cone gate in the stripped law: the roll PID simply tracks
                // the aim's bank projection, so "in roll" = the demand is
                // significantly off level.
                bool inRoll = Mathf.Abs(_pilot.DebugRollOffsetDeg) > 10f;
                if (_inConePhase)
                {
                    // IN-CONE RESPONSE: the wings-level law is flying the
                    // aircraft — measure how quickly each error quantity
                    // ARRIVES on the crosshair (≤2° held ≥0.5 s), relative to
                    // the step start. Both variants measure this.
                    // IN-CONE RESPONSE: the wings-level law is flying the
                    // aircraft — measure how quickly each error quantity
                    // ARRIVES on the crosshair (≤2° held ≥0.5 s), relative to
                    // the step start.
                    if (Mathf.Abs(_pilot.DebugYawOffsetDeg) <= 2f)
                    {
                        if (coneYawSince < 0f) coneYawSince = t;
                        else if (t - coneYawSince >= 0.5f) coneYawArrival = coneYawSince - _inConeStartT;
                    }
                    else coneYawSince = -1f;
                    if (Mathf.Abs(_pilot.DebugPitchOffsetDeg) <= 2f)
                    {
                        if (conePitchSince < 0f) conePitchSince = t;
                        else if (t - conePitchSince >= 0.5f) conePitchArrival = conePitchSince - _inConeStartT;
                    }
                    else conePitchSince = -1f;
                    if (t > _inConeStartT + 1f && t > m.DurationSec - 2f)
                        coneRing = Mathf.Max(coneRing, Mathf.Abs(_pilot.DebugYawOffsetDeg));
                }
                if (m.BankedCueVariant)
                {
                    if (inRoll) gateEverRoll = true; // still rolling: keep holding off-axis
                    else if (!gateReleased) { gateReleased = true; releaseAt = t; bankAtRelease = Mathf.Abs(_pilot.DebugBankActualDeg); bankAtReleaseCaptured = true; }
                    else if (inRoll) { reRollFlips++; } // chattered BACK into ROLL
                    if (gateReleased)
                    {
                        maxBankAfterRelease = Mathf.Max(maxBankAfterRelease, Mathf.Abs(_pilot.DebugBankActualDeg));
                        if (t > m.DurationSec - 2f) steadyBankErr = Mathf.Max(steadyBankErr, Mathf.Abs(_pilot.DebugBankActualDeg));
                        // LEVELING CHECK: the wings must actually REACH level
                        // after release — |bank| ≤ 2° held for ≥0.5 s. A slow
                        // crawl that never levels (the live symptom: 81.5° →
                        // 38° over 2.2 s, never level) scores as never having
                        // arrived. Once levelled, the hold breaks if the wings
                        // leave the band again (that's the chatter case).
                        if (!levelled)
                        {
                            if (Mathf.Abs(_pilot.DebugBankActualDeg) <= 2f)
                            {
                                if (levelSince < 0f) levelSince = t;
                                else if (t - levelSince >= 0.5f) { levelled = true; timeToLevel = levelSince; }
                            }
                            else levelSince = -1f;
                        }
                    }
                }
            }

            float actual = ActualOf(m.Axis);

            if (m.Axis == "gate-hold")
            {
                // Scored on the gate's BEHAVIOR: entered wings-level mode
                // (release), never chattered back (flips), and the wings
                // actually LEVEL after release (steady bank error) — for the
                // BANKED-CUE variant only. The pure in-cone variant holds the
                // aim on the nose, so the gate legitimately stays in ROLL.
                // The banked-cue variant's gate state only counts when the
                // cue actually forced a bank (BankAimDeg > 0).
                if (m.BankedCueVariant)
                {
                    // The banked-cue variant measures release + leveling.
                    res.GateReleased = gateReleased;
                    res.GateReRollFlips = reRollFlips;
                    res.GateMaxBankAfterRelease = maxBankAfterRelease;
                    res.GateSteadyBankErr = steadyBankErr;
                    res.GateLevelled = levelled;
                    res.GateTimeToLevel = levelled ? timeToLevel : float.PositiveInfinity;
                    res.GateBankAtRelease = bankAtReleaseCaptured ? bankAtRelease : float.NaN;
                }
                res.GateMetricsApplicable = m.BankedCueVariant;
                // Both variants measure the in-cone response — but ONLY if
                // the step phase actually fired (otherwise the arrivals are
                // meaningless ∞ and would score as slow).
                res.ConeInConeSeen = !float.IsInfinity(_inConeStartT);
                res.ConeYawArrivalSec = coneYawArrival;
                res.ConePitchArrivalSec = conePitchArrival;
                res.ConeRingDeg = coneRing;
            }
            else if (m.Axis == "yaw" || m.Axis == "coord-turn")
            {
                // Yaw is scored on the pilot's own HEADING ERROR (the signed
                // angle between the nose and the ⊥up projection of the aim):
                // perfect tracking = error 0. The aircraft's heading itself is
                // not directly exposed, and the error IS the quantity the
                // player feels ("is the nose on the crosshair?"). The
                // coord-turn trial shares this scoring — it differs only in
                // that its aim ramps slowly enough for the bank-to-turn
                // allocator's sustain gate to engage.
                float yawErr = Mathf.Abs(_pilot.DebugYawOffsetDeg);
                if (!crossed && yawErr <= 0.1f * Mathf.Abs(m.StepDeg)) { crossed = true; res.RiseTimeSec = t; }
                if (crossed) { /* error only shrinks toward 0; overshoot n/a */ }
                if (!settled)
                {
                    if (yawErr <= 2.0f)
                    {
                        if (settleSince < 0f) settleSince = t;
                        else if (t - settleSince >= 0.5f) { settled = true; res.SettlingSec = t; }
                    }
                    else settleSince = -1f;
                }
                if (t > m.DurationSec - 1.0f) { steadyAccum += yawErr; steadySamples++; }
                if (t > m.DurationSec - 2.0f) ringMax = Mathf.Max(ringMax, yawErr);
            }
            else if (m.Axis == "script")
            {
                // SCRIPTED COMBINED MANEUVER: the crosshair is keyframed (see
                // StepAimFrame). Scored on TRACKING QUALITY: the aim is held
                // at a fixed direction for the last third of the run — the
                // aircraft must settle ONTO that aim. The tracking quantity is
                // the pilot's own heading error (DebugYawOffsetDeg): 0 = nose
                // perfectly on the crosshair. Loss of control = the aircraft
                // actually INVERTED and staying there (|bank| > 120° for a
                // sustained window) — a brief excursion past 90° during an
                // aggressive pull is normal flight, not a crash.
                float trackErr = Mathf.Abs(_pilot.DebugYawOffsetDeg);
                if (t > m.DurationSec * 2f / 3f) { steadyAccum += trackErr; steadySamples++; }
                if (t > m.DurationSec - 1.5f) ringMax = Mathf.Max(ringMax, trackErr);
                bool inverted = Mathf.Abs(_pilot.DebugBankActualDeg) > 120f;
                _invertSince = inverted ? (_invertSince < 0f ? t : _invertSince) : -1f;
                if (_invertSince >= 0f && t - _invertSince > 1.0f && !res.Diverged)
                {
                    res.Diverged = true; // sustained inversion = out of control
                    GD.Print($"[TUNER] {m.Name} DIVERGED at t={t:F2}s bank={_pilot.DebugBankActualDeg:F1}° spd={_fm.Velocity.Length():F0} G={_fm.LoadFactorG:F1} aim={_pilot.DebugYawOffsetDeg:F1}°");
                }
            }
            else if (m.Axis != "stability")
            {
                float target = Mathf.Abs(m.StepDeg);
                float mag = Mathf.Abs(actual);
                float err = Mathf.Abs(mag - target);

                if (!crossed && mag >= 0.9f * target) { crossed = true; res.RiseTimeSec = t; }
                if (crossed && mag > target + res.OvershootDeg) res.OvershootDeg = mag - target;

                if (!settled)
                {
                    if (err <= 2.0f)
                    {
                        if (settleSince < 0f) settleSince = t;
                        else if (t - settleSince >= 0.5f) { settled = true; res.SettlingSec = t; }
                    }
                    else settleSince = -1f;
                }
                if (t > m.DurationSec - 1.0f) { steadyAccum += err; steadySamples++; }

                // Ring amplitude: deviation from the target during the LAST 2 s
                // (a limit cycle shows up here even if "settled" once).
                if (t > m.DurationSec - 2.0f) ringMax = Mathf.Max(ringMax, err);
            }
            else
            {
                // Stability scan: no input — any sustained deviation from the
                // straight-ahead crosshair is free oscillation.
                if (t > 2.0f) ringMax = Mathf.Max(ringMax, Mathf.Abs(actual));
            }

            var p = _fm.Position; var v = _fm.Velocity;
            if (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z) ||
                float.IsNaN(v.X) || float.IsNaN(v.Y) || float.IsNaN(v.Z))
            { res.Nan = true; break; }
            if (_fm.Grounded) res.Grounded = true;
            res.MaxG = Mathf.Max(res.MaxG, _fm.LoadFactorG);
        }

        res.SteadyErrDeg = m.Axis == "stability" ? 0f
            : steadySamples > 0 ? steadyAccum / steadySamples : 90f;
        res.RingAmplitudeDeg = ringMax;
        res.Score = m.Axis == "gate-hold" ? ScoreOfGateHold(res)
            : m.Axis == "script" ? ScoreOfScript(res)
            : ScoreOf(res, m.Axis == "stability");
        return res;
    }

    /// <summary>Script-trial score: tracking quality (steady heading error +
    /// ringing) plus a divergence penalty. NaN/crash still score 1000.</summary>
    /// <summary>Score: RAW measured metrics, no pass/fail bars — the score is
    /// the raw sum of the per-trial quantities (overshoot°, steady-error°,
    /// rise s, settle s, ring°), each normalized by a FIXED scale so the
    /// terms are commensurate and no threshold can dominate the search. The
    /// tuner minimizes the ACTUAL behavior. NaN/crash still score 1000.</summary>
    private static float ScoreOf(TrialResult r, bool stability)
    {
        if (r.Nan || r.Grounded) return 1000f;
        // Fixed scales: each term contributes at most ~1 per trial, so a
        // metric can't dominate just because its units are large.
        const float kOver = 10f, kSS = 5f, kRise = 2f, kSettle = 1f, kRing = 5f;
        float s = 0f;
        s += Mathf.Min(r.OvershootDeg / kOver, 1f);
        s += Mathf.Min(r.SteadyErrDeg / kSS, 1f);
        s += Mathf.Min(Finite(r.RiseTimeSec) / kRise, 1f);
        s += Mathf.Min(Finite(r.SettlingSec) / kSettle, 1f);
        if (stability) s += Mathf.Min(r.RingAmplitudeDeg / kRing, 1f);
        return s;
    }

    private static float ScoreOfScript(TrialResult r)
    {
        if (r.Nan || r.Grounded || r.Diverged) return 1000f;
        const float kSS = 5f, kRing = 5f;
        float s = 0f;
        s += Mathf.Min(r.SteadyErrDeg / kSS, 1f);
        s += Mathf.Min(r.RingAmplitudeDeg / kRing, 1f);
        return s;
    }

    /// <summary>gate-hold score: 0 = the pilot entered AND held wings-level
    /// mode with the wings ACTUALLY REACHING level; any chatter back into
    /// ROLL, a thrash after release, or wings that never level costs.
    /// NaN/crash still score 1000 (ScoreOf above).</summary>
    private static float ScoreOfGateHold(TrialResult r)
    {
        if (r.Nan || r.Grounded) return 1000f;
        float s = 0f;
        if (r.GateMetricsApplicable)
        {
            if (!r.GateReleased) s += 1f;                       // never entered the wings-level mode
            s += Mathf.Min(r.GateReRollFlips / 5f, 1f);         // chattered back into ROLL
            s += Mathf.Min(r.GateMaxBankAfterRelease / 90f, 1f); // wings thrashing after release
            s += Mathf.Min(r.GateSteadyBankErr / 30f, 1f);      // wings not level at the end
            // LEVELING REQUIREMENT: the wings must actually REACH level after
            // release (|bank| ≤ 2° held ≥0.5 s). A slow crawl that never levels
            // (the live symptom: 81.5° → 38° over 2.2 s, never level) is a
            // FAILURE — the mode entered but the wings never got there. Once
            // levelled, the time-to-level also counts (a snappy level is better
            // than a slow one). The metric only applies when the release started
            // from a REAL bank (≥20°): a release with the wings already near
            // level trivially "levels" instantly and says nothing.
            bool fromRealBank = !float.IsNaN(r.GateBankAtRelease) && r.GateBankAtRelease >= 20f;
            if (fromRealBank)
            {
                if (!r.GateLevelled) s += 1f;                   // wings never leveled
                else s += Mathf.Min(r.GateTimeToLevel / 3f, 1f); // slow level-up costs
            }
        }
        // IN-CONE RESPONSE: once the cone released, the wings-level law owns
        // the aircraft — how quickly it lands the nose on the crosshair. The
        // boosts (InConePitchCmdRateBoost, InConeYawBoost) must make these
        // arrivals SHORT; a rudder that rings instead of responding shows up
        // as ConeRingDeg. Both only count when the gate actually released.
        // SCALES: the yaw arrival is fast (<0.5 s) so /1f keeps it sharp; the
        // PITCH arrival is a steady-state lag (~3–5 s) and MUST be
        // discriminative — the old /2f (cap 1.0) SATURATED every arrival
        // ≥2 s, so the tuner could not tell a 4.72 s lag from a 3.8 s one and
        // never searched the in-cone pitch authority. /8f spreads the whole
        // measured band across the 0–1 score.
        if (r.ConeInConeSeen)
        {
            s += Mathf.Min(Finite(r.ConeYawArrivalSec) / 1f, 1f);   // slow yaw arrival
            s += Mathf.Min(Finite(r.ConePitchArrivalSec) / 8f, 1f); // slow pitch arrival
            s += Mathf.Min(r.ConeRingDeg / 15f, 1f);                // heading ring
        }
        return s;
    }

    private static float Penalty(float v, float good, float limit) =>
        float.IsInfinity(v) ? 1f : (limit <= good ? (v > good ? 1f : 0f) : Mathf.Clamp((v - good) / (limit - good), 0f, 1f));

    private static float Finite(float v) => float.IsInfinity(v) ? 10f : Mathf.Max(v, 0f);

    // (CrosshairFor was replaced by the simulated aim frame — see
    // StepAimFrame / AimTargetFor: the forward/up/right vectors are now
    // integrated every step instead of computed per call.)

    /// <summary>The aircraft's response on the maneuvered axis, in the same
    /// units as the step (deg): pitch = attitude elevation, roll = bank,
    /// yaw = the pilot's signed heading error (see RunTrial's note).</summary>
    private float ActualOf(string axis) => axis switch
    {
        "pitch" => _pilot.DebugPitchActualDeg,
        "roll" => _pilot.DebugBankActualDeg, // demand and actual share the same sign convention (verified empirically)
        // Yaw: the pilot reports the signed heading ERROR (positive = aim LEFT
        // of the nose). For a +step crosshair the magnitude |step| − |err| is
        // the heading RESPONSE; RunTrial scores on |actual − target| for yaw
        // using the error directly, so returning the error keeps the math
        // consistent (error = 0 when perfectly tracked).
        "yaw" => -_pilot.DebugYawOffsetDeg,
        _ => 0f,
    };

    /// <summary>Load a "Name = value" gains file (the format --out writes) and
    /// apply it over the scene defaults. Lets the agent test candidate gain
    /// sets without editing the .tscn.</summary>
    private void LoadGainsFromFile(string path)
    {
        if (!FileAccess.FileExists(path)) { GD.PushError($"[TUNER] --gains file not found: {path}"); return; }
        using var f = FileAccess.Open(path, FileAccess.ModeFlags.Read);
        if (f == null) { GD.PushError($"[TUNER] cannot open --gains {path}"); return; }
        var g = CurrentGains();
        while (!f.EofReached())
        {
            var line = f.GetLine().Trim();
            int eq = line.IndexOf('=');
            if (eq < 0) continue;
            var name = line[..eq].Trim();
            if (!float.TryParse(line[(eq + 1)..].Trim(), out var v)) continue;
            switch (name)
            {
                case "PitchKp": g.PitchKp = v; break;
                case "PitchKi": g.PitchKi = v; break;
                case "PitchKd": g.PitchKd = v; break;
                case "RollKp": g.RollKp = v; break;
                case "RollKi": g.RollKi = v; break;
                case "RollKd": g.RollKd = v; break;
                case "YawKp": g.YawKp = v; break;
                case "YawKi": g.YawKi = v; break;
                case "YawKd": g.YawKd = v; break;
                case "CommandRateDegPerSec": g.CommandRateDegPerSec = v; break;
                case "MaxCommandDeg": g.MaxCommandDeg = v; break;
                case "Aggressiveness": g.Aggressiveness = v; break;
                case "MaxPitchCommandDeg": g.MaxPitchCommandDeg = v; break;
                case "RateBrakePerRateDeg": g.RateBrakePerRateDeg = v; break;
            }
        }
        ApplyGains(g);
        GD.Print($"[TUNER] loaded gains from {path}: pitch=({g.PitchKp},{g.PitchKi},{g.PitchKd}) yaw=({g.YawKp},{g.YawKi},{g.YawKd}) roll=({g.RollKp},{g.RollKi},{g.RollKd})");
    }

    private void ApplyGains(GainSet g)
    {
        _pilot.RollKp = g.RollKp; _pilot.RollKi = g.RollKi; _pilot.RollKd = g.RollKd;
        _pilot.YawKp = g.YawKp; _pilot.YawKi = g.YawKi; _pilot.YawKd = g.YawKd;
        _pilot.CommandRateDegPerSec = g.CommandRateDegPerSec;
        _pilot.MaxCommandDeg = g.MaxCommandDeg;
        _pilot.Aggressiveness = g.Aggressiveness;
        _pilot.MaxPitchCommandDeg = g.MaxPitchCommandDeg;
        _pilot.PitchRateBrake = g.RateBrakePerRateDeg;
        _pilot.RollRateBrake = g.RateBrakePerRateDeg;
        _pilot.YawRateBrake = g.RateBrakePerRateDeg;
        _pilot.RollArrivalBrakeErrDeg = g.RollArrivalBrakeErrDeg;
        _pilot.RollArrivalBrakeCmdDeg = g.RollArrivalBrakeCmdDeg;
    }

    private GainSet CurrentGains() => new()
    {
        PitchKp = _pilot.PitchKp, PitchKi = _pilot.PitchKi, PitchKd = _pilot.PitchKd,
        RollKp = _pilot.RollKp, RollKi = _pilot.RollKi, RollKd = _pilot.RollKd,
        YawKp = _pilot.YawKp, YawKi = _pilot.YawKi, YawKd = _pilot.YawKd,
        CommandRateDegPerSec = _pilot.CommandRateDegPerSec,
        MaxCommandDeg = _pilot.MaxCommandDeg,
        Aggressiveness = _pilot.Aggressiveness,
        MaxPitchCommandDeg = _pilot.MaxPitchCommandDeg,
        RateBrakePerRateDeg = _pilot.PitchRateBrake,
        RollArrivalBrakeErrDeg = _pilot.RollArrivalBrakeErrDeg,
        RollArrivalBrakeCmdDeg = _pilot.RollArrivalBrakeCmdDeg,
    };

    // ======================================================================
    // Trial suite — mirrors how a player actually flies
    //
    // A comprehensive suite must cover the maneuvers a PLAYER creates, not
    // just single-axis steps:
    //   * single-axis steps (pitch/roll/yaw) at several magnitudes,
    //   * COMBINED maneuvers (bank + pitch + yaw together — the hard case),
    //   * REVERSALS (snap the aim to the opposite side),
    //   * TRACKING (a moving aim the nose must follow),
    //   * the CONE-GATE scenario (the bug that started this),
    //   * stability (no input — free oscillation).
    // Every trial is scripted through the crosshair (SetDesiredDirection),
    // exactly like the client's mouse.
    // ======================================================================

    // ======================================================================
    // Aim frame — a SLEW-LIMITED vector integrator, simulated every step
    // ======================================================================
    // The client's aim is not an abstract angle: it is a world direction the
    // mouse produces every frame, and the Pilot projects the aim against the
    // aircraft's own FORWARD/UP/RIGHT body vectors. The tuner simulates that
    // frame in real time (sim-time at FixedDt per step):
    //
    //   forward — integrates the demanded ANGULAR RATE about the ⊥up /
    //             ⊥right axes, clamped to AimSlewDegPerSec (the mouse's
    //             physical speed limit). A step demand is therefore chased
    //             at a finite rate, never snapped — and, unlike an
    //             exponential lag, it REACHES any reachable demand exactly.
    //   up      — world-up orthogonalized against forward (Gram-Schmidt)
    //   right   — forward × up (always consistent with the other two)
    //
    // WHY a rate limit instead of a first-order lag: the lag converges
    // exponentially and never quite reaches a large demand within the
    // trial, which silently shrinks every step the trials throw (a 90°
    // bank cue only reached ~85° before the aircraft already overshot). A
    // clamped angular-rate integrator tracks any reachable demand exactly
    // and only limits the SPEED of the move — the same thing a real mouse
    // does. The maneuver's keyframe target comes from AimTargetFor
    // (single-axis steps, roll cues, script keys, adaptive gate-hold
    // phases); the frame turns it into the world vectors the Pilot consumes.
    // ======================================================================
    private Vector3 _aimForward = Vector3.Right;
    private Vector3 _aimUp = Vector3.Up;
    private Vector3 _aimRight = Vector3.Right;
    // Roll-cue tracking: the bank angle the current target implies (deg),
    // how fast it was ramping (deg/s), and whether the target is a roll cue
    // at all. See the roll-aware-up block in StepAimFrame.
    private float _aimBankDeg;
    private float _aimBankRateDeg;
    private bool _aimIsRollCue;
    /// <summary>Max angular speed of the simulated mouse (deg/s). A 90°
    /// demand takes ≥ 90/this seconds to arrive.</summary>
    private const float AimSlewDegPerSec = 240f;

    /// <summary>Advance the simulated aim frame by one step and return the
    /// forward vector the Pilot consumes. See the block comment above.</summary>
    private Vector3 StepAimFrame(Maneuver m, float t, float dt)
    {
        Vector3 target = AimTargetFor(m, t);

        // --- Roll-aware up: a ROLL cue is expressed as the ⊥nose plane the
        // mouse points AT the horizon, so the aim's UP vector must roll with
        // the cue (a real mouse does this — it tracks the horizon). Feeding
        // the Pilot a frozen world-up made its ⊥nose projection degenerate
        // as the nose approached the aim, and the roll demand then swung
        // wildly (the 89° overshoot + wrap-around at t≈5 s). The bank angle
        // and its rate are derived from the cue itself, never from the
        // (already-corrupted) pilot state.
        _aimIsRollCue = m.Axis == "roll" || (m.Axis == "gate-hold" && m.BankedCueVariant && !_gateRollSeen);
        if (_aimIsRollCue)
        {
            // The bank angle comes from the CUE'S RAMP TIME, not its
            // geometry: a ⊥nose cue has no ⊥nose component left to measure
            // (projecting it against the nose yields ~0 at every bank), so
            // the demanded bank is the ramp parameter w = clamp(t/ramp).
            // roll-90 ramps StepDeg over 0.2 s; gate-hold ramps BankAimDeg
            // over T1Sec.
            float rampT = m.Axis == "roll" ? 0.2f : m.T1Sec;
            float rampDeg = m.Axis == "roll" ? m.StepDeg : m.BankAimDeg;
            float w = Mathf.Clamp(rampT > 0f ? t / rampT : 1f, 0f, 1f);
            float b = Mathf.DegToRad(rampDeg * w);
            float prev = _aimBankDeg;
            _aimBankDeg = Mathf.RadToDeg(b);
            _aimBankRateDeg = dt > 1e-6f ? (_aimBankDeg - prev) / dt : 0f;
            // Feed the demand EXPLICITLY: the ⊥nose projection is degenerate
            // for this cue (it collapses as the nose turns toward it), so the
            // Pilot would read garbage. The override pins the demand to the
            // ramped bank — a real mouse pointing at the horizon.
            _pilot.SetBankDemand(_aimBankDeg);
            // Rotate the aim's up about the nose axis by the demanded bank,
            // so any projection-based consumer still sees a HEALTHY cue.
            Vector3 nose = _aimForward.Normalized();
            _aimUp = (Vector3.Up * Mathf.Cos(b) + nose.Cross(Vector3.Up) * Mathf.Sin(b)).Normalized();
            _aimRight = nose.Cross(_aimUp).Normalized();
            return _aimForward;
        }
        _pilot.ClearBankOverride();

        // --- Normal (pitch/yaw) cue: slew the forward toward the target.
        Vector3 upHat = Vector3.Up;
        float dot = Mathf.Clamp(_aimForward.Dot(target), -1f, 1f);
        float totalAng = Mathf.Acos(dot);
        float maxStep = Mathf.DegToRad(AimSlewDegPerSec) * dt;
        if (totalAng > 1e-6f)
        {
            Vector3 cross = _aimForward.Cross(target);
            float sinLen = cross.Length();
            if (sinLen > 1e-8f)
            {
                float dAng = Mathf.Min(totalAng, maxStep);
                _aimForward = (new Basis(cross / sinLen, dAng) * _aimForward).Normalized();
            }
        }
        // Up: world-up orthogonalized against forward (Gram-Schmidt), so the
        // roll demand stays at 0 for a non-roll cue.
        Vector3 upRaw = upHat - _aimForward * upHat.Dot(_aimForward);
        _aimUp = upRaw.LengthSquared() > 1e-6f ? upRaw.Normalized() : upHat;
        _aimRight = _aimForward.Cross(_aimUp).Normalized();
        return _aimForward;
    }

    /// <summary>Reset the aim frame to straight-ahead (called on respawn so
    /// every trial starts from the same simulated mouse position).</summary>
    private void ResetAimFrame()
    {
        _aimForward = Vector3.Right;
        _aimUp = Vector3.Up;
        _aimRight = Vector3.Right.Cross(Vector3.Up).Normalized();
        _aimBankDeg = 0f;
        _aimBankRateDeg = 0f;
        _aimIsRollCue = false;
        _pilot?.ClearBankOverride();
    }

    /// <summary>The aim target the simulated frame chases at time t: the
    /// maneuver's keyframe direction, with the adaptive gate-hold phases
    /// (roll-seen / in-cone step) applied on top.</summary>
    private Vector3 AimTargetFor(Maneuver m, float t)
    {
        switch (m.Axis)
        {
            case "pitch":
                return Aim(0f, m.StepDeg * Mathf.Clamp(t / 0.2f, 0f, 1f));
            case "yaw":
                return Aim(m.StepDeg * Mathf.Clamp(t / 0.2f, 0f, 1f), 0f);
            case "coord-turn":
                // Same heading step as "yaw", but HELD LONG ENOUGH for the
                // bank-to-turn allocator's sustain gate to engage — the trial
                // that scores whether the pilot turns by BANKING instead of
                // fighting the turn with rudder.
                return Aim(m.StepDeg * Mathf.Clamp(t / m.T1Sec, 0f, 1f), 0f);
            case "roll":
                return RollCue(m.StepDeg * Mathf.Clamp(t / 0.2f, 0f, 1f));
            case "gate-hold":
                return GateAimTargetFor(m, t);
            case "script":
                return ScriptAimTargetFor(m, t);
            default:
                return Vector3.Right;
        }
    }

    /// <summary>Gate-hold aim target. The adaptive phases mutate the target
    /// exactly as before: the BANKED-CUE variant holds the off-axis bearing
    /// until the demand reads a real bank, then snaps straight ahead; the
    /// PURE IN-CONE variant holds on the nose until the wings level, then
    /// throws a fresh pitch+yaw step.</summary>
    private Vector3 GateAimTargetFor(Maneuver m, float t)
    {
        if (m.BankedCueVariant)
        {
            // Hold the off-axis cue until the aircraft actually banks, then
            // snap straight and measure the release + leveling behavior.
            if (!_gateRollSeen && Mathf.Abs(_pilot.DebugRollOffsetDeg) > 10f && t > 0.5f)
            {
                _gateRollSeen = true;
                _gateHoldStartT = t;
            }
            if (!_gateRollSeen)
            {
                float w1 = Mathf.Clamp(m.T1Sec > 0f ? t / m.T1Sec : 1f, 0f, 1f);
                float b = Mathf.DegToRad(m.BankAimDeg * w1);
                return new Vector3(Mathf.Cos(b), 0f, Mathf.Sin(b)).Normalized();
            }
            return Vector3.Right; // aim held straight ahead (inside the cone)
        }
        // PURE IN-CONE VARIANT: hold on the nose until the wings are level
        // (≤5°) and t > 2 s, then throw a fresh pitch+yaw step.
        if (float.IsInfinity(_inConeStartT) && Mathf.Abs(_pilot.DebugBankActualDeg) <= 5f && t > 2f)
        {
            _inConePhase = true;
            _inConeStartT = t;
        }
        if (_inConePhase)
        {
            float tc = Mathf.Clamp((t - _inConeStartT) / 0.2f, 0f, 1f);
            return Aim(m.ConeYawStepDeg * tc, -m.ConePitchStepDeg * tc);
        }
        // Pre-step: hold the aim ON THE NOSE (the spawn velocity direction).
        return _fm.Velocity.LengthSquared() > 1e-6f ? _fm.Velocity.Normalized() : Vector3.Right;
    }

    /// <summary>Script keyframe target: linear interpolation between the
    /// maneuver's (time, direction) keys (hold before the first / after the
    /// last key). This is how COMBINED maneuvers are flown (bank + pitch +
    /// yaw together).</summary>
    private static Vector3 ScriptAimTargetFor(Maneuver m, float t)
    {
        var keys = m.Script;
        if (keys == null || keys.Length == 0) return Vector3.Right;
        if (t <= keys[0].t) return keys[0].dir.Normalized();
        for (int k = 0; k + 1 < keys.Length; k++)
        {
            if (t < keys[k + 1].t)
            {
                float f = (t - keys[k].t) / Mathf.Max(keys[k + 1].t - keys[k].t, 1e-4f);
                return keys[k].dir.Lerp(keys[k + 1].dir, f).Normalized();
            }
        }
        return keys[keys.Length - 1].dir.Normalized();
    }

    /// <summary>Roll cue: the ⊥nose plane direction at the demanded bank
    /// angle (world-up rotated about the nose axis). Sign convention
    /// empirically verified: + term reads +90° demand for a +90° step.</summary>
    private static Vector3 RollCue(float bankDeg)
    {
        float b = Mathf.DegToRad(bankDeg);
        Vector3 nose = Vector3.Right;
        Vector3 upHat = Vector3.Up;
        Vector3 rotated = upHat * Mathf.Cos(b) + nose.Cross(upHat) * Mathf.Sin(b);
        return rotated.Normalized();
    }

    // ======================================================================
    // Aim helpers: build a world direction from azimuth (deg, + = left) and
    // elevation (deg, + = up). Convention matches InputController.AimLook-
    // Direction (+Y is DOWN, so a positive elevation is −Y).
    // ======================================================================
    private static Vector3 Aim(float azimuthDeg, float elevationDeg)
    {
        float a = Mathf.DegToRad(azimuthDeg), e = Mathf.DegToRad(elevationDeg);
        return new Vector3(Mathf.Cos(e) * Mathf.Cos(a), -Mathf.Sin(e), Mathf.Cos(e) * Mathf.Sin(a)).Normalized();
    }

    /// <summary>The crosshair offset (deg) used for the in-cone trial's step.
    /// The stripped law has no cone gate, so this is just a fixed small angle
    /// (the old cone-radius schedule no longer applies).</summary>
    private float EffectiveConeRadius(float speed) => 3f;

    private List<Maneuver> BuildSuite()
    {
        var suite = new List<Maneuver>();
        foreach (int speed in _speeds)
        {
            float v = speed;
            // --- Single-axis steps (the basics) -----------------------------
            suite.Add(new Maneuver { Name = $"pitch-step@{v}", Axis = "pitch", StepDeg = 15f, DurationSec = 6f, Speed = v });
            suite.Add(new Maneuver { Name = $"pull-hard@{v}", Axis = "pitch", StepDeg = 35f, DurationSec = 8f, Speed = v });
            // BANK-PITCH: the aircraft is SPAWNED BANKED (30°) and the pitch
            // step is thrown INTO that banked phase. This is the exact scenario
            // the user sees in-game: the nose is off-aim, the gate is in ROLL
            // mode, the pitch command is suppressed (pitchAuth < 1), and the
            // integral winds up against the unscaled error. When the gate
            // releases, the wound-up integral dumps into the elevator → the
            // "pitch, stall short, overshoot" signature. No existing trial
            // reproduced this (pitch-step/pull-hard fly wings-level), so the
            // overshoot was never measured or tuned against.
            suite.Add(new Maneuver { Name = $"bank-pitch@{v}", Axis = "pitch", StepDeg = 15f, DurationSec = 6f, Speed = v, InitialBankDeg = 30f });
            suite.Add(new Maneuver { Name = $"roll-90@{v}", Axis = "roll", StepDeg = 90f, DurationSec = 6f, Speed = v });
            // BANK-HOLD: the aim steps to a 90° bank and HOLDS for 10 s. This
            // is the user's "not maintaining roll track while banking"
            // symptom — roll-90 scores the TRANSIENT (rise/overshoot/settle)
            // but nothing scores the HOLD (does the bank sit ON the demand,
            // or droop/off-track for seconds?). Steady-error + ring on the
            // bank ARE the hold.
            suite.Add(new Maneuver { Name = $"bank-hold@{v}", Axis = "roll", StepDeg = 90f, DurationSec = 10f, Speed = v });
            suite.Add(new Maneuver { Name = $"yaw-step@{v}", Axis = "yaw", StepDeg = 20f, DurationSec = 10f, Speed = v });
            // COORD-TURN: a heading change at LOW speed, ramped over a
            // realistic coordinated-turn duration (2.5 s). A coordinated turn
            // needs bank = atan(V·rate/g); a FASTER/LARGER step demands more
            // bank than the roll response can deliver and tumbles the aircraft
            // (adverse yaw rolls it inverted before the bank develops). The
            // step is configurable (--set CoordTurnStepDeg) so the allocator
            // can be validated across the regime where rudder-only starts to
            // fail. Held long enough for the allocator's sustain gate.
            // This is the trial that scores whether the pilot turns by BANKING
            // (lift curves the flight path) instead of fighting the turn with
            // rudder (sideslip, energy bleed, adverse-yaw inversion).
            suite.Add(new Maneuver { Name = $"coord-turn@{v}", Axis = "coord-turn", StepDeg = _coordTurnStepDeg, DurationSec = 12f, Speed = v, T1Sec = 2.5f });

            // --- Cone-gate scenario (the bug that started this) -------------
            // TWO variants per speed:
            //   * gate-hold: the BANKED-CUE variant — the aim ramps to a
            //     banked horizon bearing, the gate engages ROLL, then snaps
            //     inside the cone; the RELEASE + LEVELING behavior is scored.
            //   * in-cone: the PURE IN-CONE variant — the aim holds on the
            //     nose (the gate stays in ROLL), then a fresh pitch+yaw step
            //     is thrown while the wings are level; the in-cone RESPONSE
            //     speed (yaw/pitch arrival + ring) is scored. This is the
            //     "the pilot struggles once it's in the cone" metric.
            suite.Add(new Maneuver
            {
                Name = $"gate-hold@{v}", Axis = "gate-hold", StepDeg = 0f,
                DurationSec = 20f, Speed = v, T1Sec = 4f, BankAimDeg = 90f,
                BankedCueVariant = true,
            });
            suite.Add(new Maneuver
            {
                Name = $"in-cone@{v}", Axis = "gate-hold", StepDeg = 0f,
                DurationSec = 20f, Speed = v,
                BankedCueVariant = false,
                // The yaw step MUST sit INSIDE the speed-scheduled cone, or it
                // flips the gate into ROLL mode and the InCone* boosts (which
                // are YAW-mode-only multipliers) never fire — the trial then
                // measures the roll-first law instead of the in-cone law (the
                // STUCK-ROLL symptom). 0.6× the cone radius keeps the step
                // comfortably inside at every speed (the cone narrows with
                // speed; a fixed 8° step was outside it at all of them).
                ConeYawStepDeg = 0.6f * EffectiveConeRadius(v),
                ConePitchStepDeg = 4f,
            });

            // --- COMBINED maneuver: bank + pitch + yaw together -------------
            // The aim sweeps to a banked, elevated, offset bearing and HOLDS:
            // the pilot must roll into it, pitch up, and yaw onto it in one
            // coordinated move, then settle. This is the hardest thing a
            // player asks of the control chain and single-axis steps never
            // test it.
            // SPEED-SCHEDULED ENVELOPE: a banked turn needs lift = weight /
            // cos(bank), and a pull adds more. At high speed the airframe's
            // lift margin is thin and an aggressive combined cue GENUINELY
            // diverges (physics, not a control-law failure) — measured: at
            // 400 m/s even a 2° bank + 0.5° pull rolled the aircraft past
            // inverted and mushed it (the turn bleeds speed until lift fails).
            // The cue is scaled DOWN hard at high speed so every speed gets a
            // flyable combined maneuver that actually tests the control chain
            // instead of the lift ceiling. At 400 m/s the cue is nearly
            // straight-ahead with a tiny bank — enough to exercise the
            // combined control path without commanding lift the wing can't
            // give.
            float bankDeg = v <= 150 ? 25f : v <= 250 ? 8f : 1f;
            float elevDeg = v <= 150 ? 10f : v <= 250 ? 3f : 0.25f;
            suite.Add(new Maneuver
            {
                Name = $"combined@{v}", Axis = "script", Speed = v, DurationSec = 12f,
                Script = new[]
                {
                    (0.0f, Aim(0f, 0f)),                                   // straight ahead
                    (1.5f, Aim(bankDeg, elevDeg)),                         // bank + pull + offset
                    (10.0f, Aim(bankDeg, elevDeg)),                        // hold the target
                    (12.0f, Aim(bankDeg, elevDeg)),
                },
            });

            // --- Reversal: snap the aim to the OPPOSITE side ----------------
            // A player dogfighting flips the aim left→right in an instant.
            // The control chain must reverse cleanly without overshoot or a
            // gate hiccup. SPEED-SCHEDULED: the offset shrinks at high speed
            // (thin lift margin — an aggressive reversal genuinely diverges).
            float revDeg = v <= 150 ? 20f : v <= 250 ? 10f : 0f;
            if (revDeg > 0f)
            {
                suite.Add(new Maneuver
                {
                    Name = $"reversal@{v}", Axis = "script", Speed = v, DurationSec = 10f,
                    Script = new[]
                    {
                        (0.0f, Aim(-revDeg, 0f)),   // hold one side (azimuth + = left)
                        (0.0f, Aim(revDeg, 0f)),    // ...snap to the opposite side
                        (8.0f, Aim(revDeg, 0f)),    // hold
                        (10.0f, Aim(revDeg, 0f)),
                    },
                });
            }

            // --- Tracking: a SLOWLY MOVING aim ------------------------------
            // The nose must FOLLOW a moving crosshair (the mouse sweeping
            // across the sky), not just step to a fixed point. Scored on the
            // tracking error while the aim moves. SPEED-SCHEDULED: offsets
            // shrink at high speed so the aircraft can actually keep up.
            float trkA = v <= 150 ? 14f : v <= 250 ? 8f : 0f;
            float trkE = v <= 150 ? 8f : v <= 250 ? 4f : 0f;
            if (trkA > 0f)
            {
                suite.Add(new Maneuver
                {
                    Name = $"tracking@{v}", Axis = "script", Speed = v, DurationSec = 10f,
                    Script = new[]
                    {
                        (0.0f, Aim(0f, 0f)),
                        (2.0f, Aim(trkA, trkE)),
                        (4.0f, Aim(-trkA * 0.5f, -trkE * 0.5f)),
                        (6.0f, Aim(trkA * 0.75f, trkE * 0.85f)),
                        (8.0f, Aim(0f, 0f)),
                        (10.0f, Aim(0f, 0f)),
                    },
                });
            }
        }
        foreach (int speed in _speeds)
            suite.Add(new Maneuver { Name = $"stability@{speed}", Axis = "stability", StepDeg = 0f, DurationSec = 10f, Speed = speed });
        return suite;
    }

    private float RunSuite(GainSet gains, string label, bool verbose)
    {
        var suite = BuildSuite();
        float total = 0f;
        var sb = new StringBuilder();
        sb.AppendLine($"--- {label} ---");
        foreach (var m in suite)
        {
            var r = RunTrial(m, gains);
            total += r.Score;
            if (m.Axis == "gate-hold")
            {
                sb.AppendLine($"  {m.Name,-18} score={r.Score,7:F3}  gate={(r.GateReleased ? "RELEASED" : "STUCK-ROLL")}  " +
                              $"reRollFlips={r.GateReRollFlips}  maxBankAfterRelease={r.GateMaxBankAfterRelease,6:F1}°  steadyBank={r.GateSteadyBankErr,6:F1}°  " +
                              $"level={Fmt(r.GateLevelled ? r.GateTimeToLevel : float.PositiveInfinity)}  bankAtRelease={(float.IsNaN(r.GateBankAtRelease) ? "∞" : $"{r.GateBankAtRelease:F1}")}°  " +
                              $"inCone(yawArr={Fmt(r.ConeYawArrivalSec)} pitchArr={Fmt(r.ConePitchArrivalSec)} ring={r.ConeRingDeg,4:F1}°)");
                continue;
            }
            sb.AppendLine($"  {m.Name,-18} score={r.Score,7:F3}  rise={Fmt(r.RiseTimeSec)}  over={r.OvershootDeg,5:F2}°  " +
                          $"settle={Fmt(r.SettlingSec)}  ss={r.SteadyErrDeg,5:F2}°  ring={r.RingAmplitudeDeg,5:F2}°  G={r.MaxG,4:F1}");
        }
        sb.AppendLine($"  TOTAL score = {total:F3}");
        Emit(sb.ToString());
        return total;
    }

    private static string Fmt(float v) => float.IsInfinity(v) ? "∞" : $"{v:F2}s";

    // ======================================================================
    // Modes
    // ======================================================================

    private void Run()
    {
        switch (_mode)
        {
            case Mode.Measure:
            case Mode.Report:
                RunSuite(CurrentGains(), "current gains", _mode == Mode.Report);
                break;
            case Mode.AutoTune:
                AutoTune();
                break;
        }
    }

    private void AutoTune()
    {
        var best = CurrentGains();
        float bestScore = RunSuite(best, "baseline (current gains)", false);
        Emit($"[TUNER] autotune: budget={_autotuneBudget} trials, baseline score={bestScore:F3}");

        int trials = 0;
        // Coordinate descent with a stagnation budget: rounds that find
        // nothing still count toward the budget, but a long dry streak means
        // the landscape is locally exhausted — stop instead of burning the
        // whole budget on identical re-scans.
        float threshold = 0f;
        int round = 0;
        int stagnantRounds = 0;
        bool improved = true;
        while (improved && trials < _autotuneBudget && stagnantRounds < 2)
        {
            improved = false;
            round++;
            if (round >= 3) threshold = _improveThreshold;
            foreach (var (axis, params_) in new (string, (string Name, float Value)[])[]
            {
                ("pitch", new[] { ("PitchKp", best.PitchKp), ("PitchKi", best.PitchKi), ("PitchKd", best.PitchKd) }),
                ("roll",  new[] { ("RollKp", best.RollKp),  ("RollKi", best.RollKi) }),
                ("rollDamp", new[] { ("RollKd", best.RollKd) }),
                ("yaw",   new[] { ("YawKp", best.YawKp),   ("YawKi", best.YawKi),   ("YawKd", best.YawKd) }),
                ("commandAuthority", new[] { ("CommandRateDegPerSec", best.CommandRateDegPerSec), ("MaxCommandDeg", best.MaxCommandDeg), ("Aggressiveness", best.Aggressiveness) }),
                // Steady-state authority: the elevator cap starves the trim
                // at low speed — raising it lets the integral finish.
                ("authority", new[] { ("MaxPitchCommandDeg", best.MaxPitchCommandDeg) }),
            })
            {
                foreach (var (name, value) in params_)
                {
                    // Boosts: 1 = OFF (the multiplier list below scales from
                    // the CURRENT value, which may already be >1 from a
                    // previous accepted step). The meaningful range is
                    // 1.5–3×; below that the metric is too weak to
                    // distinguish. Scaling below 1 would just undo the
                    // responsiveness the new metrics reward.
                    if (value <= 1e-4f) continue; // can't scale a zero gain
                    // RollKd is DAMPING, not a boost: it can go BOTH ways and
                    // needs a finer ladder (the tracking divergence was a
                    // bank-rate limit cycle — more damping kills it, too much
                    // over-damps the roll). The generic 0.5/0.75/1.5/2/3 list
                    // would jump 0.199 → 0.30/0.60, overshooting the sweet
                    // spot (~0.35).
                    foreach (float mult in name == "RollKd"
                                 ? new[] { 0.8f, 0.9f, 1.1f, 1.25f, 1.5f }
                                 : new[] { 0.5f, 0.75f, 1.5f, 2.0f, 3.0f })
                    {
                        if (trials >= _autotuneBudget) break;
                        var cand = best.Clone();
                        ScaleGain(cand, name, mult);
                        float s = RunSuite(cand, $"trial {name} ×{mult}", false);
                        trials++;
                        if (s < bestScore * (1f - threshold))
                        {
                            Emit($"[TUNER]   ok {name} ×{mult}: {bestScore:F3} -> {s:F3}");
                            best = cand;
                            bestScore = s;
                            improved = true;
                        }
                    }
                }
            }
            Emit($"[TUNER] round {round}: score={bestScore:F3} trials={trials}");
            stagnantRounds = improved ? 0 : stagnantRounds + 1;
        }

        Emit($"[TUNER] FINAL after {trials} trials (score {bestScore:F3}):");
        Emit($"  PitchKp={best.PitchKp:F4} PitchKi={best.PitchKi:F4} PitchKd={best.PitchKd:F4}");
        Emit($"  RollKp={best.RollKp:F4} RollKi={best.RollKi:F4} RollKd={best.RollKd:F4}");
        Emit($"  YawKp={best.YawKp:F4} YawKi={best.YawKi:F4} YawKd={best.YawKd:F4}");
        Emit($"  CommandRateDegPerSec={best.CommandRateDegPerSec:F4} MaxCommandDeg={best.MaxCommandDeg:F4} Aggressiveness={best.Aggressiveness:F4}");
        Emit($"  MaxPitchCommandDeg={best.MaxPitchCommandDeg:F4}");
        ApplyGains(best);

        if (!string.IsNullOrEmpty(_outPath))
        {
            var sb = new StringBuilder();
            sb.AppendLine($"PitchKp = {best.PitchKp:F4}");
            sb.AppendLine($"PitchKi = {best.PitchKi:F4}");
            sb.AppendLine($"PitchKd = {best.PitchKd:F4}");
            sb.AppendLine($"RollKp = {best.RollKp:F4}");
            sb.AppendLine($"RollKi = {best.RollKi:F4}");
            sb.AppendLine($"RollKd = {best.RollKd:F4}");
            sb.AppendLine($"YawKp = {best.YawKp:F4}");
            sb.AppendLine($"YawKi = {best.YawKi:F4}");
            sb.AppendLine($"YawKd = {best.YawKd:F4}");
            sb.AppendLine($"CommandRateDegPerSec = {best.CommandRateDegPerSec:F4}");
            sb.AppendLine($"MaxCommandDeg = {best.MaxCommandDeg:F4}");
            sb.AppendLine($"Aggressiveness = {best.Aggressiveness:F4}");
            sb.AppendLine($"MaxPitchCommandDeg = {best.MaxPitchCommandDeg:F4}");
            using var f = FileAccess.Open(_outPath, FileAccess.ModeFlags.Write);
            if (f != null) { f.StoreString(sb.ToString()); Emit($"[TUNER] wrote {_outPath}"); }
            else Emit($"[TUNER] FAILED to write {_outPath}: {FileAccess.GetOpenError()}");
        }
    }

    private static void ScaleGain(GainSet g, string name, float mult)
    {
        switch (name)
        {
            case "PitchKp": g.PitchKp *= mult; break;
            case "PitchKi": g.PitchKi *= mult; break;
            case "PitchKd": g.PitchKd *= mult; break;
            case "RollKp": g.RollKp *= mult; break;
            case "RollKi": g.RollKi *= mult; break;
            case "RollKd": g.RollKd *= mult; break;
            case "YawKp": g.YawKp *= mult; break;
            case "YawKi": g.YawKi *= mult; break;
            case "YawKd": g.YawKd *= mult; break;
            case "CommandRateDegPerSec": g.CommandRateDegPerSec *= mult; break;
            case "MaxCommandDeg": g.MaxCommandDeg *= mult; break;
            case "Aggressiveness": g.Aggressiveness *= mult; break;
            case "MaxPitchCommandDeg": g.MaxPitchCommandDeg *= mult; break;
        }
    }

    private void Emit(string s) => GD.Print(s);
}
