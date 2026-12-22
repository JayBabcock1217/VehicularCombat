using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The cockpit / pilot. CONTROL LAW: three independent PIDs (one per axis).
/// Each axis projects the aim onto its own plane to get the error, feeds it
/// through a PID (clamped integral anti-windup + damping on the live rate +
/// rate-limited output), and routes the result to the control surfaces:
///   • PITCH — ⊥RIGHT wing axis: signed angle from UP to projection.
///   • ROLL  — ⊥NOSE: signed angle from WORLD up to the aim projection.
///   • YAW   — ⊥UP (world): signed angle from FORWARD to projection.
/// </summary>
[GlobalClass]
public partial class Pilot : VehicleComponent
{
    // ======================================================================
    // PID GAINS — the ONLY tuning surface that affects the control law.
    // ======================================================================

    [ExportGroup("Pitch PID")]
    /// <summary>Pitch proportional gain (deg of elevator per deg of error).</summary>
    [Export] public float PitchKp { get; set; } = 0.6f;
    /// <summary>Pitch integral gain.</summary>
    [Export] public float PitchKi { get; set; } = 0.15f;
    /// <summary>Pitch derivative gain (acts on the live pitch rate).</summary>
    [Export] public float PitchKd { get; set; } = 0.2f;

    [ExportGroup("Roll PID")]
    /// <summary>Roll proportional gain (deg of aileron per deg of bank error).</summary>
    [Export] public float RollKp { get; set; } = 0.6f;
    /// <summary>Roll integral gain.</summary>
    [Export] public float RollKi { get; set; } = 0.15f;
    /// <summary>Roll derivative gain (acts on the live bank rate).</summary>
    [Export] public float RollKd { get; set; } = 0.5f;
    /// <summary>Roll feedforward (deg of aileron per deg of bank error). Pure
    /// feedback is painfully slow — the command only grows as the error is
    /// chased — so this commands aileron proportional to the bank ERROR
    /// itself (signed toward the error), and the PID trims the arrival.
    /// 0 = off (pure feedback).</summary>
    [Export] public float RollFeedforward { get; set; } = 0.3f;

    [ExportGroup("Yaw PID")]
    /// <summary>Yaw proportional gain (deg of rudder per deg of heading error).</summary>
    [Export] public float YawKp { get; set; } = 0.6f;
    /// <summary>Yaw integral gain.</summary>
    [Export] public float YawKi { get; set; } = 0.5f;
    /// <summary>Yaw derivative gain (acts on the live yaw rate).</summary>
    [Export] public float YawKd { get; set; } = 0.3f;

    // ======================================================================
    // Command limits (the minimal safety layer around the raw PIDs)
    // ======================================================================

    [ExportGroup("Command limits")]
    /// <summary>Hard clamp on each axis's surface command (deg).</summary>
    [Export] public float MaxCommandDeg { get; set; } = 25f;
    /// <summary>Separate, lower clamp on the pitch command (deg). 0 = use
    /// MaxCommandDeg.</summary>
    [Export] public float MaxPitchCommandDeg { get; set; } = 0f;
    /// <summary>Command slew rate (deg/s) — the output rate limiter, so no
    /// command ever snaps.</summary>
    [Export] public float CommandRateDegPerSec { get; set; } = 180f;
    /// <summary>Global aggressiveness multiplier on the command slew rate.
    /// 1 = baseline; &gt;1 = snappier.</summary>
    [Export] public float Aggressiveness { get; set; } = 1f;

    // ======================================================================
    // Rate brakes — the anti-overshoot layer
    // ======================================================================
    // The PID's D term fights ANY rate change (it also slows the useful
    // slew toward the target). A rate brake fights ONLY the rate that
    // carries the aircraft PAST the crosshair: while the error and the
    // measured rate share a sign (the aircraft is moving toward — and will
    // overshoot — the aim), an opposing command proportional to that rate
    // is added on top of the PID output. When the error reverses sign the
    // brake vanishes, so arrival is never slowed more than the D term.
    [ExportGroup("Rate brakes (anti-overshoot)")]
    /// <summary>Deg of opposing pitch command per deg/s of pitch rate toward
    /// the aim. 0 = off (legacy).</summary>
    [Export] public float PitchRateBrake { get; set; } = 0f;
    /// <summary>Same, for the roll axis (deg of aileron per deg/s of bank
    /// rate toward the demanded bank).</summary>
    [Export] public float RollRateBrake { get; set; } = 0f;
    /// <summary>Same, for the yaw axis (deg of rudder per deg/s of yaw rate
    /// toward the aim).</summary>
    [Export] public float YawRateBrake { get; set; } = 0f;

    // ======================================================================
    // Roll arrival brake — cap the command on a big bank demand
    // ======================================================================
    // On a large demand (e.g. roll-90) the feedforward saturates the aileron
    // at full deflection and the wings roll THROUGH the demanded bank at
    // full rate — by the time the error shrinks the brake/rate feedback can
    // no longer arrest it (measured: 89° overshoot on the MiG-21). The
    // arrival brake caps the roll command to RollArrivalBrakeCmdDeg while
    // |error| > RollArrivalBrakeErrDeg, so the wings approach at a finite
    // rate and the PID's own rate feedback can land them ON the demand.
    // 0 error threshold = off (legacy).
    [Export] public float RollArrivalBrakeErrDeg { get; set; } = 0f;
    [Export] public float RollArrivalBrakeCmdDeg { get; set; } = 0f;

