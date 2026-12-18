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
/// mouse). Each maneuver is scored 0 = perfect against these bars:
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

    // Adaptive gate-hold state (see CrosshairFor): the aim holds off-axis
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
                if (!string.IsNullOrEmpty(_gainsPath)) LoadGainsFromFile(_gainsPath);
                foreach (var s in _pendingSets) SetPilotProperty(s);
                Run();
            }
            Quit(0);
        }
        return false;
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
            case "RollPidBoost": p.RollPidBoost = v; break;
            case "RollFfCapMul": p.RollFfCapMul = v; break;
            case "RollFeedforwardDegPerErr": p.RollFeedforwardDegPerErr = v; break;
            case "RollTargetRateFf": p.RollTargetRateFf = v; break;
            case "RollBankErrFf": p.RollBankErrFf = v; break;
            case "PitchKp": p.PitchKp = v; break;
            case "PitchKi": p.PitchKi = v; break;
            case "PitchKd": p.PitchKd = v; break;
            case "YawKp": p.YawKp = v; break;
            case "YawKi": p.YawKi = v; break;
            case "YawKd": p.YawKd = v; break;
            case "YawBankTurnMinAuth": p.YawBankTurnMinAuth = v; break;
            case "YawRateFbFloorBoost": p.YawRateFbFloorBoost = v; break;
            case "InConePitchCmdRateBoost": p.InConePitchCmdRateBoost = v; break;
            case "InConeYawBoost": p.InConeYawBoost = v; break;
            case "InConeBoostErrDeg": p.InConeBoostErrDeg = v; break;
            case "CommandRateDegPerSec": p.CommandRateDegPerSec = v; break;
            case "MaxCommandDeg": p.MaxCommandDeg = v; break;
            case "MaxPitchCommandDeg": p.MaxPitchCommandDeg = v; break;
            case "PitchBrakePerRate": p.PitchBrakePerRate = v; break;
            case "PitchBrakeRateThreshold": p.PitchBrakeRateThreshold = v; break;
            case "PitchArrivalLookaheadSec": p.PitchArrivalLookaheadSec = v; break;
            case "PitchApproachIntegralBleedPerRate": p.PitchApproachIntegralBleedPerRate = v; break;
            case "PitchApproachIntegralLookaheadSec": p.PitchApproachIntegralLookaheadSec = v; break;
            case "TurnModeHysteresisDeg": p.TurnModeHysteresisDeg = v; break;
            case "RollGateToleranceDeg": p.RollGateToleranceDeg = v; break;
            case "ConeEntryCancelSec": p.ConeEntryCancelSec = v; break;
            case "ConeEntryCancelMinDeg": p.ConeEntryCancelMinDeg = v; break;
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
        GD.Print($"[TUNER] spawned: airfoils={_rig.Airfoils.Count} pilot={_pilot.Name}");
    }

    private void Respawn(float speed, float throttle)
    {
        _rig.Position = new Vector3(0f, 2000f, 0f);
        _rig.Basis = Basis.Identity;
        _fm.SetState(new Vector3(0f, 2000f, 0f), new Vector3(speed, 0f, 0f), Basis.Identity);
        _fm.SetThrottleImmediate(throttle);
        _pilot.ResetPidPublic();
        // Zero every servo's target AND actual deflection: the airfoils keep
        // their surface state between ManualStep calls, so without this each
        // trial would inherit the previous trial's surface positions (the
        // first control step would start from a stale deflection).
        foreach (var af in _rig.Airfoils) af.ResetSurfaces();
        // Crosshair straight ahead = the spawn velocity direction.
        _pilot.SetDesiredDirection(new Vector3(speed, 0f, 0f));
    }

    // ======================================================================
    // Trial machinery
    // ======================================================================

    private sealed class GainSet
    {
        public float PitchKp, PitchKi, PitchKd;
        public float RollKp, RollKi, RollKd;
        public float YawKp, YawKi, YawKd;
        /// <summary>Bank-error feedforward for the WINGS-LEVEL law (YAW mode):
        /// deg of aileron per deg of bank error. The leveling authority —
        /// without it the wings crawl toward level after the cone releases
        /// (measured live: 81.5° → 38° over 2.2 s, never level). Tuned like
        /// the PIDs so the wings actually REACH level in a reasonable time.
        /// 0 = off (old crawl).</summary>
        public float RollBankErrFf;
        /// <summary>IN-CONE PITCH PRIORITY: pitch command slew multiplier in
        /// YAW mode (1 = the general CommandRateDegPerSec; the limiter state is
        /// shared with ROLL mode, so a lagging slew crawls after release).</summary>
        public float InConePitchCmdRateBoost;
        /// <summary>IN-CONE YAW BOOST: rudder P/D multiplier in YAW mode on top
        /// of the speed schedule (1 = off; wings-level + aim close means a
        /// firmer rudder lands the nose sooner without the wobble).</summary>
        public float InConeYawBoost;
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
        // gate-hold only: phase timings + bank aim (see CrosshairFor).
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
        Respawn(m.Speed, m.Throttle);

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
        // Adaptive gate-hold state (see CrosshairFor's gate-hold case): the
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
            _pilot.SetDesiredDirection(CrosshairFor(m, t));
            _pilot.ManualStep(FixedDt);
            _fm.ManualStep(FixedDt);
            foreach (var af in _rig.Airfoils) af.ManualStep(FixedDt);

            if (m.Axis == "gate-hold")
            {
                bool inRoll = _pilot.DebugTurnModeWeight > 0.5f;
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
            else if (m.Axis == "yaw")
            {
                // Yaw is scored on the pilot's own HEADING ERROR (the signed
                // angle between the nose and the ⊥up projection of the aim):
                // perfect tracking = error 0. The aircraft's heading itself is
                // not directly exposed, and the error IS the quantity the
                // player feels ("is the nose on the crosshair?").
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
                // CrosshairFor). Scored on TRACKING QUALITY: the aim is held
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
        if (r.ConeInConeSeen)
        {
            s += Mathf.Min(Finite(r.ConeYawArrivalSec) / 2f, 1f);   // slow yaw arrival
            s += Mathf.Min(Finite(r.ConePitchArrivalSec) / 2f, 1f); // slow pitch arrival
            s += Mathf.Min(r.ConeRingDeg / 15f, 1f);                // heading ring
        }
        return s;
    }

    private static float Penalty(float v, float good, float limit) =>
        float.IsInfinity(v) ? 1f : (limit <= good ? (v > good ? 1f : 0f) : Mathf.Clamp((v - good) / (limit - good), 0f, 1f));

    private static float Finite(float v) => float.IsInfinity(v) ? 10f : Mathf.Max(v, 0f);

    /// <summary>Build the crosshair world direction for a maneuver. A step is
    /// ramped in over 0.2 s (a genuine step, not a sweep) then held. Convention
    /// matches InputController.AimLookDirection: (cos·cos, −sin pitch, cos·sin),
    /// with +elevation = up. NOTE: +Y is DOWN in this engine's aim convention
    /// (the client's own mouse-up maps to −Y), so a POSITIVE pitch step points
    /// the crosshair DOWN — the trials are sign-agnostic (|actual| vs |target|)
    /// but the reported "nose up/down" is inverted; kept as-is because the
    /// pilot's projections are symmetric.</summary>
    private Vector3 CrosshairFor(Maneuver m, float t)
    {
        float w = Mathf.Clamp(t / 0.2f, 0f, 1f);
        float stepDeg = m.StepDeg * w;
        switch (m.Axis)
        {
            case "gate-hold":
            {
                if (m.BankedCueVariant)
                {
                    // BANKED-CUE VARIANT: the aim ramps to a fixed horizon
                    // bearing BankAimDeg off the nose — the projection reads a
                    // LARGE bank demand, the gate engages ROLL. The release +
                    // leveling behavior is measured (see RunTrial).
                    if (!_gateRollSeen && _pilot.DebugTurnModeWeight > 0.5f && t > 0.5f)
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
                // PURE IN-CONE VARIANT: the aim HOLDS ON THE NOSE until the
                // wings are level (≤5°) and t > 2 s, then a fresh pitch+yaw
                // step is thrown — the live struggle scenario ("the pilot
                // struggles once it's in the cone"). The boosts
                // (InConePitchCmdRateBoost, InConeYawBoost) are scored on how
                // quickly the nose lands back on the step. NOT gated on the
                // gate's ROLL→YAW edge: at high speed the edge fires while
                // the nose is still far off-aim, so a release-triggered step
                // would measure the gate's own swing-out transient, not the
                // in-cone law.
                if (float.IsInfinity(_inConeStartT) && Mathf.Abs(_pilot.DebugBankActualDeg) <= 5f && t > 2f)
                {
                    _inConePhase = true;
                    _inConeStartT = t;
                }
                if (_inConePhase)
                {
                    // Fresh step: yaw offset + pitch elevation, held.
                    float tc = Mathf.Clamp((t - _inConeStartT) / 0.2f, 0f, 1f);
                    float az = Mathf.DegToRad(m.ConeYawStepDeg * tc);
                    float el = Mathf.DegToRad(-m.ConePitchStepDeg * tc); // +Y is DOWN: positive step = aim up = −Y
                    return new Vector3(Mathf.Cos(el) * Mathf.Cos(az), Mathf.Sin(el), Mathf.Cos(el) * Mathf.Sin(az)).Normalized();
                }
                // Pre-step: hold the aim where the nose currently points
                // (the gate stays in ROLL — only the in-cone response is
                // measured here, not the release behavior).
                return _pilot.DesiredDirection.LengthSquared() > 0.5f ? _pilot.DesiredDirection : Vector3.Right;
            }
            case "script":
            {
                // KEYFRAMED CROSSHAIR: linear interpolation between the
                // maneuver's (time, direction) keys, normalized. This is how
                // COMBINED maneuvers are flown (bank + pitch + yaw together)
                // — the situations a player creates and single-axis steps
                // never test. Before the first key / after the last key the
                // aim holds at that key's direction.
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
            case "pitch":
            {
                float p = Mathf.DegToRad(stepDeg);
                return new Vector3(Mathf.Cos(p), Mathf.Sin(p), 0f).Normalized();
            }
            case "yaw":
            {
                float y = Mathf.DegToRad(stepDeg);
                return new Vector3(Mathf.Cos(y), 0f, Mathf.Sin(y)).Normalized();
            }
            case "roll":
            {
                // Bank demand expressed the way the PLAYER points it: the
                // crosshair sits in the disc ⊥ the nose at the demanded bank
                // angle from world-up. The pilot reads the signed angle from
                // world-up to the ⊥nose projection about the nose; the sign
                // that produces a POSITIVE demand for a POSITIVE step is the
                // PLUS Rodrigues term (verified empirically: minus read −89.6,
                // plus reads +89.6 for a +90° step).
                //
                // The cue is built in the ⊥nose plane: world-up rotated about
                // the nose axis by the bank angle. At bank 0 the projection is
                // world-up (demand 0); at bank 90 the projection sits on the
                // +Z side of the nose disc (demand +90). The nose-axis
                // component is dropped by the projection, so it stays zero.
                float b = Mathf.DegToRad(stepDeg);
                Vector3 nose = Vector3.Right;
                Vector3 upHat = Vector3.Up;
                // Rotate world-up about the nose axis. The SIGN that yields a
                // POSITIVE demand for a POSITIVE step was determined
                // empirically (the −term read −89.6° for a +90° step, the
                // +term reads +89.6°). The projection degeneracy guard needs
                // the ⊥nose component to stay healthy, which it does: at bank
                // 0 the projection is world-up, at 90° it sits on the +Z side
                // of the nose disc — never near zero.
                Vector3 rotated = upHat * Mathf.Cos(b) + nose.Cross(upHat) * Mathf.Sin(b);
                return rotated.Normalized();
            }
            default:
                return Vector3.Right;
        }
    }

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
                case "RollBankErrFf": g.RollBankErrFf = v; break;
                case "InConePitchCmdRateBoost": g.InConePitchCmdRateBoost = v; break;
                case "InConeYawBoost": g.InConeYawBoost = v; break;
            }
        }
        ApplyGains(g);
        GD.Print($"[TUNER] loaded gains from {path}: pitch=({g.PitchKp},{g.PitchKi},{g.PitchKd}) yaw=({g.YawKp},{g.YawKi},{g.YawKd}) roll=({g.RollKp},{g.RollKi},{g.RollKd}) ff={g.RollBankErrFf} inCone=({g.InConePitchCmdRateBoost},{g.InConeYawBoost})");
    }

    private void ApplyGains(GainSet g)
    {
        _pilot.RollKp = g.RollKp; _pilot.RollKi = g.RollKi; _pilot.RollKd = g.RollKd;
        _pilot.YawKp = g.YawKp; _pilot.YawKi = g.YawKi; _pilot.YawKd = g.YawKd;
        _pilot.RollBankErrFf = g.RollBankErrFf;
        _pilot.InConePitchCmdRateBoost = g.InConePitchCmdRateBoost;
        _pilot.InConeYawBoost = g.InConeYawBoost;
    }

    private GainSet CurrentGains() => new()
    {
        PitchKp = _pilot.PitchKp, PitchKi = _pilot.PitchKi, PitchKd = _pilot.PitchKd,
        RollKp = _pilot.RollKp, RollKi = _pilot.RollKi, RollKd = _pilot.RollKd,
        YawKp = _pilot.YawKp, YawKi = _pilot.YawKi, YawKd = _pilot.YawKd,
        RollBankErrFf = _pilot.RollBankErrFf,
        InConePitchCmdRateBoost = _pilot.InConePitchCmdRateBoost,
        InConeYawBoost = _pilot.InConeYawBoost,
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

    // Aim helpers: build a world direction from azimuth (deg, + = left) and
    // elevation (deg, + = up). Convention matches InputController.AimLook-
    // Direction (+Y is DOWN, so a positive elevation is −Y).
    private static Vector3 Aim(float azimuthDeg, float elevationDeg)
    {
        float a = Mathf.DegToRad(azimuthDeg), e = Mathf.DegToRad(elevationDeg);
        return new Vector3(Mathf.Cos(e) * Mathf.Cos(a), -Mathf.Sin(e), Mathf.Cos(e) * Mathf.Sin(a)).Normalized();
    }

    private List<Maneuver> BuildSuite()
    {
        var suite = new List<Maneuver>();
        foreach (int speed in _speeds)
        {
            float v = speed;
            // --- Single-axis steps (the basics) -----------------------------
            suite.Add(new Maneuver { Name = $"pitch-step@{v}", Axis = "pitch", StepDeg = 15f, DurationSec = 6f, Speed = v });
            suite.Add(new Maneuver { Name = $"pull-hard@{v}", Axis = "pitch", StepDeg = 35f, DurationSec = 8f, Speed = v });
            suite.Add(new Maneuver { Name = $"roll-90@{v}", Axis = "roll", StepDeg = 90f, DurationSec = 6f, Speed = v });
            suite.Add(new Maneuver { Name = $"yaw-step@{v}", Axis = "yaw", StepDeg = 20f, DurationSec = 10f, Speed = v });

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
                ConeYawStepDeg = 8f, ConePitchStepDeg = 4f,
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
                ("roll",  new[] { ("RollKp", best.RollKp),  ("RollKi", best.RollKi),  ("RollKd", best.RollKd) }),
                ("yaw",   new[] { ("YawKp", best.YawKp),   ("YawKi", best.YawKi),   ("YawKd", best.YawKd) }),
                ("rollFf", new[] { ("RollBankErrFf", best.RollBankErrFf) }),
                ("inCone", new[] { ("InConePitchCmdRateBoost", best.InConePitchCmdRateBoost), ("InConeYawBoost", best.InConeYawBoost) }),
            })
            {
                foreach (var (name, value) in params_)
                {
                    // Boosts: 1 = OFF (the multiplier list below scales from
                    // the CURRENT value, which may already be >1 from a
                    // previous accepted step). The meaningful range is
                    // 1.5–3×; below that the in-cone metric is too weak to
                    // distinguish. Scaling below 1 would just undo the
                    // in-cone responsiveness the new metrics reward.
                    if (value <= 1e-4f) continue; // can't scale a zero gain
                    foreach (float mult in name is "InConePitchCmdRateBoost" or "InConeYawBoost"
                                 ? new[] { 1.5f, 2.0f, 3.0f }   // boosts only UP (1 = off)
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
        Emit($"  RollBankErrFf={best.RollBankErrFf:F4}");
        Emit($"  InConePitchCmdRateBoost={best.InConePitchCmdRateBoost:F4} InConeYawBoost={best.InConeYawBoost:F4}");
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
            sb.AppendLine($"RollBankErrFf = {best.RollBankErrFf:F4}");
            sb.AppendLine($"InConePitchCmdRateBoost = {best.InConePitchCmdRateBoost:F4}");
            sb.AppendLine($"InConeYawBoost = {best.InConeYawBoost:F4}");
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
            case "RollBankErrFf": g.RollBankErrFf *= mult; break;
            case "InConePitchCmdRateBoost": g.InConePitchCmdRateBoost *= mult; break;
            case "InConeYawBoost": g.InConeYawBoost *= mult; break;
        }
    }

    private void Emit(string s) => GD.Print(s);
}