    // ======================================================================
    // Axis allocator — bank-to-turn coordination
    // ======================================================================
    // The three PIDs are blind to each other: a heading error is chased with
    // RUDDER alone, which fights the airframe (sideslip, energy bleed, slow
    // arrival). A real fighter turns by BANKING — lift curves the flight path
    // — and uses rudder only to keep the turn coordinated. This allocator
    // sits ABOVE the PIDs: it never changes their math, it reshapes the axis
    // DEMANDS before they are routed. When a heading error is SUSTAINED (not
    // a transient) it converts part of that error into a BANK demand, so the
    // roll axis owns the turn and the rudder drops to coordination trim.
    // Engage gate: |heading error| > deadband, held for SustainSec — so a
    // brief crosswind puff or a deliberate roll cue never trips it.
    [ExportGroup("Axis allocator (bank-to-turn)")]
    /// <summary>Master switch. Off = legacy rudder-chased turns (default, so
    /// nothing changes until opted in).</summary>
    [Export] public bool BankToTurnEnabled { get; set; } = false;
    /// <summary>Heading error (deg) below which the allocator ignores the
    /// error — prevents jitter-chasing small transients.</summary>
    [Export] public float BankToTurnDeadbandDeg { get; set; } = 5f;
    /// <summary>Seconds the heading error must persist beyond the deadband
    /// before the allocator engages (the "sustained" gate).</summary>
    [Export] public float BankToTurnSustainSec { get; set; } = 0.4f;
    /// <summary>Yaw rate (deg/s) that engages the allocator IMMEDIATELY (the
    /// "turn started" trigger). A heading change produces adverse yaw that can
    /// invert the aircraft in <0.5 s, so the sustain gate alone reacts too
    /// late; reacting to the rate banks into the turn as it begins. 0 = this
    /// trigger disabled (sustain gate only).</summary>
    [Export] public float BankToTurnRateTriggerDegPerSec { get; set; } = 5f;
    /// <summary>Gain from heading error to BANK demand (deg of bank per deg
    /// of heading error). The bank is capped to BankToTurnMaxBankDeg.</summary>
    [Export] public float BankToTurnGain { get; set; } = 0.5f;
    /// <summary>Cap on the bank the allocator will command (deg). A
    /// coordinated 45° turn at 150 m/s needs ~80°, so the cap must allow it
    /// or the wings can't sustain the turn without sideslip.</summary>
    [Export] public float BankToTurnMaxBankDeg { get; set; } = 85f;
    /// <summary>How much rudder remains for sideslip coordination once bank
    /// owns the turn (0 = rudder fully defers to the bank).</summary>
    [Export] public float RudderCoordinationGain { get; set; } = 0.3f;
    /// <summary>DEBUG: print the allocator's state every step.</summary>
    [Export] public bool DebugBankToTurn { get; set; } = false;

    // ======================================================================
    // Axis allocator — energy awareness
    // ======================================================================
    // The PIDs chase the crosshair regardless of the aircraft's energy state:
    // a pitch demand is chased at full authority even when the wing is near
    // stall (bleeding speed → lifting → mush), and a hard pull at high G eats
    // the stall margin. Energy awareness scales each axis's command by how
    // much MARGIN the aircraft has, so the pilot stops chasing the crosshair
    // into a stall or a G-exit. It sits ABOVE the PIDs (like bank-to-turn):
    // it only scales the demands, never their math.
    //
    // Two margins, each 0..1 (1 = full authority, 0 = fully suppressed):
    //  * G margin: 1 at/below GLimitG, falling to 0 at GLimitG + GLimitBandG.
    //    Suppresses the PITCH command as the aircraft approaches its G limit
    //    (the "don't pull into a stall/G-exit" behavior).
    //  * Speed margin: 1 at/above MinSpeedForAuthority, falling to 0 at
    //    MinSpeedForAuthority - SpeedBandMS. Suppresses the PITCH command at
    //    low speed (where pitch authority collapses and pulling only bleeds
    //    more speed). The ROLL axis is never suppressed by speed (banking is
    //    the low-speed escape).
    [ExportGroup("Axis allocator (energy awareness)")]
    /// <summary>Master switch. Off = legacy full-authority demands.</summary>
    [Export] public bool EnergyAwareEnabled { get; set; } = false;
    /// <summary>G level where pitch authority starts to be suppressed (g).</summary>
    [Export] public float GLimitG { get; set; } = 7f;
    /// <summary>Band of G above GLimitG over which pitch authority falls to
    /// 0 (g). Larger = gentler roll-off.</summary>
    [Export] public float GLimitBandG { get; set; } = 2f;
    /// <summary>Airspeed (m/s) where pitch authority is full. Below this it
    /// falls to 0 over SpeedBandMS.</summary>
    [Export] public float MinSpeedForAuthority { get; set; } = 80f;
    /// <summary>Speed band (m/s) below MinSpeedForAuthority over which pitch
    /// authority falls to 0.</summary>
    [Export] public float SpeedBandMS { get; set; } = 30f;
    /// <summary>DEBUG: print the energy margins every step.</summary>
    [Export] public bool DebugEnergyAware { get; set; } = false;

    // ======================================================================
    // HUD & camera (per-aircraft, editor-tunable)
    // ======================================================================
    [ExportGroup("HUD & camera")]
    [Export] public Texture2D CrosshairTexture { get; set; }
    [Export] public Texture2D HeadingTexture { get; set; }
    [Export] public float CrosshairScale { get; set; } = 1f;
    [Export] public float HeadingScale { get; set; } = 1f;
    [Export] public float PivotUp { get; set; } = 3f;
    [Export] public float PivotBack { get; set; } = 3f;
    [Export] public bool Enabled { get; set; } = true;

    // ======================================================================
    // Live input / telemetry
    // ======================================================================

    public Vector3 DesiredDirection { get; private set; } = Vector3.Right;
    public bool HasDesired { get; private set; }
    public bool Engaged { get; private set; }
    public float LastPitchCmdDeg { get; private set; }
    public float LastRollCmdDeg { get; private set; }
    public float LastYawCmdDeg { get; private set; }
    public float LastLateralErrDeg { get; private set; }

    // Pitch-command logging: set >0 to log every computed pitch command at
    // that Hz (0 = off, the default).
    [Export] public float PitchLogHz { get; set; } = 0f;
    private float _pitchLogAccum;

    // --- Debug telemetry (read by the test drivers / tuner) ---------------
    public float DebugPitchActualDeg { get; private set; }
    public float DebugBankActualDeg { get; private set; }
    public float DebugPitchRateDegPerSec { get; private set; }
    public float DebugBankRateDegPerSec { get; private set; }
    public float DebugYawOffsetDeg { get; private set; }
    public float DebugPitchOffsetDeg { get; private set; }
    public float DebugRollOffsetDeg { get; private set; }
    public float DebugPitchIntegral => _pitchInt;
    public float DebugPitchCmdP, DebugPitchCmdI, DebugPitchCmdD;
    public Vector3 DebugAimWorld { get; private set; } = Vector3.Right;
    public Vector3 DebugUpWorld { get; private set; } = Vector3.Up;

    // ======================================================================
    // Node lifecycle
    // ======================================================================

    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.Pilot;
        EnsureDefaults();
        base._Ready();
    }

    public Node3D? CameraAnchor { get; private set; }

    protected internal override void OnClientReady()
    {
        CameraAnchor = new Node3D { Name = "CameraAnchor" };
        AddChild(CameraAnchor);
        var marker = new MeshInstance3D
        {
            Name = "CockpitMarker",
            Mesh = new SphereMesh { Radius = 0.35f, Height = 0.7f },
            Position = new Vector3(0f, 0.3f, 0f),
        };
        marker.MaterialOverride = CompMat.Translucent(new Color(1f, 0.85f, 0.2f, 0.8f));
        AddChild(marker);
    }

    // ======================================================================
    // Aim input + manual stick override
    // ======================================================================

    public void SetDesiredDirection(Vector3 dirWorld)
    {
        if (dirWorld.LengthSquared() < 1e-8f) return;
        DesiredDirection = dirWorld.Normalized();
        HasDesired = true;
    }

    // ======================================================================
    // Explicit bank-demand override
    // ======================================================================
    // A ⊥nose roll cue is degenerate for the ⊥nose projection the Pilot uses
    // to read the bank demand (the projection collapses as the nose turns
    // toward the cue, and the demand swings wildly — the 89° overshoot).
    // When the input source KNOWS the demanded bank (the tuner's simulated
    // aim frame does), it can feed the demand directly and skip the fragile
    // projection. NaN = no override (the Pilot projects the aim as usual).
    [Export] public float OverrideBankDemandDeg { get; set; } = float.NaN;

    /// <summary>Feed an explicit bank demand (deg) instead of letting the
    /// Pilot derive it from the ⊥nose projection. Pass float.NaN (or call
    /// ClearBankOverride) to restore the projection path.</summary>
    public void SetBankDemand(float deg) => OverrideBankDemandDeg = deg;
    public void ClearBankOverride() => OverrideBankDemandDeg = float.NaN;

    private enum StickAxis { Pitch, Roll, Yaw }
    private bool _stickPitchActive, _stickRollActive, _stickYawActive;
    private float _stickPitch, _stickRoll, _stickYaw;
    public bool StickOverrideActive => _stickPitchActive || _stickRollActive || _stickYawActive;

    public void SetStickOverride(float pitchCmdDeg, float rollCmdDeg, float yawCmdDeg)
    {
        SetStickAxis(StickAxis.Pitch, pitchCmdDeg);
        SetStickAxis(StickAxis.Roll, rollCmdDeg);
        SetStickAxis(StickAxis.Yaw, yawCmdDeg);
        // Reflect the override in the telemetry immediately so the HUD shows
        // the held value; the per-frame value below is the authoritative one.
        LastPitchCmdDeg = _stickPitch;
        LastRollCmdDeg = _stickRoll;
        LastYawCmdDeg = _stickYaw;
    }

    private void SetStickAxis(StickAxis axis, float cmd)
    {
        ref bool active = ref AxisActive(axis);
        ref float stored = ref AxisStored(axis);
        if (!Mathf.IsZeroApprox(cmd))
        {
            if (!active) ResetPidAxis(axis);
            active = true;
            stored = cmd;
        }
        else if (active)
        {
            active = false;
            stored = 0f;
            ResetPidAxis(axis);
        }
    }

    private ref bool AxisActive(StickAxis axis)
    {
        if (axis == StickAxis.Pitch) return ref _stickPitchActive;
        if (axis == StickAxis.Roll) return ref _stickRollActive;
        return ref _stickYawActive;
    }

    private ref float AxisStored(StickAxis axis)
    {
        if (axis == StickAxis.Pitch) return ref _stickPitch;
        if (axis == StickAxis.Roll) return ref _stickRoll;
        return ref _stickYaw;
    }

    public void EndStickOverride()
    {
        if (!_stickPitchActive && !_stickRollActive && !_stickYawActive) return;
        _stickPitchActive = _stickRollActive = _stickYawActive = false;
        _stickPitch = _stickRoll = _stickYaw = 0f;
        ResetPid();
    }

    private void ResetPidAxis(StickAxis axis)
    {
        switch (axis)
        {
            case StickAxis.Pitch: _pitchInt = 0f; _pitchLastCmd = float.NaN; break;
            case StickAxis.Roll: _rollInt = 0f; _rollLastCmd = float.NaN; break;
            case StickAxis.Yaw: _yawInt = 0f; _yawLastCmd = float.NaN; break;
        }
    }

    // ======================================================================
    // Control-law state
    // ======================================================================
    private float _pitchInt, _rollInt, _yawInt;
    private float _pitchLastCmd = float.NaN, _rollLastCmd = float.NaN, _yawLastCmd = float.NaN;
    private double _simTime;
    private bool _fmSynced;

    // Bank-demand degeneracy guard: the held (last valid) demand, frozen while
    // the ⊥nose projection is degenerate so it can't swing wildly past
    // inverted. NaN = never computed.
    private float _heldBankDemand = float.NaN;

    // Axis allocator state: how long the heading error has been sustained
    // beyond the deadband (s), and the bank demand the allocator is currently
    // contributing (deg, signed). See ComputeBankToTurnDemand.
    private float _b2tSustainSec;
    private float _b2tBankDemandDeg;

    public void ResetPidPublic() => ResetPid();

    private void ResetPid()
    {
        _pitchInt = _rollInt = _yawInt = 0f;
        _pitchLastCmd = _rollLastCmd = _yawLastCmd = float.NaN;
        _simTime = 0.0;
        _pitchLogAccum = 0f;
        _heldBankDemand = float.NaN;
        _b2tSustainSec = 0f;
        _b2tBankDemandDeg = 0f;
    }

    public bool ManualMode { get; set; }

    public void ManualStep(float dt)
    {
        SyncFromFlightModel();
        ControlStep(dt);
    }

    public void SyncFromFlightModel()
    {
        if (_fmSynced) return;
        var rig = Host as AirplaneRig;
        var fm = rig?.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;
        _fmSynced = true;
        fm.AdoptTuningInto(this);
    }

    // ======================================================================
    // Control law — three PIDs, one per axis
    // ======================================================================
    private void ControlStep(float delta)
    {
        var rig = Host as AirplaneRig;
        if (rig == null) return;
        var fm = rig.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;

        bool anyStick = _stickPitchActive || _stickRollActive || _stickYawActive;
        if (!Enabled || fm.Grounded)
        {
            if (Engaged) { Engaged = false; ResetPid(); ClearCommands(rig); }
            return;
        }
        if (!HasDesired && !anyStick)
        {
            if (Engaged) { Engaged = false; ResetPid(); ClearCommands(rig); }
            return;
        }
        Engaged = true;

        float dt = Mathf.Clamp(delta, 1e-4f, 0.1f);
        _simTime += dt;
        if (rig.Airfoils.Count == 0) return;

        if (float.IsNaN(_pitchLastCmd)) _pitchLastCmd = 0f;
        if (float.IsNaN(_rollLastCmd)) _rollLastCmd = 0f;
        if (float.IsNaN(_yawLastCmd)) _yawLastCmd = 0f;

        // ==================================================================
        // AXIS PROJECTIONS — each axis projects the crosshair onto a different
        // plane to get its error:
        //   PITCH — ⊥RIGHT wing axis: signed angle from UP to projection.
        //   ROLL  — ⊥NOSE: signed angle from WORLD up to projection.
        //   YAW   — ⊥UP (world): signed angle from FORWARD to projection.
        // ==================================================================
        Vector3 nose = fm.Attitude.X.Normalized();
        Vector3 up = fm.Attitude.Y.Normalized();
        Vector3 right = fm.Attitude.Z.Normalized();
        Vector3 aim = DesiredDirection.Normalized();

        // Angular rates (needed by the axis allocator AND the PIDs).
        Vector3 omega = fm.AngularVelocity;
        float pitchRate = Mathf.RadToDeg(omega.Z);
        float bankRate = Mathf.RadToDeg(omega.X);
        float yawRate = Mathf.RadToDeg(omega.Y);

        float yawOffsetDeg = -SignedProjectionAngle(aim, Vector3.Up, nose, 90f);
        float pitchOffsetDeg = SignedProjectionAngle(aim, right, nose, 90f);

        // --- ROLL: ⊥nose projection, measured against WORLD up --------------
        Vector3 projNose = aim - nose * aim.Dot(nose);
        float projLen = Mathf.Sqrt(projNose.LengthSquared());
        Vector3 projHat = projLen > 1e-8f ? projNose.Normalized() : Vector3.Up;
        // Signed angle from the WORLD up to the projection, about the nose
        // axis. + = proj toward LEFT of the world-up.
        float sinProj = Vector3.Up.Cross(projHat).Dot(nose);
        float cosProj = Vector3.Up.Dot(projHat);
        float liveDemand = Mathf.RadToDeg(Mathf.Atan2(sinProj, cosProj));

        // DEGENERACY GUARD (freeze, not blend-with-refresh): when the nose
        // converges on the aim, the ⊥nose projection shrinks and its angle
        // becomes hypersensitive — tiny nose/aim changes swing the demand
        // wildly (the roll axis chases garbage, ±150° swings). Below kHoldLen
        // the held demand is used AS-IS and NOT refreshed; between kHoldLen
        // and kBlendLen the live demand is blended toward the held value by
        // (1 − t), suppressing the phantom swing and fading out smoothly; at
        // and beyond kBlendLen the live demand is used and the held value is
        // re-anchored for the next degenerate pass. Wrap-safe (the two can sit
        // on opposite sides of ±180°).
        const float kHoldLen = 0.05f, kBlendLen = 0.3f;
        float heldDemand = !float.IsNaN(_heldBankDemand) ? _heldBankDemand : 0f;
        float blendT = Mathf.Clamp((projLen - kHoldLen) / (kBlendLen - kHoldLen), 0f, 1f);
        float diff = Mathf.PosMod(liveDemand - heldDemand + 180f, 360f) - 180f;
        float rollDemandDeg = heldDemand + diff * blendT;
        if (blendT >= 1f) _heldBankDemand = liveDemand; // healthy: re-anchor
        // else: frozen — the held demand stays put through the swing

        // EXPLICIT OVERRIDE: when the input source supplies the bank demand
        // directly (a ⊥nose roll cue is degenerate for the projection above),
        // use it verbatim — no degeneracy guard needed.
        if (!float.IsNaN(OverrideBankDemandDeg))
            rollDemandDeg = OverrideBankDemandDeg;

        // AXIS ALLOCATOR (bank-to-turn): add the allocator's bank demand to
        // the ROLL DEMAND the PID tracks, so the roll axis FLIES the turn
        // instead of the allocator fighting the PID's command afterward. The
        // demand is computed from the coordinated-turn bank formula (see
        // ComputeBankToTurnDemand).
        rollDemandDeg += ComputeBankToTurnDemand(yawOffsetDeg, yawRate, dt);

        // --- Actual attitude + rates ----------------------------------------
        Vector3 eul = fm.Attitude.GetEuler();
        float pitchActual = Mathf.RadToDeg(eul.Z);
        Vector3 worldUpForBank = Vector3.Up - nose * Vector3.Up.Dot(nose);
        float bankActual;
        if (worldUpForBank.LengthSquared() < 1e-8f)
            bankActual = 0f;
        else
        {
            Vector3 worldUpHat = worldUpForBank.Normalized();
            float sinPart = worldUpHat.Cross(up).Dot(nose);
            float cosPart = worldUpHat.Dot(up);
            bankActual = Mathf.RadToDeg(Mathf.Atan2(sinPart, cosPart));
        }
        DebugPitchActualDeg = pitchActual;
        DebugBankActualDeg = bankActual;
        DebugPitchRateDegPerSec = pitchRate;
        DebugBankRateDegPerSec = bankRate;
        DebugAimWorld = aim;
        DebugUpWorld = fm.Attitude.Y;
        DebugRollOffsetDeg = rollDemandDeg;
        DebugYawOffsetDeg = yawOffsetDeg;
        DebugPitchOffsetDeg = pitchOffsetDeg;
        LastLateralErrDeg = yawOffsetDeg;

        float pitchLimit = MaxPitchCommandDeg > 0f ? MaxPitchCommandDeg : MaxCommandDeg;
        float slewStep = EffCmdRate * dt;

        // --- PITCH PID ------------------------------------------------------
        float pitchCmd = PidStep(ref _pitchInt, ref _pitchLastCmd,
            pitchOffsetDeg, pitchRate, dt, PitchKp, PitchKi, PitchKd,
            pitchLimit, slewStep);
        // Rate brake: opposing command while the rate carries the aircraft
        // TOWARD the aim (err·rate > 0 = about to overshoot). The brake is
        // capped at the command limit so it can never dominate the PID.
        if (Mathf.Abs(PitchRateBrake) > 1e-4f && pitchOffsetDeg * pitchRate > 0f)
            pitchCmd = Mathf.Clamp(pitchCmd - Mathf.Sign(pitchRate) * PitchRateBrake * Mathf.Abs(pitchRate),
                -pitchLimit, pitchLimit);
        // AXIS ALLOCATOR (energy awareness): scale the pitch command by how
        // much G and speed margin the aircraft has. Near the G limit or at low
        // speed, pitch authority is suppressed so the pilot stops chasing the
        // crosshair into a stall/G-exit. Roll is never suppressed (banking is
        // the low-speed escape). See ComputeEnergyMargins.
        if (EnergyAwareEnabled)
        {
            float gMargin = ComputeGMargin(fm.LoadFactorGLimiter);
            float speedMargin = ComputeSpeedMargin(fm.Velocity.Length());
            pitchCmd *= Mathf.Min(gMargin, speedMargin);
            if (DebugEnergyAware)
                GD.Print($"[EA] t={_simTime,5:F2} g={fm.LoadFactorGLimiter,4:F1} gMargin={gMargin,4:F2} v={fm.Velocity.Length(),6:F1} vMargin={speedMargin,4:F2} pitchCmd={pitchCmd,6:F1}");
        }

        // --- ROLL PID + FEEDFORWARD -----------------------------------------
        // Pure feedback is painfully slow: the command only grows as the error
        // is chased. The FF commands aileron proportional to the bank ERROR
        // itself (signed toward the error), so the wings slam over immediately;
        // the PID then trims the arrival. The TARGET-RATE LEAD commands
        // aileron proportional to the target's own rate, so the roll command
        // LEADS a moving target instead of lagging it. Both are added BEFORE
        // the rate limiter (the PID's internal rate limiter is a no-op via the
        // dummy-lastCmd pattern) so the total command ramps smoothly instead of
        // snapping 0 ↔ full.
        float rollErr = Mathf.PosMod(rollDemandDeg - bankActual + 180f, 360f) - 180f; // wrap-safe
        // AXIS ALLOCATOR (bank-to-turn): when the allocator is contributing a
        // bank demand, SCALE DOWN the roll feedforward. The FF is proportional
        // to the bank error, so on a large sustained demand it saturates the
        // aileron and the wings roll THROUGH the demanded bank toward inverted
        // (the overshoot that tumbled the coord-turn trial). Scaling it down
        // (not zeroing — the FF is still needed for roll response) lets the
        // roll PID's rate feedback (RollKd) land the wings ON the demand.
        bool b2tActive = BankToTurnEnabled && Mathf.Abs(_b2tBankDemandDeg) > 1e-3f;
        float ffScale = b2tActive ? 0.3f : 1f;
        float rollFf = Mathf.Sign(rollErr) * Mathf.Abs(rollErr) * RollFeedforward * ffScale;
        float dummyRollLast = float.NaN; // PID's internal rate limiter = no-op
        float rollPid = PidStep(ref _rollInt, ref dummyRollLast,
            rollErr, bankRate, dt, RollKp, RollKi, RollKd,
            MaxCommandDeg, 0f);
        float rollTargetCmd = Mathf.Clamp(rollPid + rollFf, -MaxCommandDeg, MaxCommandDeg);
        // Arrival brake: on a BIG demand the FF saturates the aileron and the
        // wings roll through the demanded bank at full rate. Cap the command
        // while the error is still large so the approach is finite and the
        // rate feedback can land the wings ON the demand.
        if (RollArrivalBrakeErrDeg > 1e-4f && Mathf.Abs(rollErr) > RollArrivalBrakeErrDeg && RollArrivalBrakeCmdDeg > 0f)
            rollTargetCmd = Mathf.Sign(rollErr) * Mathf.Min(Mathf.Abs(rollTargetCmd), RollArrivalBrakeCmdDeg);
        // Rate brake (roll): opposing aileron while the bank rate carries the
        // wings TOWARD the demanded bank (about to overshoot).
        if (Mathf.Abs(RollRateBrake) > 1e-4f && rollErr * bankRate > 0f)
            rollTargetCmd = Mathf.Clamp(rollTargetCmd - Mathf.Sign(bankRate) * RollRateBrake * Mathf.Abs(bankRate),
                -MaxCommandDeg, MaxCommandDeg);
        float rollCmd = !float.IsNaN(_rollLastCmd)
            ? Mathf.MoveToward(_rollLastCmd, rollTargetCmd, slewStep)
            : rollTargetCmd;
        _rollLastCmd = rollCmd;

        // --- YAW PID --------------------------------------------------------
        float yawCmd = PidStep(ref _yawInt, ref _yawLastCmd,
            yawOffsetDeg, yawRate, dt, YawKp, YawKi, YawKd,
            MaxCommandDeg, slewStep);
        // Rate brake (yaw): opposing rudder while the yaw rate carries the
        // nose TOWARD the aim (about to overshoot).
        if (Mathf.Abs(YawRateBrake) > 1e-4f && yawOffsetDeg * yawRate > 0f)
            yawCmd = Mathf.Clamp(yawCmd - Mathf.Sign(yawRate) * YawRateBrake * Mathf.Abs(yawRate),
                -MaxCommandDeg, MaxCommandDeg);
        // AXIS ALLOCATOR (bank-to-turn): when the allocator is contributing a
        // bank demand (it added to rollDemandDeg above), the RUDDER defers to
        // the bank — scale the rudder command down so it only trims sideslip
        // instead of fighting the turn (the source of adverse-yaw inversion).
        if (BankToTurnEnabled && Mathf.Abs(_b2tBankDemandDeg) > 1e-3f)
            yawCmd *= RudderCoordinationGain;

        LastPitchCmdDeg = pitchCmd;
        LastRollCmdDeg = rollCmd;
        LastYawCmdDeg = yawCmd;

        // PITCH-CMD LOG: optional (PitchLogHz > 0).
        if (PitchLogHz > 0f)
        {
            _pitchLogAccum += dt;
            float interval = 1f / PitchLogHz;
            if (_pitchLogAccum >= interval)
            {
                _pitchLogAccum = 0f;
                GD.Print($"[PCMD t={_simTime,6:F2}s] applied={LastPitchCmdDeg,7:F2} err={pitchOffsetDeg,6:F1} rate={pitchRate,6:F1} int={_pitchInt,8:F2}");
            }
        }

        RouteCommands(rig);
    }

    private float EffCmdRate => CommandRateDegPerSec * (Aggressiveness <= 0f ? 1e-3f : Aggressiveness);

    // ======================================================================
    // Axis allocator — bank-to-turn
    // ======================================================================
    // Converts a heading change into a BANK demand so the roll axis owns the
    // turn (lift curves the flight path) and the rudder drops to coordination
    // trim. Sits ABOVE the PIDs: it ADDS to the roll DEMAND the PID tracks
    // (never fights the PID's command), so the roll axis flies the turn.
    //
    // WHY RATE-BASED: a heading error alone produces a bank that is too small
    // and too late — measured, a 45° step at 150 m/s tumbled the aircraft
    // (adverse yaw → inversion) before an error-based bank could react. The
    // coordinated-turn bank is set by the TURN RATE the aircraft is achieving:
    //   bank = atan(V · yawRate / g)
    // which is exactly the bank that sustains that rate without sideslip. The
    // allocator banks proportional to the YAW RATE (with the heading error as
    // a feed-forward floor), so the wings roll INTO the turn early enough to
    // prevent the inversion instead of chasing it.
    // Engage gate: sustained error OR turn-start rate (either trips it), so
    // transients and deliberate roll cues never trip it but a real turn does.
    // ======================================================================
    private float ComputeBankToTurnDemand(float yawOffsetDeg, float yawRateDegPerSec, float dt)
    {
        if (!BankToTurnEnabled)
        {
            _b2tSustainSec = 0f;
            _b2tBankDemandDeg = 0f;
            return 0f;
        }

        // Engage gate. TWO triggers, either suffices:
        //  * SUSTAINED error: |heading error| > deadband held for SustainSec
        //    (the classic gate — ignores transients and deliberate roll cues).
        //  * TURN START: |yaw rate| > a threshold RIGHT NOW. A heading change
        //    produces adverse yaw that can invert the aircraft in <0.5 s — a
        //    pure sustain gate reacts too late. Reacting to the rate banks
        //    INTO the turn the instant it begins, which is the whole point of
        //    bank-to-turn.
        bool beyondDeadband = Mathf.Abs(yawOffsetDeg) > BankToTurnDeadbandDeg;
        _b2tSustainSec = beyondDeadband ? _b2tSustainSec + dt : 0f;
        bool sustained = _b2tSustainSec >= BankToTurnSustainSec;
        bool turnStarted = Mathf.Abs(yawRateDegPerSec) > BankToTurnRateTriggerDegPerSec;
        bool engaged = sustained || turnStarted;

        if (!engaged)
        {
            _b2tBankDemandDeg = 0f;
            return 0f;
        }

        // --- Coordinated-turn bank from the turn RATE ----------------------
        // bank = atan(V · yawRate / g). The yaw rate is the aircraft's own
        // achieved rate (deg/s → rad/s), V is the true airspeed, g = 9.81.
        // This is the bank that SUSTAINS the current turn without sideslip —
        // the wings roll into exactly the attitude the turn needs.
        var fm = (Host as AirplaneRig)?.GetNodeOrNull<FlightModel>("FlightModel");
        float speed = fm != null ? fm.Velocity.Length() : 200f;
        float yawRateRad = Mathf.DegToRad(yawRateDegPerSec);
        float coordinatedBankDeg = Mathf.RadToDeg(Mathf.Atan2(speed * yawRateRad, 9.81f));

        // Blend the coordinated bank with a heading-error feed-forward floor
        // (so the allocator still acts on a sustained error even when the rate
        // is momentarily small), capped to the configured maximum.
        float errorFloor = BankToTurnGain * yawOffsetDeg;
        float targetBank = Mathf.Clamp(
            Mathf.Abs(coordinatedBankDeg) > Mathf.Abs(errorFloor) ? coordinatedBankDeg : errorFloor,
            -BankToTurnMaxBankDeg, BankToTurnMaxBankDeg);

        // Smooth the demand toward the target so the bank ramps in instead of
        // snapping (the allocator should feel like a pilot easing into a turn).
        // The rate must be FAST enough to keep up with the turn: a coordinated
        // 45° turn at 150 m/s needs ~80° of bank, and a slow ramp lets adverse
        // yaw invert the aircraft before the bank arrives.
        float rampRate = 300f; // deg/s of bank demand
        _b2tBankDemandDeg = Mathf.MoveToward(_b2tBankDemandDeg, targetBank, rampRate * dt);

        if (DebugBankToTurn)
            GD.Print($"[B2T] t={_simTime,5:F2} err={yawOffsetDeg,6:F1} rate={yawRateDegPerSec,6:F1} coordBank={coordinatedBankDeg,6:F1} bankDemand={_b2tBankDemandDeg,6:F1} bankActual={DebugBankActualDeg,6:F1}");

        return _b2tBankDemandDeg;
    }

    // ======================================================================
    // Axis allocator — energy awareness (margin computation)
    // ======================================================================
    // Each margin is 0..1: 1 = full authority, 0 = fully suppressed. The
    // pitch command is scaled by min(gMargin, speedMargin), so whichever
    // constraint is tighter wins.
    // ======================================================================

    /// <summary>G margin: 1 at/below GLimitG, falling linearly to 0 at
    /// GLimitG + GLimitBandG. Suppresses pitch as the aircraft approaches its
    /// G limit (the "don't pull into a stall/G-exit" behavior).</summary>
    private float ComputeGMargin(float loadFactorG)
    {
        if (GLimitBandG <= 1e-4f) return loadFactorG <= GLimitG ? 1f : 0f;
        float over = loadFactorG - GLimitG;
        return Mathf.Clamp(1f - over / GLimitBandG, 0f, 1f);
    }

    /// <summary>Speed margin: 1 at/above MinSpeedForAuthority, falling
    /// linearly to 0 at MinSpeedForAuthority - SpeedBandMS. Suppresses pitch
    /// at low speed (where pitch authority collapses and pulling only bleeds
    /// more speed). Roll is never suppressed by speed.</summary>
    private float ComputeSpeedMargin(float speedMS)
    {
        if (SpeedBandMS <= 1e-4f) return speedMS >= MinSpeedForAuthority ? 1f : 0f;
        float under = MinSpeedForAuthority - speedMS;
        return Mathf.Clamp(1f - under / SpeedBandMS, 0f, 1f);
    }

    /// <summary>Project aim onto the plane normal to axisRef; return the signed
    /// angle (deg) from bodyRef to the projection, about axisRef.</summary>
    private static float SignedProjectionAngle(Vector3 aim, Vector3 axisRef, Vector3 bodyRef, float maxDeg)
    {
        Vector3 inPlane = aim - axisRef * aim.Dot(axisRef);
        if (inPlane.LengthSquared() < 1e-8f) return 0f;
        Vector3 refPlane = bodyRef - axisRef * bodyRef.Dot(axisRef);
        if (refPlane.LengthSquared() < 1e-8f) return 0f;
        float sinPart = refPlane.Cross(inPlane).Dot(axisRef);
        float cosPart = refPlane.Dot(inPlane);
        float deg = Mathf.RadToDeg(Mathf.Atan2(sinPart, cosPart));
        // Clamp, never mirror: an error beyond maxDeg (e.g. aim >90° off the
        // nose) must keep its SIGN — mirroring it here would steer the WRONG
        // way (aim directly behind → mirrored to 0° → pilot disengages).
        return Mathf.Clamp(deg, -maxDeg, maxDeg);
    }

    /// <summary>One PID step: clamped integral (anti-windup) + damping on the
    /// live rate + rate-limited output. The integral only integrates while it
    /// isn't saturated (or while the error is relieving it), and is clamped so
    /// a sustained error can't wind it up beyond what the output limit can
    /// deliver. The rate limit turns every command change into a ramp.</summary>
    private static float PidStep(ref float integral, ref float lastCmd,
        float errDeg, float rateDegPerSec, float dt, float kp, float ki, float kd,
        float maxOut, float rateLimitStep)
    {
        float rawOut = kp * errDeg + ki * integral - kd * rateDegPerSec;
        bool saturated = rawOut > maxOut || rawOut < -maxOut;
        bool wouldRelieve = errDeg * Mathf.Sign(rawOut) < 0f;
        if (!saturated || wouldRelieve)
            integral += errDeg * dt;

        // Anti-windup back-off: bleed the integral when its contribution
        // exceeds 80% of the limit and the error isn't relieving it.
        float intLimit = ki > 1e-3f ? maxOut / ki : maxOut;
        float intContribution = ki * integral;
        float backoffBand = 0.8f * maxOut;
        if (Mathf.Abs(intContribution) > backoffBand && !wouldRelieve)
        {
            float excess = Mathf.Abs(intContribution) - backoffBand;
            float bleed = Mathf.Sign(intContribution) * excess * 4f * dt;
            integral -= bleed / Mathf.Max(ki, 1e-3f);
        }
        integral = Mathf.Clamp(integral, -intLimit, intLimit);

        float outDeg = kp * errDeg + ki * integral - kd * rateDegPerSec;
        outDeg = Mathf.Clamp(outDeg, -maxOut, maxOut);

        if (rateLimitStep > 0f && !float.IsNaN(lastCmd))
            outDeg = Mathf.MoveToward(lastCmd, outDeg, rateLimitStep);
        lastCmd = outDeg;
        return outDeg;
    }

    // ======================================================================
    // Command routing → control surfaces
    // ======================================================================
    private void RouteCommands(AirplaneRig rig)
    {
        float pitchCmd = _stickPitchActive ? _stickPitch : LastPitchCmdDeg;
        float rollCmd = _stickRollActive ? _stickRoll : LastRollCmdDeg;
        float yawCmd = _stickYawActive ? _stickYaw : LastYawCmdDeg;

        foreach (var airfoil in rig.Airfoils)
        {
            var surfaces = airfoil.Surfaces;
            if (surfaces == null) continue;
            float latSign = airfoil.AileronLateralSign();
            for (int i = 0; i < surfaces.Length; i++)
            {
                var s = surfaces[i];
                if (s == null || s.Kind == ControlSurfaceKind.None) continue;
                float cmd = 0f;
                switch (s.PilotAxis)
                {
                    case ControlAxis.Pitch:
                        cmd = pitchCmd * s.EffectSign;
                        break;
                    case ControlAxis.Roll:
                        float rollSign = s.AileronSignOverride != 0f
                            ? Mathf.Sign(s.AileronSignOverride)
                            : latSign;
                        cmd = rollCmd * rollSign * s.EffectSign;
                        break;
                    case ControlAxis.Yaw:
                        cmd = yawCmd * s.EffectSign;
                        break;
                    default:
                        continue;
                }
                airfoil.SetSurfaceTarget(i, cmd);
            }
        }
    }

    private static void ClearCommands(AirplaneRig rig)
    {
        foreach (var airfoil in rig.Airfoils)
        {
            var surfaces = airfoil.Surfaces;
            if (surfaces == null) continue;
            for (int i = 0; i < surfaces.Length; i++)
                if (surfaces[i] != null && surfaces[i].PilotAxis != ControlAxis.None)
                    airfoil.SetSurfaceTarget(i, 0f);
        }
    }

    public override void _Process(double delta)
    {
        if (Vehicles.IsServer) return;
        if (ManualMode) return;
        SyncFromFlightModel();
        var rig = Host as AirplaneRig;
        if (rig == null) return;
        var fm = rig.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;
        ControlStep((float)delta);
    }
}
