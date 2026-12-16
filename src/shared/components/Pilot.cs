using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The cockpit / pilot. Drop ONE per aircraft, position it at the pilot's seat
/// (the camera anchor). Set <see cref="VehicleComponent.Stats"/> (Crew,
/// ControlAuthority). The rig marks the vehicle as piloted and records crew +
/// control responsiveness.
///
/// This node is also the natural CAMERA ANCHOR: the third-person camera (or a
/// future cockpit camera) can be parented to <see cref="CameraAnchor"/> or target
/// its global position. On the client it draws a small cockpit marker.
///
/// FLIGHT CONTROL — THREE INDEPENDENT AXES, ONE LAW EACH:
///   The pilot chases <see cref="DesiredDirection"/> — the direction the player's
///   crosshair points (the client pushes the camera look direction here each
///   frame). Each axis is its OWN subsystem with its own PID (Kp/Ki/Kd) and its
///   own projection of the crosshair vector:
///     * PITCH — the crosshair projected onto the plane ⊥ the RIGHT wing axis:
///       the signed angle between the aircraft's UP and the projection, about
///       the right axis, is the elevation error the elevator PID chases.
///     * ROLL  — the crosshair projected onto the plane ⊥ the NOSE: the signed
///       angle between the aircraft's UP and the projection, about the nose, is
///       the bank target the aileron PID chases.
///     * YAW   — the crosshair projected onto the plane ⊥ UP: the signed angle
///       between the aircraft's HEADING (forward) and the projection, about the
///       up axis, is the heading error the rudder PID chases.
///   The cone GATE picks the sequencing: while the crosshair sits INSIDE a small
///   cone ahead of the nose the aircraft FINISHES the aim with pitch + yaw
///   (wings held level); OUTSIDE the cone it FIRST rolls to the bank angle that
///   turns the nose onto the aim, THEN pitches.
///
/// The commands are routed to every <see cref="AirfoilControlSurface"/> mapped
/// to <c>ControlAxis.Pitch</c> / <c>ControlAxis.Roll</c> / <c>ControlAxis.Yaw</c>
/// (via each surface's <c>EffectSign</c> + the aileron wing-side sign). The
/// actual surfaces move toward the command at their servo rate — the Pilot only
/// sets targets, the airfoils actuate.
///
/// The controller disengages on the ground and below ~3 m/s (nothing to steer
/// with); integrators reset on disengage to avoid a kick on re-engage.
/// </summary>
[GlobalClass]
public partial class Pilot : VehicleComponent
{
    // ======================================================================
    // The three axes: one PID each. These are the ONLY tuning surface.
    // ======================================================================

    [ExportGroup("Pitch PID (deg elevator / deg error, Kd per deg/s rate)")]
    /// <summary>Pitch proportional gain (deg of elevator per deg of elevation error).</summary>
    [Export] public float PitchKp { get; set; } = 0.6f;
    /// <summary>Pitch integral gain — winds up to the steady elevator trim that
    /// holds the attitude (anti-windup handled by the rate-damped PI).</summary>
    [Export] public float PitchKi { get; set; } = 0.15f;
    /// <summary>Pitch derivative gain — acts on the LIVE pitch rate (no noisy
    /// error differentiation), damping the pitch double-integrator.</summary>
    [Export] public float PitchKd { get; set; } = 0.2f;

    /// <summary>Approach prediction: when the nose is CLOSING on the aim fast
    /// (rate in the aim direction) AND the remaining error is small, the PID
    /// eases the command EARLY — before the error reaches zero — because the
    /// aircraft's momentum will carry the nose past the crosshair otherwise.
    /// Ease factor = 1 − clamp((rate − threshold) / span, min, 1) applied to
    /// the command whenever the error is inside the prediction band. 0 = off.
    /// NOTE: this ease is a MULTIPLICATIVE rate feedback — it rings during the
    /// pull (ease in → pull drops → rate falls → ease out → pull climbs = a
    /// limit cycle), the measured "pitch oscillation during the pull/approach".
    /// The pitch PID's own D term (PitchKd) already damps the rate LINEARLY
    /// without ringing, so the default is 0 (off); the multiplicative ease is
    /// kept only as an opt-in for airframes without rate feedback.
    /// </summary>
    [Export] public float PitchApproachRateThreshold { get; set; } = 0f;
    /// <summary>Pitch BRAKING (deg of elevator per deg/s of closing rate): when
    /// the nose is closing on the aim fast enough that momentum would carry it
    /// PAST the crosshair, an additive counter proportional to the closing rate
    /// is subtracted from the command — the pilot stops pitching BEFORE the
    /// error reaches zero. Unlike the old multiplicative approach ease (a plant
    /// feedback loop that rang), this is ADDITIVE and LINEAR: it can't ring.
    /// It only acts when the nose is genuinely overshooting (the predicted stop
    /// distance exceeds the remaining error), so it never fights a steady pull.
    /// 0 = off.</summary>
    [Export] public float PitchBrakePerRate { get; set; } = 1.0f;
    /// <summary>Arrival coast: when the nose is CLOSING on the aim fast enough
    /// that it will reach the crosshair within this lookahead time, the pitch
    /// command is CANCELLED (coast) — the pilot stops pitching IN TIME so the
    /// momentum carries the nose onto the crosshair with nothing left over.
    /// This is the "stop pitching in time" authority: the brake alone can only
    /// bleed a fraction of the command (the integral keeps pulling), leaving
    /// residual pull at the aim = overshoot. Cancellation is exact: nothing is
    /// left to carry past. It fires only on a predictable arrival (rate
    /// sufficient to cover the remaining error), never during a steady pull.
    /// 0 = off.</summary>
    [Export] public float PitchArrivalLookaheadSec { get; set; } = 0.5f;
    /// <summary>Pitch-rate (deg/s) above which braking begins: the closing rate
    /// that would carry the nose past the crosshair. Below this, no brake.
    /// Lower = brake kicks in earlier (stops faster at the crosshair).</summary>
    [Export] public float PitchBrakeRateThreshold { get; set; } = 3f;
    /// <summary>Proximity brake: when the error is inside this band AND the
    /// nose is still moving toward the aim, an additive counter proportional
    /// to the CLOSING RATE is subtracted from the command — the pilot stops
    /// pitching EARLY so the nose settles at the crosshair instead of drifting
    /// in. Linear (can't ring); only fights motion that would overshoot, never
    /// a steady pull. 0 = off.</summary>
    [Export] public float PitchProximityBrakeBandDeg { get; set; } = 8f;
    /// <summary>Error band (deg) inside which approach easing is active: the
    /// nose is "close enough" that momentum would overshoot.</summary>
    [Export] public float PitchApproachBandDeg { get; set; } = 20f;
    /// <summary>Rate span (deg/s) over which the ease factor ramps 1 → min.
    /// </summary>
    [Export] public float PitchApproachEaseSpan { get; set; } = 30f;
    /// <summary>Minimum ease factor: the command never falls below this
    /// fraction of the PID output while approach easing is active.</summary>
    [Export] public float PitchApproachEaseMin { get; set; } = 0.35f;

    /// <summary>Cone-entry pitch-rate cancellation: when the cone gate flips
    /// from ROLL mode to YAW mode (the nose has entered the cone and the wings
    /// are about to go level), any live pitch rate is a stored-up climb the
    /// aircraft keeps carrying — so the pilot FIRST counters it (elevator
    /// deflected against the rate, sized to bleed it off over the cancellation
    /// time) before the wings-level pitch law takes over. 0 = off.</summary>
    [Export] public bool CancelPitchRateOnConeEntry { get; set; } = true;
    /// <summary>Time (s) over which the pitch rate is bled off once the cone is
    /// entered: the counter command equals rate / time, so a 20°/s climb is
    /// fully cancelled in ~1 s of continuous counter-deflection.</summary>
    [Export] public float ConeEntryCancelSec { get; set; } = 1f;
    /// <summary>Minimum counter magnitude (deg of elevator): even a modest
    /// rate gets a FIRM counter — a 5°/s climb over 1 s only asks for 5°, but a
    /// firmer push cancels the climb more decisively and keeps the nose from
    /// creeping past the crosshair. The counter never falls below this while
    /// active. 0 = no floor (pure rate/time).</summary>
    [Export] public float ConeEntryCancelMinDeg { get; set; } = 6f;
    /// <summary>G-LOAD LIMIT (g). The ceiling on the load factor the pitch axis
    /// will command: as the measured G approaches the limit, the pitch authority
    /// tapers linearly to zero, so the aircraft can never be pulled past this G
    /// by the pilot's demand (a real 9g airframe limit). 0 = no limit (legacy).
    /// Default 9.</summary>
    [Export] public float MaxLoadFactorG { get; set; } = 9f;

    /// <summary>Floor of the G-ceiling command taper (fraction of full
    /// authority). At G ≥ <see cref="MaxLoadFactorG"/> the elevator command
    /// holds at this fraction of the live PID output instead of collapsing to
    /// zero — a zeroed command drops the nose (error grows, full pull returns,
    /// the relaxation cycle reborn). 0.4 = hold 40% of the achieved pull at
    /// the ceiling. 1 = no ceiling scaling at all (legacy behavior).</summary>
    [Export] public float CeilingHoldAuth { get; set; } = 0.4f;

    /// <summary>G-band width (g) — legacy (unused by the current integral-
    /// steering limiter). Kept for inspector compatibility.</summary>
    [Export] public float GLimitBandG { get; set; } = 3f;

    /// <summary>G-limit bleed rate (deg of elevator per second): once the
    /// measured G reaches <see cref="MaxLoadFactorG"/>, the pitch integral is
    /// bled back at this rate (opposing the pull), so the elevator angle holds
    /// / eases off instead of adding further pull. The command is NEVER
    /// switched or cut — it glides, because only the integral moves. 0 = no
    /// bleed (the ceiling is then enforced only by the command clamp).</summary>
    [Export] public float GLimitBleedDegPerSec { get; set; } = 0f;

    [ExportGroup("Roll PID (deg aileron / deg error, Kd per deg/s rate)")]
    /// <summary>Roll proportional gain (deg of aileron per deg of bank error).</summary>
    [Export] public float RollKp { get; set; } = 0.6f;
    /// <summary>Roll integral gain (deg of aileron per deg·s of bank error).</summary>
    [Export] public float RollKi { get; set; } = 0.15f;
    /// <summary>Roll derivative gain — damps the live bank rate.</summary>
    [Export] public float RollKd { get; set; } = 0.5f;

    /// <summary>Roll FEEDFORWARD (deg of aileron per deg of demanded bank):
    /// commands aileron proportional to the bank DEMAND itself, so the wings
    /// slam over immediately instead of crawling under the slow P term alone.
    /// Capped by the remaining bank error (≤ 2× the P term) so it never fights
    /// the feedback near the target. 0 = pure feedback (old behavior).</summary>
    [Export] public float RollFeedforwardDegPerErr { get; set; } = 0.3f;

    /// <summary>Roll TARGET-RATE FEEDFORWARD (deg of aileron per deg/s of bank
    /// target motion): while the nose pitches, the ⊥nose projection of a fixed
    /// crosshair SWEEPS — the bank target moves at a rate, and a pure-feedback
    /// roll axis always LAGS a moving target (the "roll is slightly underneath"
    /// sag during a bank+pitch turn). This term commands aileron proportional
    /// to the target's own rate, so the roll command LEADS the target instead
    /// of chasing it. It is a LEAD, not a stiffness: it adds no P-loop gain, so
    /// it can't ring the way a constant hold term did. 0 = off.</summary>
    [Export] public float RollTargetRateFf { get; set; } = 0.25f;

    [ExportGroup("Yaw PID (deg rudder / deg error, Kd per deg/s rate)")]
    /// <summary>Yaw proportional gain (deg of rudder per deg of heading error).</summary>
    [Export] public float YawKp { get; set; } = 0.6f;
    /// <summary>Yaw integral gain — trims out the fin's steady weathercock offset.</summary>
    [Export] public float YawKi { get; set; } = 0.5f;
    /// <summary>Yaw derivative gain — damps the live yaw rate.</summary>
    [Export] public float YawKd { get; set; } = 0.3f;

    /// <summary>Minimum yaw authority (0–1) DURING a banked turn: past the bank
    /// gate the rudder is normally cut to 0 (the heading changes via lift
    /// vectoring), which leaves the residual lateral error un-trimmed — the
    /// pilot "undershoots the target" in a bank+pitch turn because no rudder is
    /// applied to close it. This floors the authority at a small value so the
    /// rudder keeps a TRIM contribution through the turn. The rate feedback
    /// (yawRate * yawAuth) still scales with it, so the anti-wobble mechanism
    /// is preserved — the floor only adds trim, not stiffness. 0 = legacy hard
    /// cut (no yaw in banked turns).</summary>
    [Export] public float YawBankTurnMinAuth { get; set; } = 0.5f;

    /// <summary>Gain-scheduling reference speed (m/s): the speed the yaw gains
    /// were tuned at. The gains are scaled by (vRef/v)² so the LOOP gain stays
    /// constant across the speed envelope — otherwise the aero moment (~v²)
    /// over-gains the loop at high speed and the yaw axis limit-cycles
    /// (measured: stable at 200 m/s, ±40°/s ring at 300 m/s). 0 = off.</summary>
    [Export] public float YawGainScheduleRefSpeed { get; set; } = 200f;
    /// <summary>Clamp on the (vRef/v)² schedule factor — prevents the low-speed
    /// end from multiplying the gains into instability.</summary>
    [Export] public float YawGainScheduleMin { get; set; } = 0.5f;
    [Export] public float YawGainScheduleMax { get; set; } = 2.0f;

    /// <summary>How much of the schedule factor the INTEGRAL ignores (0–1).
    /// The P and D terms MUST scale with (vRef/v)² or the loop over-gains at
    /// speed and limit-cycles. But the integral is the only term that removes
    /// the STEADY-STATE heading error (the fin's weathercock moment), and
    /// scaling it down starves the trim: at 300 m/s the scaled Ki left a
    /// stubborn few degrees of offset ("doesn't yaw hard enough to reach the
    /// target"). This lets the integral keep more authority while P/D stay
    /// scheduled. 0 = integral scales like P/D (the oscillation returns);
    /// 1 = integral fully unscheduled (maximum trim authority).</summary>
    [Export] public float YawIntegralScheduleKeep { get; set; } = 1f;

    // ======================================================================
    // Cone gate — which axis is prioritized from where the crosshair sits.
    // ======================================================================
    [ExportGroup("Cone gate")]
    /// <summary>The radius (deg) of the small cone ahead of the nose: while the
    /// angle between the nose and the crosshair stays inside it, the pilot
    /// FINISHES the aim with pitch + yaw only (wings held level). Outside it,
    /// the pilot FIRST rolls to the bank angle that turns the nose onto the aim,
    /// THEN pitches. This is the only geometric setting — everything else is
    /// the nine PID gains above.</summary>
    [Export] public float AimOnRangeDeg { get; set; } = 5f;

    /// <summary>Speed-scheduled cone: the radius shrinks as speed rises, so at
    /// high speed a smaller lateral error hands the turn to the ROLL axis
    /// (lift vectoring) instead of the weak high-speed rudder. Rationale: the
    /// rudder's turning authority falls off with speed while a banked turn's
    /// stays strong, so the cone should narrow with speed. The effective radius
    /// is AimOnRangeDeg × scheduleFactor(v), where scheduleFactor =
    /// (ConeScheduleRefSpeed / v)² clamped to [ConeScheduleMin, ConeScheduleMax].
    /// 0 = off (cone stays at AimOnRangeDeg).</summary>
    [Export] public float ConeScheduleRefSpeed { get; set; } = 200f;
    /// <summary>Clamp on the cone's schedule factor: min stops the cone from
    /// collapsing to zero at very high speed, max stops it growing past the
    /// base radius at very low speed.</summary>
    [Export] public float ConeScheduleMin { get; set; } = 0.2f;
    [Export] public float ConeScheduleMax { get; set; } = 1.0f;

    /// <summary>Hysteresis band (deg) around the cone radius: the gate flips to
    /// ROLL mode only past (cone + hyst/2) and back to YAW mode only below
    /// (cone − hyst/2), so an aim hovering at the cone edge can't chatter the
    /// gate (each flip reverses the bank target and the ailerons slam).</summary>
    /// <summary>Bank (deg) at which the YAW axis begins to fade out: past this
    /// bank the ⊥UP heading projection degenerates (the aircraft's UP is nearly
    /// horizontal, so the ⊥UP plane is nearly vertical and the heading
    /// projection saturates), and the yaw axis reads a bogus heading error that
    /// fights the roll axis (bank oscillation). Past the cutoff the heading
    /// changes via LIFT VECTORING (bank → turn), not rudder.</summary>
    [Export] public float YawBankCutoffDeg { get; set; } = 15f;

    /// <summary>Speed-scheduled bank gate: at high speed the rudder's turning
    /// authority falls off, so the cutoff bank is LOWERED with speed — the yaw
    /// axis hands the turn to the roll axis (lift vectoring) earlier, exactly
    /// when the rudder becomes the wrong tool. Effective cutoff =
    /// YawBankCutoffDeg × scheduleFactor(v), factor = (ref/v)² clamped to
    /// [Min, Max]. At 300 m/s with ref=200 the cutoff drops to ~6.6°, so a
    /// bank past that already fades the rudder. 0 = off (fixed cutoff).</summary>
    [Export] public float YawBankGateScheduleRefSpeed { get; set; } = 200f;
    [Export] public float YawBankGateScheduleMin { get; set; } = 0.3f;
    [Export] public float YawBankGateScheduleMax { get; set; } = 1.0f;

    /// <summary>Bank (deg) over which the yaw authority fades from 1 to 0
    /// (between YawBankCutoffDeg and YawBankCutoffDeg + this).</summary>
    [Export] public float YawBankFadeDeg { get; set; } = 15f;

    /// <summary>Hysteresis band (deg) around the cone radius. The gate flips to
    /// ROLL mode past (cone + hyst) and back to YAW mode only below
    /// (cone − hyst) — a WIDE band is essential: during a turn the lateral
    /// error swings through tens of degrees (the aim is fixed in world space
    /// while the aircraft rotates through it), and a narrow band lets the gate
    /// re-trigger every swing — each flip slams the pitch command between 0
    /// (gated) and full (released), the "elevator resetting over and over."
    /// 30° spans the whole swing of a hard turn.</summary>
    [Export] public float TurnModeHysteresisDeg { get; set; } = 30f;

    /// <summary>Roll-completion tolerance (deg): while the bank error is at or
    /// above this, the aircraft ONLY rolls — the pitch command is held at zero
    /// (the nose stays on its old heading). As the bank closes to within this
    /// band, pitch authority ramps linearly back in, so the pitch happens AFTER
    /// (and smoothly through) the roll instead of simultaneously.</summary>
    [Export] public float RollGateToleranceDeg { get; set; } = 5f;

    /// <summary>Bank-latch re-arm band (deg): once the bank has reached its
    /// demanded target, the target is LATCHED (the roll axis HOLDS that bank
    /// while the pitch axis works — no drift). The latch re-arms only when the
    /// aim demands a bank more than this many degrees away from the latched
    /// value, so a deliberate re-aim re-targets the bank but pitch coupling /
    /// G-limiter cuts can't drag it.</summary>
    [Export] public float BankLatchReArmDeg { get; set; } = 10f;

    // ======================================================================
    // Command limits (shared by all three axes)
    // ======================================================================
    [ExportGroup("Command limits")]
    /// <summary>Hard clamp on each axis's surface command (deg).</summary>
    [Export] public float MaxCommandDeg { get; set; } = 25f;

    /// <summary>Pitch-axis command ceiling (deg of elevator): a SEPARATE, lower
    /// clamp on the elevator than the shared MaxCommandDeg. With a large aim
    /// error the P term alone can command tens of degrees of elevator — an
    /// instant 15g pull. Capping the pitch command here bounds the hardest pull
    /// the pilot will ever command, whatever the error size. 0 = use
    /// MaxCommandDeg (no separate cap).</summary>
    [Export] public float MaxPitchCommandDeg { get; set; } = 0f;

    /// <summary>Max commanded bank (deg) — the ceiling on the roll axis's bank
    /// target. Default 90: the bank demand (the nose↔aim angle) is already
    /// bounded by geometry, so the cap only matters for deliberate tuning. Set
    /// lower (e.g. 60) to limit how steeply the aircraft rolls onto an aim.</summary>
    [Export] public float MaxBankDeg { get; set; } = 180f;

    // ======================================================================
    // HUD & camera (per-aircraft, editor-tunable) — read by the client's HUD
    // and camera each frame; NOT part of the control law.
    // ======================================================================
    [ExportGroup("HUD & camera")]
    /// <summary>The crosshair sprite's TEXTURE, assignable in the editor from the
    /// Pilot's inspector (per-aircraft HUD art). Empty = the built-in asset at
    /// res://assets/hud/crosshair.png.</summary>
    [Export] public Texture2D CrosshairTexture { get; set; }
    /// <summary>The heading-indicator sprite's TEXTURE, assignable in the editor.
    /// Empty = res://assets/hud/heading.png.</summary>
    [Export] public Texture2D HeadingTexture { get; set; }
    /// <summary>Scale multiplier on the crosshair sprite (1 = native texture size).</summary>
    [Export] public float CrosshairScale { get; set; } = 1f;
    /// <summary>Scale multiplier on the heading-indicator sprite.</summary>
    [Export] public float HeadingScale { get; set; } = 1f;
    /// <summary>How far ABOVE the plane the camera's orbit pivot sits (m). Read
    /// by CameraRig.</summary>
    [Export] public float PivotUp { get; set; } = 3f;
    /// <summary>How far BEHIND the plane the camera's orbit pivot sits (m). Read
    /// by CameraRig.</summary>
    [Export] public float PivotBack { get; set; } = 3f;

    /// <summary>Master switch for the autopilot (the client also disables it when
    /// not in game).</summary>
    [Export] public bool Enabled { get; set; } = true;

    // ======================================================================
    // Live input / telemetry
    // ======================================================================

    /// <summary>The world direction the aircraft should fly (unit vector; any
    /// magnitude is normalized). Set by the client from the mouse aim, or by
    /// tests.</summary>
    public Vector3 DesiredDirection { get; private set; } = Vector3.Right;

    /// <summary>True once a desired direction has been supplied this session.</summary>
    public bool HasDesired { get; private set; }

    /// <summary>True while the controller is actively driving surfaces.</summary>
    public bool Engaged { get; private set; }

    /// <summary>Last commanded pitch deflection (deg, for the HUD).</summary>
    public float LastPitchCmdDeg { get; private set; }
    /// <summary>Last commanded roll (aileron) deflection (deg, for the HUD).</summary>
    public float LastRollCmdDeg { get; private set; }
    /// <summary>Last commanded yaw (rudder) deflection (deg, for the HUD).</summary>
    public float LastYawCmdDeg { get; private set; }

    /// <summary>The lateral (heading) aim error the bank/yaw comparison reads
    /// (deg, + = aim left). For the HUD / telemetry.</summary>
    public float LastLateralErrDeg { get; private set; }

    /// <summary>True while the pilot is in pitch+ROLL mode (the crosshair is
    /// outside the turn-mode cone). For the HUD / telemetry.</summary>
    public bool TurnModeUsingRoll { get; private set; }

    // --- Debug telemetry (live loop internals; read by the test drivers/HUD) --
    /// <summary>The bank target the roll axis is chasing (deg).</summary>
    public float DebugBankTargetDeg { get; private set; }
    /// <summary>Alias of <see cref="DebugBankTargetDeg"/> (the roll-axis bank
    /// target) — both names are used by the test drivers / HUD.</summary>
    public float DebugRollTargetDeg => DebugBankTargetDeg;
    /// <summary>The actual bank (deg, + = left wing down).</summary>
    public float DebugBankActualDeg { get; private set; }
    /// <summary>The actual pitch attitude (deg, + = nose up).</summary>
    public float DebugPitchActualDeg { get; private set; }
    /// <summary>The turn-mode gate weight (0 = pitch+yaw, 1 = roll first).</summary>
    public float DebugTurnModeWeight { get; private set; }
    /// <summary>The pitch rate the Kd term is damping (deg/s).</summary>
    public float DebugPitchRateDegPerSec { get; private set; }
    /// <summary>The bank rate (deg/s).</summary>
    public float DebugBankRateDegPerSec { get; private set; }

    /// <summary>Debug: the per-axis angular errors measured by the projections:
    /// roll = signed angle of the ⊥nose projection from UP about the nose;
    /// yaw = signed angle of the ⊥up projection from FORWARD about UP;
    /// pitch = signed angle of the ⊥right projection from UP about RIGHT.</summary>
    public float DebugRollOffsetDeg { get; private set; }
    public float DebugYawOffsetDeg { get; private set; }
    public float DebugPitchOffsetDeg { get; private set; }
    /// <summary>Debug: live pitch integral state (deg·s) — shows whether the
    /// anti-windup back-off is draining the elevator during a sustained pull.
    /// </summary>
    public float DebugPitchIntegral => _pitchInt;
    /// <summary>Debug: pitch command breakdown — kp·err, ki·integral, −kd·rate,
    /// so we can SEE which term decays when the command "eases off".</summary>
    public float DebugPitchCmdP, DebugPitchCmdI, DebugPitchCmdD;

    // --- Roll-geometry diagnostics (set each ControlStep) ----------------------
    // The crosshair (aim) vector in WORLD space, the aircraft's UP vector in
    // world space, and the crosshair's PROJECTION onto the plane normal to the
    // nose (the disc the wings sweep), also in world space. Used by the roll
    // diagnostic to verify the projection law against the spec.
    private Vector3 _dbgAimWorld = Vector3.Right;
    private Vector3 _dbgUpWorld = Vector3.Up;
    private Vector3 _dbgProjWorld = Vector3.Zero;
    /// <summary>Debug: the crosshair (aim) direction in world space.</summary>
    public Vector3 DebugAimWorld => _dbgAimWorld;
    /// <summary>Debug: the aircraft's UP vector in world space (rolls with bank).</summary>
    public Vector3 DebugUpWorld => _dbgUpWorld;
    /// <summary>Debug: the crosshair projected onto the plane normal to the nose
    /// (along-nose component dropped), in world space.</summary>
    public Vector3 DebugProjWorld => _dbgProjWorld;

    /// <summary>The raw roll demand the ⊥nose projection measures (deg) — the
    /// bank target BEFORE the clamp/blend. For tuning the projection geometry.</summary>
    public float DebugBankDemandDeg { get; private set; }

    // ======================================================================
    // Node lifecycle
    // ======================================================================

    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.Pilot;
        EnsureDefaults();
        base._Ready();
    }

    /// <summary>The camera anchor node (a bare Node3D at the pilot's head/eye
    /// position). Cameras can be parented to it, or target its GlobalPosition.</summary>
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

    /// <summary>Set the desired flight direction (world space).</summary>
    public void SetDesiredDirection(Vector3 dirWorld)
    {
        if (dirWorld.LengthSquared() < 1e-8f) return;
        DesiredDirection = dirWorld.Normalized();
        HasDesired = true;
    }

    // --- Manual stick override (WASDQE) --------------------------------------
    // PER-AXIS: each key group overrides ONLY its own axis. While a stick key
    // is held that axis's surface is driven straight to the stick's deflection
    // (its PID bypassed); the other axes keep flying the mouse aim. Releasing
    // hands the axis back to its PID with fresh state.
    private enum StickAxis { Pitch, Roll, Yaw }

    private bool _stickPitchActive, _stickRollActive, _stickYawActive;
    private float _stickPitch, _stickRoll, _stickYaw;

    /// <summary>True while any manual stick override is active.</summary>
    public bool StickOverrideActive => _stickPitchActive || _stickRollActive || _stickYawActive;

    /// <summary>
    /// Drive the control surfaces directly for one frame, as if the stick were
    /// pushed to its stops: <paramref name="pitchCmdDeg"/>&gt;0 = nose up,
    /// <paramref name="rollCmdDeg"/>&gt;0 = roll left, <paramref name="yawCmdDeg"/>&gt;0
    /// = nose left. Any nonzero value latches the override; the PID is bypassed
    /// until <see cref="EndStickOverride"/> (or the keys are released).
    /// </summary>
    public void SetStickOverride(float pitchCmdDeg, float rollCmdDeg, float yawCmdDeg)
    {
        SetStickAxis(StickAxis.Pitch, pitchCmdDeg);
        SetStickAxis(StickAxis.Roll, rollCmdDeg);
        SetStickAxis(StickAxis.Yaw, yawCmdDeg);
        // Keep the telemetry in sync so the HUD shows the manual commands.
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
            if (!active) ResetPidAxis(axis); // first frame of a new engage
            active = true;
            stored = cmd;
        }
        else if (active)
        {
            // Released: that axis hands back to the PID with fresh state.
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

    /// <summary>Release all manual stick overrides (e.g. the client lost focus).
    /// Each axis resets its own PID state so it takes over cleanly.</summary>
    public void EndStickOverride()
    {
        if (!_stickPitchActive && !_stickRollActive && !_stickYawActive) return;
        _stickPitchActive = _stickRollActive = _stickYawActive = false;
        _stickPitch = _stickRoll = _stickYaw = 0f;
        ResetPid();
    }

    /// <summary>Reset the PID state of ONE axis (its integrator + rate-limit
    /// seed) so that axis takes over from the aircraft's current attitude
    /// instead of inheriting the manual pull's wind-up. The other axes keep
    /// their state.</summary>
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
    // Control-law state (per axis: clamped integral + last emitted command for
    // the output rate limit). The damping terms use the LIVE angular rates.
    // ======================================================================
    private float _pitchInt, _rollInt, _yawInt;
    private float _pitchLastCmd = float.NaN, _rollLastCmd = float.NaN, _yawLastCmd = float.NaN;

    // Cone-entry RATE-CANCELLATION window (see the cone-entry section): on
    // cone entry the pilot FIRST cancels the live angular velocity on EACH
    // axis (pitch, roll, yaw) — a stored-up rotation the aircraft keeps
    // carrying into the wings-level law. The counter commands and their
    // expiry time live on the component so the window survives between
    // control steps; ResetPid clears them. NaN = no counter on that axis.
    private double _coneEntryCancelUntil = 0.0;
    private float _coneEntryCancelPitch = float.NaN;
    private float _coneEntryCancelRoll = float.NaN;
    private float _coneEntryCancelYaw = float.NaN;

    // Previous bank target (deg) for the target-rate feedforward: the rate of
    // the target's motion is (target − prevTarget)/dt, used to LEAD the roll
    // command. Wrap-safe differencing (the target spans ±180°).
    private float _prevRollTarget = float.NaN;

    // Last VALID bank demand (deg): held when the ⊥nose projection degenerates
    // (nose converging on a fixed aim) so the demand can't swing wildly past
    // inverted. NaN = never computed yet. ResetPid clears it.
    private float _prevBankDemand = float.NaN;

    // Bank-demand latch: once the bank has converged on the demanded bank,
    // the demand is FROZEN so attitude changes (pitching, roll oscillation,
    // bank unwinding) can't feed back into it. Without the latch, the ⊥nose
    // projection rotates with the aircraft's UP vector, so any bank excursion
    // rotates the projection, which changes the demand, which drives MORE
    // excursion — a positive feedback loop that unwound the bank from −87°
    // to −49° while the demand crept from 0° to +40°. The latch breaks the
    // loop: the demand is held at the value it had when the bank converged,
    // and only re-latches when the aim's azimuth genuinely changes.
    private float _bankDemandLatched = float.NaN;
    private float _latchedAimAzimuth = float.NaN;

    /// <summary>Debug: the pilot's internal rate-limit state for each axis
    /// (NaN = not yet seeded). Read by diagnostics.</summary>
    public float DebugPitchLastCmd => _pitchLastCmd;
    public float DebugRollLastCmd => _rollLastCmd;
    public float DebugYawLastCmd => _yawLastCmd;

    /// <summary>Offline tuner override: when non-NaN the turn-mode gate is
    /// pinned to this weight (0 = pitch+yaw, 1 = roll first). NaN = normal
    /// cone-gate behavior.</summary>
    private float _forcedTurnModeRoll = float.NaN;
    /// <summary>Pin the turn-mode gate to a fixed weight (offline tuner hook).
    /// Pass NaN to restore the normal cone-gate behavior.</summary>
    public void SetForcedTurnModeRoll(float weight) => _forcedTurnModeRoll = weight;

    /// <summary>Offline tuner override: when non-NaN the roll axis chases this
    /// bank target (deg) directly instead of the aim-derived projection demand.
    /// NaN = aim-derived.</summary>
    private float _forcedBankTarget = float.NaN;
    /// <summary>Pin the bank target directly (deg, offline tuner hook). Pass NaN
    /// to restore the aim-derived bank target.</summary>
    public void SetForcedBankTarget(float bankDeg) => _forcedBankTarget = bankDeg;

    /// <summary>Offline tuner relay hook: pin one axis's surface command for one
    /// control step (deg). Pass NaN to release that axis.</summary>
    private float _relayPitchCmd = float.NaN;
    private float _relayRollCmd = float.NaN;
    private float _relayYawCmd = float.NaN;
    /// <summary>Pin one axis's surface command for this control step (deg,
    /// offline tuner relay hook). Pass NaN to release that axis.</summary>
    public void SetRelayCommand(string axis, float cmdDeg)
    {
        switch (axis.ToLowerInvariant())
        {
            case "pitch": _relayPitchCmd = cmdDeg; break;
            case "roll": _relayRollCmd = cmdDeg; break;
            case "yaw": _relayYawCmd = cmdDeg; break;
        }
    }
    /// <summary>Release all relay-pinned commands (back to the normal laws).</summary>
    public void ClearRelayCommand()
    {
        _relayPitchCmd = float.NaN;
        _relayRollCmd = float.NaN;
        _relayYawCmd = float.NaN;
    }

    // Open-loop plant probe: when true, RouteCommands skips the PID routing.
    private bool _probeBypassRouting;

    private void ResetPid()
    {
        _pitchInt = _rollInt = _yawInt = 0f;
        _pitchLastCmd = _rollLastCmd = _yawLastCmd = float.NaN;
        _coneEntryCancelUntil = 0.0;
        _coneEntryCancelPitch = float.NaN;
        _coneEntryCancelRoll = float.NaN;
        _coneEntryCancelYaw = float.NaN;
        _prevRollTarget = float.NaN;
        _prevBankDemand = float.NaN;
        TurnModeUsingRoll = false;
    }

    /// <summary>Reset ALL PID state (integrators + rate-limit seeds + turn-mode
    /// weight). Used by the offline tuner to start each candidate-gain trial
    /// from a clean slate, and by the disengage path.</summary>
    public void ResetPidPublic() => ResetPid();

    // One-shot gain dump: the FIRST real-time control step prints the gains
    // actually in effect, so a stale-DLL run (Godot loads the LAST `dotnet
    // build` output) is provable from the log instead of guesswork.
    private bool _gainDumped;

    // Periodic PITCH debug monitor: every 0.05 s of real-time flight, log the
    // pitch error, command, integral state, G, and rate — but ONLY when the
    // error is inside a 10° cone of the crosshair (the final approach). This
    // catches what the headless probe can't: mouse-aim noise, frame-dt
    // variation, and any live-loop oscillation the fixed-step probe misses.
    private float _pitchLogAccum;
    private ulong _pitchLogStartMs;
    private bool _pitchLogStarted;

    private void LogPitchDebug(float pitchErr, float pitchCmd, float pitchRate, float gMeasured, float pitchAuth, float dt)
    {
        if (!_pitchLogStarted) { _pitchLogStarted = true; _pitchLogStartMs = Time.GetTicksMsec(); }
        _pitchLogAccum += dt;
        if (_pitchLogAccum < 0.05f) return; // 0.05 s = 20 Hz polling
        _pitchLogAccum = 0f;
        // Only log when inside the 10° cone — the final approach, where the
        // brake behavior matters. Outside this band the log is noise.
        if (Mathf.Abs(pitchErr) >= 10f) return;
        GD.Print($"[PITCH t={(Time.GetTicksMsec() - _pitchLogStartMs) / 1000.0:F2}s] err={pitchErr,6:F1}° cmd={pitchCmd,6:F1}° rate={pitchRate,6:F1}°/s G={gMeasured,5:F2} int={_pitchInt,6:F2} pP={DebugPitchCmdP,6:F1} pI={DebugPitchCmdI,6:F1} pD={DebugPitchCmdD,6:F1} auth={pitchAuth,4:F2} mode={(TurnModeUsingRoll ? "ROLL" : "YAW")}");
    }

    // YAW debug for BANKED turns: every 0.05 s while the bank is past the
    // yaw gate cutoff, log the heading error, rudder command, yaw rate, the
    // gate authority, and the integral — the in-game counterpart of tuning
    // the rudder through a bank turn. Outside a bank turn the log is silent.
    private float _yawLogAccum;
    private ulong _yawLogStartMs;
    private bool _yawLogStarted;

    private void LogYawBankTurnDebug(float yawErr, float yawCmd, float yawRate, float yawAuth, float bankMag, float dt)
    {
        if (!_yawLogStarted) { _yawLogStarted = true; _yawLogStartMs = Time.GetTicksMsec(); }
        _yawLogAccum += dt;
        if (_yawLogAccum < 0.05f) return; // 0.05 s = 20 Hz polling
        _yawLogAccum = 0f;
        // Only log during a BANKED turn (bank past the gate cutoff) — that's
        // where the rudder trim matters. Level flight = silent.
        if (bankMag <= YawBankCutoffDeg) return;
        GD.Print($"[YAW-BANK t={(Time.GetTicksMsec() - _yawLogStartMs) / 1000.0:F2}s] bank={bankMag,6:F1}° err={yawErr,6:F1}° cmd={yawCmd,6:F1}° rate={yawRate,6:F1}°/s auth={yawAuth,4:F2} int={_yawInt,6:F2}");
    }

    public override void _Process(double delta)
    {
        // The headless server only reads stats; editor never _Process-es.
        if (Vehicles.IsServer) return;
        if (ManualMode) return; // the offline tuner drives ManualStep() instead

        if (!_gainDumped)
        {
            _gainDumped = true;
            GD.Print($"[PILOT GAINS] P={PitchKp:F3} I={PitchKi:F3} D={PitchKd:F3} | " +
                     $"R={RollKp:F3} I={RollKi:F3} D={RollKd:F3} | " +
                     $"Y={YawKp:F3} I={YawKi:F3} D={YawKd:F3} | cone={AimOnRangeDeg:F1}° " +
                     $"yawBankGate={YawBankCutoffDeg:F1}+{YawBankFadeDeg:F1}° cmdRate={CommandRateDegPerSec:F0}°/s");
        }

        var rig = Host as AirplaneRig;
        if (rig == null) return;
        var fm = rig.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;

        ControlStep((float)delta);
    }

    /// <summary>When true, _Process is a no-op and the control law is driven
    /// exclusively by <see cref="ManualStep"/> (offline tuner / deterministic
    /// trials). Default false = normal real-time operation.</summary>
    public bool ManualMode { get; set; }

    /// <summary>Run one control-law step of dt seconds (offline tuner hook —
    /// same math as _Process).</summary>
    public void ManualStep(float dt) => ControlStep(dt);

    // ======================================================================
    // Control law
    // ======================================================================
    private void ControlStep(float delta)
    {
        var rig = Host as AirplaneRig;
        if (rig == null) return;
        var fm = rig.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;

        // MANUAL STICK OVERRIDE (WASDQE), PER AXIS: each key group overrides ONLY
        // its own axis. The override also works when the pilot would otherwise
        // disengage (no mouse aim / slow / grounded): the stick axes are driven
        // regardless.
        bool anyStick = _stickPitchActive || _stickRollActive || _stickYawActive;
        if (!Enabled || fm.Grounded)
        {
            // Hard disengage: master switch off, or on the ground (the ground
            // handler owns attitude there). The stick override does NOT apply.
            if (Engaged)
            {
                Engaged = false;
                ResetPid();
                ClearCommands(rig);
            }
            return;
        }
        if (!HasDesired && !anyStick)
        {
            // No mouse aim supplied yet and no stick held: disengage.
            if (Engaged)
            {
                Engaged = false;
                ResetPid();
                ClearCommands(rig);
            }
            return;
        }
        Engaged = true;

        float dt = Mathf.Clamp((float)delta, 1e-4f, 0.1f);
        if (rig.Airfoils.Count == 0) return;

        // Seed the rate-limit state whenever it's NaN (first engagement, or
        // after a stick-release reset) so the commands ramp from a known value
        // (0) instead of snapping on the first frame (NaN → MoveToward skipped
        // → command = target instantly).
        if (float.IsNaN(_pitchLastCmd)) _pitchLastCmd = 0f;
        if (float.IsNaN(_rollLastCmd)) _rollLastCmd = 0f;
        if (float.IsNaN(_yawLastCmd)) _yawLastCmd = 0f;

        // ======================================================================
        // THE THREE AXIS PROJECTIONS — each axis compares the crosshair vector
        // against the heading vector by projecting it onto a DIFFERENT plane:
        //   ROLL  — project the crosshair onto the plane ⊥ the NOSE. The signed
        //           angle from the aircraft's UP to that projection, measured
        //           about the nose, is the bank target.
        //   YAW   — project the crosshair onto the plane ⊥ UP. The signed angle
        //           from the aircraft's FORWARD (heading) to that projection,
        //           measured about UP, is the heading error.
        //   PITCH — project the crosshair onto the plane ⊥ the RIGHT wing axis.
        //           The signed angle from the aircraft's UP to that projection,
        //           measured about RIGHT, is the elevation error.
        // ======================================================================
        Vector3 nose = fm.Attitude.X.Normalized();    // roll-axis reference
        Vector3 up = fm.Attitude.Y.Normalized();      // yaw-axis reference
        Vector3 right = fm.Attitude.Z.Normalized();   // pitch-axis reference (+Z = left wing)
        Vector3 aim = DesiredDirection.Normalized();

        // SIGN CONVENTIONS (body frame +X nose / +Y up / +Z LEFT; verified
        // numerically): a positive command on each axis means nose-UP (pitch),
        // roll-LEFT (roll), and nose-LEFT (yaw).
        //   PITCH about the lateral +Z axis: positive rotation about +Z takes
        //     the nose UP, and the aim above the nose reads POSITIVE — the
        //     raw reading already matches the command convention (no flip).
        //   YAW about the WORLD up: positive rotation about +Y takes the nose
        //     RIGHT (+Z is left), so a LEFT aim reads NEGATIVE — negated to
        //     match the positive = nose-left convention. The reference is the
        //     WORLD up (a FIXED vector), NOT the aircraft's up: at high bank
        //     the aircraft's up is nearly horizontal, so projecting against it
        //     makes the ⊥UP plane nearly vertical and the heading projection
        //     SATURATES (bogus heading error → the bank gate cut the rudder →
        //     "not yawing during the banked turn"). Against the world up the
        //     heading error stays valid at ANY bank, so the rudder can yaw
        //     through the turn.
        float headingOffsetDeg = -SignedProjectionAngle(aim, Vector3.Up, nose, 90f);
        float yawOffsetDeg = headingOffsetDeg;
        float pitchOffsetDeg = SignedProjectionAngle(aim, right, nose, 90f);

        // --- ROLL: the ⊥NOSE projection, measured against the WORLD up -------
        // Bank so the aircraft's UP vector POINTS AT THE CROSSHAIR: project the
        // aim onto the plane normal to the nose (the disc the wings sweep),
        // then measure the signed angle from the WORLD up to that projection,
        // about the nose axis (right-hand rule about +nose). That angle IS the
        // absolute bank target — no scaling, no ease, NO elevation decoupling:
        // the projection is used RAW, so the target matches the crosshair
        // EXACTLY where the player sees it. Aim on the horizon beside the
        // aircraft → 90° bank; aim up-and-right → a target between 0° and −90°
        // that tracks the on-screen position. Measuring against the WORLD up
        // (a fixed reference) instead of the aircraft's current up makes the
        // target invariant to the aircraft's attitude: it no longer creeps as
        // the nose turns ("the bank target changes when I'm not moving the
        // mouse"). The target spans the FULL ±180° range (MaxBankDeg = 180):
        // the projection's angle from world-up is used as-is, so the bank
        // target can go past ±90° (inverted flight) when the crosshair is
        // aimed there.
        Vector3 projNose = aim - nose * aim.Dot(nose); // the ⊥nose projection
        float projLenSq = projNose.LengthSquared();
        float bankDemandDeg;
        // PROJECTION DEGENERACY GUARD: as the nose CONVERGES on a FIXED aim,
        // the ⊥nose projection SHRINKS toward zero — and near the degenerate
        // point its angle becomes hypersensitive (tiny nose/aim changes swing
        // it wildly). Measured with a HELD-Steady crosshair: the demand swept
        // +78° → −148° (past inverted) while the aim never moved — the bank
        // chased a PHANTOM target and drained. When the projection is small
        // (nose within a few degrees of the aim), HOLD the last valid demand
        // instead of letting it swing: the bank stays on the achieved turn
        // until the aim genuinely moves away (the projection grows again).
        // Threshold: projLen < 0.05 (the projection's magnitude, not squared)
        // ≈ the nose within ~3° of the aim — small enough to only catch the
        // degenerate zone, large enough to cover the swing.
        if (projLenSq < 0.0025f) // 0.05² — projection magnitude below ~0.05
        {
            bankDemandDeg = !float.IsNaN(_prevBankDemand) ? _prevBankDemand : 0f;
        }
        else
        {
            Vector3 projHat = projNose.Normalized();
            // Signed angle from the WORLD up to the projection, about the nose
            // axis. + = proj toward LEFT of the world-up.
            float sinPart = Vector3.Up.Cross(projHat).Dot(nose);
            float cosPart = Vector3.Up.Dot(projHat);
            bankDemandDeg = Mathf.RadToDeg(Mathf.Atan2(sinPart, cosPart));
            _prevBankDemand = bankDemandDeg; // remember the last valid demand
        }

        // NOTE: the in-cone BANK HOLD is REMOVED. With an absolute target
        // (demand = angle from world-up), "holding" means freezing the demand
        // at 0 — but 0 is LEVEL, not "the achieved bank". Every time the aim
        // dipped inside the cone the target snapped to 0 and the aircraft
        // wings-levelled, so the target never matched the crosshair. The
        // absolute law already holds the bank naturally: the projection of a
        // FIXED aim is invariant once the nose tracks it, so the target stays
        // put without any latch.

        // --- Actual attitude + rates (body frame +X fwd / +Y up / +Z left): --
        //   PITCH (nose up) = rotation about +Z -> eul.Z, rate omega.Z
        //   ROLL  (left down) = rotation about +X -> eul.X, rate omega.X
        //   YAW   (nose left) = rotation about +Y -> eul.Y, rate omega.Y
        Vector3 eul = fm.Attitude.GetEuler();
        float pitchActual = Mathf.RadToDeg(eul.Z);
        // WORLD-RELATIVE BANK: the angle between the aircraft's UP vector and
        // the WORLD up, measured about the nose axis. This is invariant to the
        // aircraft's yaw — it measures the true bank relative to the horizon,
        // not the body-frame Euler angle (which rotates with the nose). Wings
        // level → 0°; banked 90° left → +90°; right → −90°. Used for the roll
        // error so it's consistent with the world-relative demand.
        Vector3 worldUpForBank = Vector3.Up - nose * Vector3.Up.Dot(nose);
        float bankActual;
        if (worldUpForBank.LengthSquared() < 1e-8f)
        {
            bankActual = 0f; // aircraft pointing straight up/down: no bank info
        }
        else
        {
            Vector3 worldUpHat = worldUpForBank.Normalized();
            float sinPart = worldUpHat.Cross(up).Dot(nose); // + = up toward LEFT
            float cosPart = worldUpHat.Dot(up);
            bankActual = Mathf.RadToDeg(Mathf.Atan2(sinPart, cosPart));
        }
        DebugPitchActualDeg = pitchActual;
        DebugBankActualDeg = bankActual;
        Vector3 omega = fm.AngularVelocity;
        float pitchRate = Mathf.RadToDeg(omega.Z);
        float bankRate = Mathf.RadToDeg(omega.X);
        float yawRate = Mathf.RadToDeg(omega.Y);
        DebugPitchRateDegPerSec = pitchRate;
        DebugBankRateDegPerSec = bankRate;

        // BANK-DEMAND LATCH — REMOVED (made things worse: freezing the
        // absolute target caused the bank to oscillate around it because the
        // PID couldn't hold it against aerodynamic forces, and the demand
        // grew to 165° commanding −15° of aileron — a perpetual spin). The
        // live ⊥nose projection demand is used instead. The bank unwinds
        // during the climb because the physics can't sustain 90° bank + climb
        // at 200 m/s (needs 19g, we give ~3g) — that's physics, not a control
        // law bug. The control law can't violate physics.

        // BANK-DEMAND LATCH — REMOVED (made things worse: freezing the
        // absolute target caused the bank to oscillate around it because the
        // PID still chased the delta, overshooting). The real fix is below:
        // the demand must not depend on the aircraft's current attitude at
        // all for the LATERAL component.

        // The nose↔aim angle (deg) — also the cone-gate measure, computed once.
        float noseAimAngleDeg = Mathf.RadToDeg(Mathf.Acos(Mathf.Clamp(nose.Dot(aim), -1f, 1f)));

        // Diagnostics: the world-space vectors behind the roll projection + the
        // three raw per-axis errors.
        _dbgAimWorld = aim;
        _dbgUpWorld = fm.Attitude.Y;
        Vector3 projWorld = aim - nose * aim.Dot(nose);
        _dbgProjWorld = projWorld.LengthSquared() > 1e-8f ? projWorld.Normalized() : up;
        DebugBankDemandDeg = bankDemandDeg;
        DebugRollOffsetDeg = bankDemandDeg;
        DebugYawOffsetDeg = yawOffsetDeg;
        DebugPitchOffsetDeg = pitchOffsetDeg;
        LastLateralErrDeg = yawOffsetDeg;

        // --- Cone gate: INSIDE → finish with pitch+yaw (wings level); -------
        // OUTSIDE → FIRST roll to the bank angle that turns the nose onto the
        // aim, THEN pitch. Hysteresis keeps an aim at the cone edge from
        // chattering the gate (each flip reverses the bank target).
        //
        // The gate keys off the LATERAL (heading) error, NOT the total
        // nose↔aim angle: a pure climb/dive aim has a large total angle but
        // ZERO lateral error — gating it to ROLL mode would engage the roll
        // axis on a degenerate ⊥nose projection (the aim lies near the nose
        // axis, so the projection saturates and chatters ±90°), which gates
        // the pitch to zero and limit-cycles the whole aircraft. Only a
        // genuine SIDE aim (lateral error past the cone) should roll.
        //
        // GATE STABILITY: once committed to ROLL mode, the gate stays there
        // until the lateral error is INSIDE the cone AND the bank has converged
        // (error < RollGateToleranceDeg). Otherwise a turn that overshoots the
        // cone edge flips the gate mid-roll, zeroes the bank target, and fights
        // the latch — the aircraft chatters between modes instead of holding.
        // Asymmetric hysteresis: ROLL mode is STICKY — it releases only when
        // the lateral error drops well inside the cone (cone − hyst), while
        // engaging requires the error to be clearly outside (cone + hyst).
        // During a turn the lateral error swings through tens of degrees; a
        // symmetric band lets the gate re-trigger on every swing (each flip
        // slams the pitch command 0 ↔ full — "the elevator resetting over and
        // over"). The wide band spans the whole turn swing.
        float lateralErrDeg = Mathf.Abs(yawOffsetDeg);

        // SPEED-SCHEDULED CONE: at high speed the rudder's turning authority
        // falls off while a banked turn's stays strong, so the cone narrows
        // with speed — a smaller lateral error hands the turn to the roll axis
        // (lift vectoring) before the weak rudder is asked to do the work.
        float coneRadius = AimOnRangeDeg;
        float coneScale = 1f;
        if (ConeScheduleRefSpeed > 1e-3f)
        {
            float v = fm.Velocity.Length();
            if (v > 1e-3f)
            {
                float f = (ConeScheduleRefSpeed / v) * (ConeScheduleRefSpeed / v);
                coneScale = Mathf.Clamp(f, ConeScheduleMin, ConeScheduleMax);
                coneRadius = AimOnRangeDeg * coneScale;
            }
        }
        // The hysteresis band scales WITH the cone: a fixed ±15° band is far
        // wider than the 5° cone, so it would swallow the schedule entirely
        // (the flip threshold stays at cone+15° no matter how small the cone
        // gets). Scaling it keeps the band proportional to the cone radius.
        float hyst = Mathf.Max(TurnModeHysteresisDeg, 0f) * 0.5f * coneScale;
        bool gateRoll;
        if (TurnModeUsingRoll)
        {
            // In ROLL mode: stay until the lateral error is genuinely back
            // inside the cone (well below the edge).
            gateRoll = lateralErrDeg > coneRadius - hyst;
        }
        else
        {
            // In YAW mode: flip to ROLL only when the lateral error is clearly
            // outside the cone.
            gateRoll = lateralErrDeg > coneRadius + hyst;
        }
        float gateTarget = gateRoll ? 1f : 0f;
        if (!float.IsNaN(_forcedTurnModeRoll)) gateTarget = _forcedTurnModeRoll;
        else if (!float.IsNaN(_forcedBankTarget)) gateTarget = 1f;
        bool wasRoll = TurnModeUsingRoll;
        TurnModeUsingRoll = gateTarget > 0.5f;
        DebugTurnModeWeight = gateTarget;
        // CONE ENTRY = the ROLL→YAW edge. When it fires and the aircraft has a
        // live pitch rate, the pitch rate must be cancelled FIRST (before the
        // wings-level pitch law takes over) — the edge is detected here, the
        // counter is applied below.
        // RETRIGGER GUARD: during an aggressive bank+pitch turn the lateral
        // error swings through the cone boundary REPEATEDLY — each flip would
        // re-trigger a fresh counter window that fights the pitch law (the
        // "pitch oscillation at the start of a bank and pitch turn"). The
        // counter fires ONCE per turn: not while a counter is still active, and
        // not while the rate is still being bled off. A new counter only arms
        // after the previous one has fully expired AND the rate has settled.
        bool counterBusy = _coneEntryCancelUntil > 0.0
            && Time.GetTicksMsec() / 1000.0 < _coneEntryCancelUntil;
        bool coneEntryEdge = wasRoll && !TurnModeUsingRoll && CancelPitchRateOnConeEntry && !counterBusy;

        // --- Bank targets -----------------------------------------------------
        // Flat mode: ZERO (the wings hold level with the horizon while pitch +
        // yaw finish the aim). Banked mode: the roll axis's projection target,
        // clamped to ±MaxBankDeg.
        //
        // IMPORTANT — the demand is now an ABSOLUTE angle, measured against the
        // WORLD up (not a delta from the current up): it is the signed angle
        // from the world up to the ⊥nose projection of the crosshair, about
        // the nose axis. The aircraft must roll so its up vector points at that
        // projection — i.e. roll to exactly that bank angle:
        //     absoluteBankTarget = demand
        // Adding the current bank on top (the old delta law) DOUBLE-COUNTED it:
        // at −90° bank with a −90° demand the target became −180° and the
        // aircraft rolled past inverted. The absolute law is also invariant to
        // the aircraft's attitude — the target no longer creeps as the nose
        // turns ("the bank target changes when I'm not moving the mouse").
        float rollDemand = !float.IsNaN(_forcedBankTarget)
            ? _forcedBankTarget
            : bankDemandDeg;
        float rollTarget = !float.IsNaN(_forcedBankTarget)
            ? Mathf.Clamp(_forcedBankTarget, -MaxBankDeg, MaxBankDeg)
            : (TurnModeUsingRoll ? Mathf.Clamp(rollDemand, -MaxBankDeg, MaxBankDeg) : 0f);
        DebugBankTargetDeg = rollTarget;

        // --- PITCH: rate-damped PID on the elevation error --------------------
        // ROLL-FIRST SEQUENCING: outside the cone the aircraft must FIRST roll
        // to the target bank; pitch is only released once the bank is close to
        // its target. The pitch command is scaled by a bank-closure factor
        // (0 while the bank error ≥ the tolerance band, 1 when inside it), so
        // the nose stays on the old heading while the wings swing over, then
        // pitches through the banked turn. Inside the cone (flat mode) the
        // factor is 1 — pitch+yaw finish the aim immediately.
        // HARD STOP while misaligned: outside the cone the aircraft must roll
        // FIRST — while the bank error is beyond the tolerance the pitch
        // command is ZEROED (the pilot does not pitch until roll-aligned),
        // then ramps back in linearly as the bank closes to the tolerance.
        // (The old 0.4 floor kept ~40% authority during the roll, so the
        // pilot pitched while misaligned — setting the tolerance smaller
        // only steepened the ramp, it could never reach zero.) The cone
        // gate's hysteresis (RollGateToleranceDeg) is the alignment check:
        // aligned = |rollTarget − bankActual| within the tolerance.
        // FLOOR: the gate must never ZERO pitch — during a banked pull the
        // bank error oscillates ±10° (the wings never hold perfectly still),
        // and a zero-auth gate drags the command to 0 on every excursion
        // ("the elevator resetting"), leaving the aircraft with no climb
        // authority exactly when it needs it. The hard-stop experiment
        // (auth=0 while misaligned) caused visible STUTTERING during the
        // roll and was removed. The gate only SOFTENS pitch (min auth 0.4),
        // so the pull persists through the oscillation.
        float pitchAuth = 1f;
        if (TurnModeUsingRoll)
        {
            float bankGateErr = Mathf.Abs(rollTarget - bankActual);
            pitchAuth = Mathf.Max(0.4f, 1f - Mathf.Clamp(bankGateErr / RollGateToleranceDeg, 0f, 0.6f));
        }
        float pitchErr = pitchOffsetDeg;
        // G-LOAD CEILING — INTEGRAL HOLD (no command switching, no easing). The
        // elevator command is ALWAYS the one continuous PID output — nothing
        // ever cuts it, latches it, or scales it, so there is no switching
        // transient (the "elevator resetting over and over" came from the
        // command snapping between a latched value and the live PID value
        // every time G crossed the ceiling). At the ceiling the integral is
        // FROZEN: this step's accumulation is cancelled, so the elevator angle
        // HOLDS exactly what achieved the ceiling — no FURTHER pull is added,
        // and nothing is eased back. (The old fixed-rate bleed actively
        // reduced the elevator BELOW the achieved pull at 9g — "the pilot
        // eases off too early, reaches the target too slowly".)
        // G-LOAD CEILING — COMMAND HOLD (the milestone law: "at 9g KEEP THE
        // SAME ELEVATOR ANGLE"). The old SMOOTH TAPER scaled the command by a
        // factor derived from the MEASURED G — but G is a CONSEQUENCE of the
        // command, so that is a feedback loop through the plant: command ↑ →
        // G ↑ → taper ↓ → command ↓ → G ↓ → taper ↑ → command ↑ = a limit
        // cycle (the "pitch oscillation during the pull"). The hold has no
        // such loop: at the ceiling the command is FROZEN at the value that
        // achieved it — no scaling, no switching, no relaxation cycle. The
        // integral also freezes (no further pull stored). The hold releases
        // the moment G drops below the ceiling, so the PID resumes normal
        // control.
        float gMeasured = fm.LoadFactorG;
        float gLimit = MaxLoadFactorG;
        bool gCeiling = gLimit > 0f && gMeasured >= gLimit;
        float pitchLimit = MaxPitchCommandDeg > 0f ? MaxPitchCommandDeg : MaxCommandDeg;
        // BANK GATE + G-LIMITER — BOTH applied as smooth ramps. The PID runs
        // with a DUMMY lastCmd (so its internal rate limiter is a no-op and it
        // doesn't clobber our state); the gated command is rate-limited HERE,
        // accumulating from the PREVIOUS gated value — no snaps when the gate
        // opens/closes or when the G-limiter bleeds. (Multiplying/scaling
        // AFTER the PID's internal limiter snapped the command 0 ↔ full — the
        // "elevator resetting over and over.")
        float dummyLast = float.NaN;
        float intBefore = _pitchInt;
        float rawCmd = RateDampedPi(ref _pitchInt, ref dummyLast,
            pitchErr, pitchRate, dt, PitchKp, PitchKi, PitchKd,
            pitchLimit, 0f); // no internal rate limit
        // G-CEILING INTEGRAL FREEZE: past the limit, restore the integral to its
        // pre-step value so no FURTHER pull is stored. (The command itself is
        // tapered continuously below — the freeze only stops wind-up.)
        if (gCeiling) _pitchInt = intBefore;
        // Command breakdown (for the "eases off too early" diagnosis): which
        // PID term is moving while the command decays toward the target.
        DebugPitchCmdP = PitchKp * pitchErr;
        DebugPitchCmdI = PitchKi * _pitchInt;
        DebugPitchCmdD = -PitchKd * pitchRate;
        rawCmd = Mathf.Clamp(rawCmd, -pitchLimit, pitchLimit);
        // G-CEILING COMMAND HOLD: at the ceiling the command KEEPS THE SAME
        // ANGLE that achieved it (the milestone law) — it is frozen at the last
        // non-ceiling command, NOT scaled by a G-derived taper (the taper was
        // a plant feedback loop: command → G → taper → command = the limit
        // cycle). The bank gate still softens the command below the ceiling.
        float gatedTarget = gCeiling
            ? (!float.IsNaN(_pitchLastCmd) ? _pitchLastCmd : rawCmd * pitchAuth)
            : rawCmd * pitchAuth;
        // CONE-ENTRY RATE CANCELLATION (ALL AXES): on the ROLL→YAW edge the
        // pilot FIRST cancels the live angular velocity on EACH axis — a
        // stored-up rotation the aircraft keeps carrying into the wings-level
        // law. The counter command per axis (opposite sign, magnitude
        // rate/time, floored at ConeEntryCancelMinDeg) REPLACES that axis's
        // PID output for ConeEntryCancelSec, then the normal law resumes from
        // the current command (no snap). Each axis releases early if its rate
        // dies first. Pitch never fires at the G-ceiling (ceiling law wins);
        // roll/yaw have no ceiling so they always cancel. An axis with a
        // ~zero rate gets no counter (NaN = inactive for that axis).
        if (coneEntryEdge)
        {
            float cancelTime = Mathf.Max(ConeEntryCancelSec, 0.05f);
            // PITCH: the ceiling law wins — no counter at the ceiling.
            if (!gCeiling && Mathf.Abs(pitchRate) > 1e-2f)
            {
                float c = -Mathf.Sign(pitchRate) * Mathf.Max(Mathf.Abs(pitchRate) / cancelTime, ConeEntryCancelMinDeg);
                // CLAMP TO THE FULL COMMAND RANGE, NOT pitchLimit: the counter
                // is a PUSH (nose-down), not a pull, so the 9g pull ceiling
                // must not limit it.
                _coneEntryCancelPitch = Mathf.Clamp(c, -MaxCommandDeg, MaxCommandDeg);
            }
            else _coneEntryCancelPitch = float.NaN;
            // ROLL: cancel the bank rate (the wings keep rolling into the
            // wings-level law otherwise).
            if (Mathf.Abs(bankRate) > 1e-2f)
            {
                float c = -Mathf.Sign(bankRate) * Mathf.Max(Mathf.Abs(bankRate) / cancelTime, ConeEntryCancelMinDeg);
                _coneEntryCancelRoll = Mathf.Clamp(c, -MaxCommandDeg, MaxCommandDeg);
            }
            else _coneEntryCancelRoll = float.NaN;
            // YAW: cancel the heading rate (the nose keeps swinging past the
            // crosshair otherwise).
            if (Mathf.Abs(yawRate) > 1e-2f)
            {
                float c = -Mathf.Sign(yawRate) * Mathf.Max(Mathf.Abs(yawRate) / cancelTime, ConeEntryCancelMinDeg);
                _coneEntryCancelYaw = Mathf.Clamp(c, -MaxCommandDeg, MaxCommandDeg);
            }
            else _coneEntryCancelYaw = float.NaN;
            _coneEntryCancelUntil = Time.GetTicksMsec() / 1000.0 + ConeEntryCancelSec;
        }
        bool cancelActive = _coneEntryCancelUntil > 0.0
            && Time.GetTicksMsec() / 1000.0 < _coneEntryCancelUntil;
        float pitchCmd;
        if (cancelActive && !float.IsNaN(_coneEntryCancelPitch) && Mathf.Abs(pitchRate) > 1e-2f)
        {
            // CONE-ENTRY COUNTER: applied at FULL magnitude the instant it
            // fires (it is the command that bleeds the rate — ramping it in
            // would let the rate grow while the counter climbs). No snap risk:
            // the counter is computed ONCE at the edge and held for the window,
            // so it doesn't change mid-window; the command simply sits at the
            // counter value until the window expires or the rate dies.
            pitchCmd = _coneEntryCancelPitch;
        }
        else
        {
            pitchCmd = gatedTarget;
            // PITCH BRAKING: when the nose is closing on the aim fast enough
            // that momentum would carry it PAST the crosshair, subtract an
            // ADDITIVE counter proportional to the closing rate — the pilot
            // stops pitching BEFORE the error reaches zero. Unlike the old
            // multiplicative approach ease (a plant feedback loop that rang),
            // this is ADDITIVE and LINEAR: it can't ring. It only acts when the
            // nose is genuinely overshooting (the predicted stop distance
            // exceeds the remaining error), so it never fights a steady pull.
            // The G-ceiling hold above is NOT braked — the ceiling law wins.
            if (PitchBrakePerRate > 1e-3f && !gCeiling)
            {
                bool closingTowardAim = pitchErr * pitchRate > 0f;
                if (closingTowardAim && Mathf.Abs(pitchRate) > PitchBrakeRateThreshold)
                {
                    // Predicted stop distance: how far the nose would travel if
                    // the pull stopped NOW (rate² / 2·brakeGain). When that
                    // exceeds the remaining error, the nose would overshoot —
                    // brake with a counter proportional to the excess rate.
                    float over = Mathf.Abs(pitchRate) - PitchBrakeRateThreshold;
                    float brake = PitchBrakePerRate * over;
                    // The counter opposes the pull: subtract it from the command
                    // (sign follows the rate's direction, which is the aim
                    // direction — so the counter points away from the aim).
                    pitchCmd -= Mathf.Sign(pitchRate) * brake;
                }
            }
            // ARRIVAL COAST: when the nose is closing on the aim fast enough
            // that it will reach the crosshair within the lookahead time,
            // CANCEL the command — the pilot stops pitching IN TIME and the
            // momentum carries the nose onto the crosshair with nothing left
            // over. This is the exact "stop in time" authority: the brake can
            // only bleed a fraction of the command (the integral keeps
            // pulling), leaving residual pull at the aim = overshoot. Fires
            // only on a predictable arrival (rate covers the remaining error
            // within the lookahead), never during a steady pull. The G-pull
            // is untouched: no scaling of the command, just a coast at arrival.
            if (PitchArrivalLookaheadSec > 1e-3f && !gCeiling)
            {
                bool closing = pitchErr * pitchRate > 0f;
                if (closing && Mathf.Abs(pitchRate) > 1e-2f)
                {
                    float remaining = Mathf.Abs(pitchErr);
                    float predicted = Mathf.Abs(pitchRate) * PitchArrivalLookaheadSec;
                    if (predicted >= remaining)
                    {
                        // The nose will reach the aim within the lookahead —
                        // coast: the command is zeroed, momentum lands the
                        // nose on the crosshair.
                        pitchCmd = 0f;
                    }
                }
            }
            // PROXIMITY BRAKE: inside the band, ease the command — the pilot
            // STOPS pitching early so the nose settles AT the crosshair
            // instead of creeping through it. Fires when CLOSING on the aim
            // (the approach) OR when the nose is AT the aim with rate alive
            // (the zero-crossing — the old check let the rate drift the nose
            // past the crosshair). The brake opposes the RATE only: it must
            // never eat the steady pull (an earlier version added the
            // integral's contribution to the brake, which drove cmd -> ~0
            // near the aim and capped sustained G at ~3-4 — "only pulling 4g").
            if (PitchProximityBrakeBandDeg > 1e-3f && !gCeiling)
            {
                bool closing = pitchErr * pitchRate > 0f;
                bool atAim = Mathf.Abs(pitchErr) < 0.75f; // crossing capture
                if ((closing || atAim) && Mathf.Abs(pitchRate) > 1e-2f)
                {
                    // The counter scales with the remaining error: the closer to
                    // the aim, the harder the brake — it asymptotes to the
                    // crosshair instead of cutting the pull dead.
                    float brake = PitchBrakePerRate * Mathf.Abs(pitchRate)
                        * (1f - Mathf.Abs(pitchErr) / PitchProximityBrakeBandDeg);
                    pitchCmd -= Mathf.Sign(pitchRate) * brake;
                }
            }
            // APPROACH PREDICTION (multiplicative ease, OFF by default — it
            // rings): kept as an opt-in for airframes without rate feedback.
            if (PitchApproachRateThreshold > 0f)
            {
                bool closingTowardAim = pitchErr * pitchRate > 0f;
                if (closingTowardAim && Mathf.Abs(pitchErr) < PitchApproachBandDeg)
                {
                    float over = Mathf.Abs(pitchRate) - PitchApproachRateThreshold;
                    if (over > 0f)
                    {
                        float ease = Mathf.Clamp(1f - over / PitchApproachEaseSpan, PitchApproachEaseMin, 1f);
                        pitchCmd *= ease;
                    }
                }
            }
            if (!float.IsNaN(_pitchLastCmd))
                pitchCmd = Mathf.MoveToward(_pitchLastCmd, pitchCmd, CommandRateDegPerSec * dt);
        }
        _pitchLastCmd = pitchCmd;
        // BANK GATE — freeze REMOVED. It bled the integral by pitchErr·dt every
        // step the gate was partially closed — which in a banked turn is ALWAYS
        // (the bank error exceeds tolerance for most of the turn). Measured in
        // game: err locked at 6.3 deg with cmd stuck at 0.4 deg for 3+ s while
        // the nose drooped — the integral was pinned at ~−7 deg and could never
        // wind up, so the command sat at the gate floor. The freeze was
        // anti-windup for the OLD bleed-based G-limiter; with the command-hold
        // G-limiter (commit 52c2aaa) the command can't overshoot past the
        // ceiling, so the freeze is both redundant and the cause of "the nose
        // never quite gets onto the crosshair in a bank and pitch turn".

        // --- ROLL: rate-damped PID on the bank error, with FEEDFORWARD --------
        // Pure feedback is painfully slow: the command only grows as the error
        // is chased (and the old rate-law gains migrated into these slots are
        // tiny). A feedforward term commands the ailerons proportional to the
        // BANK DEMAND itself (RollFeedforwardDegPerErr deg of aileron per deg
        // of demanded bank), so the wings slam over immediately; the PID then
        // trims the arrival (no overshoot: the FF is clamped to what the error
        // still justifies, and it decays as the bank converges).
        // WRAP-SAFE error: both angles are measured about the nose axis, so a
        // plain subtraction breaks when the error crosses ±180° (e.g. target
        // −90°, bank −116° → plain err = +26°, but a bank of +100° gives
        // −190° instead of the equivalent +170°). Reduce the difference into
        // (−180°, +180°] so the PID always sees the SHORT way round.
        float rollErr = rollTarget - bankActual;
        rollErr = Mathf.PosMod(rollErr + 180f, 360f) - 180f;
        float rollFf = 0f;
        if (TurnModeUsingRoll)
        {
            // FF magnitude: proportional to the demanded bank, capped by how
            // much aileron the remaining error can still use (so it never
            // fights the feedback near the target). The OLD cap (RollKp ×
            // |err| × 2) was too aggressive — it killed the FF exactly when
            // the bank converged (error → 0 → FF → 0), so the roll axis
            // stopped controlling roll once the target was reached. The cap
            // is now 5× the P term, so the FF persists through small errors
            // (it keeps the wings over) without overpowering the feedback.
            float ffRaw = Mathf.Abs(rollTarget) * RollFeedforwardDegPerErr;
            float ffCap = RollKp * Mathf.Abs(rollErr) * 5f; // ≤ 5× the P term
            float ffMag = Mathf.Min(ffRaw, ffCap);
            // SIGN: follow the WRAP-SAFE ERROR's direction (the short way
            // round), NOT the target's sign — Sign(target) is wrong when the
            // aircraft is past ±90° (e.g. bank +166°, target −46°: the short
            // way is +148°, but Sign(target) pushed −, fighting the PID).
            rollFf = Mathf.Sign(rollErr) * ffMag;
        }
        // The FF is added BEFORE the rate limiter (via the dummy-lastCmd
        // pattern) so the total roll command ramps smoothly — adding it AFTER
        // snapped the ailerons 0 ↔ full whenever the gate engaged ROLL mode.
        float dummyRollLast = float.NaN;
        float rollPid = RateDampedPi(ref _rollInt, ref dummyRollLast,
            rollErr, bankRate, dt, RollKp, RollKi, RollKd,
            MaxCommandDeg, 0f); // no internal rate limit
        // TARGET-RATE FEEDFORWARD: while the nose pitches, the ⊥nose projection
        // of a fixed crosshair SWEEPS — the bank target moves at a rate, and a
        // pure-feedback roll axis always LAGS a moving target (the "roll is
        // slightly underneath" sag during a bank+pitch turn). This term
        // commands aileron proportional to the target's own rate, so the roll
        // command LEADS the target instead of chasing it. It is a LEAD, not a
        // stiffness: it adds no P-loop gain, so it can't ring the way a
        // constant hold term did. Wrap-safe differencing (the target spans
        // ±180°); the rate is clamped to a sane band so a degenerate projection
        // (target snapping ±180°) can't spike the command.
        float rollRateFf = 0f;
        if (RollTargetRateFf > 1e-3f && !float.IsNaN(_prevRollTarget))
        {
            float dTarget = rollTarget - _prevRollTarget;
            dTarget = Mathf.PosMod(dTarget + 180f, 360f) - 180f; // wrap-safe
            float targetRate = dTarget / Mathf.Max(dt, 1e-4f);
            targetRate = Mathf.Clamp(targetRate, -120f, 120f); // deg/s sanity band
            rollRateFf = RollTargetRateFf * targetRate;
        }
        _prevRollTarget = rollTarget;
        float rollTargetCmd = rollPid + rollFf + rollRateFf;
        rollTargetCmd = Mathf.Clamp(rollTargetCmd, -MaxCommandDeg, MaxCommandDeg);
        float rollCmd = rollTargetCmd;
        // CONE-ENTRY ROLL-RATE COUNTER: while the window is active and the
        // bank rate is alive, the counter REPLACES the roll command (the
        // wings stop rolling instead of carrying into the wings-level law).
        if (cancelActive && !float.IsNaN(_coneEntryCancelRoll) && Mathf.Abs(bankRate) > 1e-2f)
            rollCmd = _coneEntryCancelRoll;
        else if (!float.IsNaN(_rollLastCmd))
            rollCmd = Mathf.MoveToward(_rollLastCmd, rollTargetCmd, CommandRateDegPerSec * dt);
        _rollLastCmd = rollCmd;

        // --- YAW: rate-damped PID on the heading error ------------------------
        // BANK-GATED: at high bank the ⊥UP projection degenerates (the
        // aircraft's UP is nearly horizontal, so the ⊥UP plane is nearly
        // vertical and the heading projection saturates) — the yaw axis then
        // reads a bogus heading error and fights the roll axis (the bank
        // oscillated ±9° when yaw was re-enabled). Past the bank threshold
        // the heading changes via LIFT VECTORING (bank → turn), not rudder,
        // so the yaw command tapers to 0 and the roll axis owns the heading.
        float bankMag = Mathf.Abs(bankActual);
        // SPEED-SCHEDULED BANK GATE: at high speed the rudder is weak, so the
        // cutoff bank drops with speed — the yaw axis hands the turn to the
        // roll axis (lift vectoring) earlier, when the rudder is the wrong
        // tool. factor = (ref/v)² clamped; at 300 m/s (ref=200) the cutoff
        // drops 15° -> ~6.6°, so bank past that fades the rudder out.
        float gateCutoff = YawBankCutoffDeg;
        if (YawBankGateScheduleRefSpeed > 1e-3f)
        {
            float v = fm.Velocity.Length();
            if (v > 1e-3f)
            {
                float f = (YawBankGateScheduleRefSpeed / v) * (YawBankGateScheduleRefSpeed / v);
                gateCutoff = YawBankCutoffDeg * Mathf.Clamp(f, YawBankGateScheduleMin, YawBankGateScheduleMax);
            }
        }
        float yawAuth = 1f - Mathf.Clamp((bankMag - gateCutoff) / YawBankFadeDeg, 0f, 1f);
        // WORLD-RELATIVE HEADING ERROR: the heading projection now uses the
        // WORLD up (a fixed reference), so it stays valid at ANY bank — the
        // ⊥UP degeneracy that forced the hard cut is GONE. The gate now only
        // fades the rudder (it no longer needs to cut it for degeneracy), and
        // the trim floor keeps real yaw authority through the turn. The rate
        // feedback (yawRate * yawAuth) still scales with the authority, so the
        // anti-wobble mechanism (the milestone's fix for the plant yaw limit
        // cycle) is preserved. The floor is YawBankTurnMinAuth (default 0.5):
        // enough rudder to yaw through the turn, not so much that the sideslip
        // couples into the cycle. 0 = legacy hard cut.
        if (bankMag > gateCutoff + YawBankFadeDeg * 0.5f)
            yawAuth = Mathf.Max(yawAuth, YawBankTurnMinAuth);
        float yawErr = yawOffsetDeg * yawAuth;

        // BANK-GATE ANTI-WINDUP: during a bank turn the bank oscillates, and as
        // it crosses the gate band the yaw authority ramps 0↔1. The integral
        // keeps accumulating while the gate is closing (the error is nonzero),
        // then DUMPS into the rudder when the authority re-engages — that kick
        // IS the yaw wobble in a bank turn. Bleed the integral back whenever
        // the gate is partially closed (auth < 1), proportionally to how much
        // authority is being withheld, so it can't store up a kick.
        if (yawAuth < 0.999f)
        {
            float withheld = 1f - yawAuth; // 0 = full authority, 1 = gate closed
            // Bleed rate: the integral loses up to 4x its wind-up per second
            // while the gate is closing, scaled by how closed it is.
            float bleed = _yawInt * withheld * 4f * dt;
            _yawInt -= bleed;
        }

        // GAIN SCHEDULING: the airframe's yaw moment scales with dynamic
        // pressure (~v²), so FIXED gains are over-gained at high speed — the
        // loop limit-cycles (measured: stable at 200 m/s, ±40°/s rate ring at
        // 300 m/s). Scale the gains by (vRef/v)² so the LOOP gain is
        // speed-invariant: the command the PID asks for produces the same
        // yaw-rate response at any speed. vRef is the speed the gains were
        // tuned at; the schedule keeps that calibration valid across the
        // envelope. Clamped so the low-speed end can't blow the gains up
        // (a slow aircraft needs LESS rudder, not more).
        float speed = fm.Velocity.Length();
        float sched = 1f;
        if (YawGainScheduleRefSpeed > 1e-3f && speed > 1e-3f)
            sched = Mathf.Clamp((YawGainScheduleRefSpeed / speed) * (YawGainScheduleRefSpeed / speed), YawGainScheduleMin, YawGainScheduleMax);
        // The integral keeps YawIntegralScheduleKeep of its unscheduled value:
        // P/D scale fully (that's what kills the ring), but the integral is the
        // only trim authority against the fin's weathercock moment — scaling it
        // fully starved the steady-state reach at high speed.
        float schedKi = sched + (1f - sched) * YawIntegralScheduleKeep;
        // RATE FEEDBACK AT FULL STRENGTH: the rate term (yawRate * yawAuth) was
        // scaled by the SAME authority as the error term, so during a bank turn
        // (auth floored at YawBankTurnMinAuth = 0.5) the anti-cycle damping was
        // HALVED exactly when the plant yaw limit cycle was worst — the log
        // showed the rate swinging -55 -> +42 -> -30 deg/s with the error
        // barely moving (the cycle survived at half damping). The floor should
        // govern only the ERROR term (trim authority); the rate feedback is the
        // ANTI-CYCLE mechanism and must stay at full strength through the turn.
        float yawRateFb = Mathf.Abs(yawAuth) >= YawBankTurnMinAuth - 1e-3f
            ? yawRate // floored (bank turn): full-strength rate damping
            : yawRate * yawAuth; // open gate: scaled as before
        float yawCmd = RateDampedPi(ref _yawInt, ref _yawLastCmd,
            yawErr, yawRateFb, dt, YawKp * sched, YawKi * schedKi, YawKd * sched,
            MaxCommandDeg, CommandRateDegPerSec);
        // CONE-ENTRY YAW-RATE COUNTER: while the window is active and the yaw
        // rate is alive, the counter REPLACES the yaw command (the nose stops
        // swinging instead of carrying past the crosshair).
        if (cancelActive && !float.IsNaN(_coneEntryCancelYaw) && Mathf.Abs(yawRate) > 1e-2f)
            yawCmd = _coneEntryCancelYaw;

        // Relay overrides (offline tuner auto-tune) win over the PID outputs.
        if (!float.IsNaN(_relayPitchCmd)) pitchCmd = _relayPitchCmd;
        if (!float.IsNaN(_relayRollCmd)) rollCmd = _relayRollCmd;
        if (!float.IsNaN(_relayYawCmd)) yawCmd = _relayYawCmd;

        LastPitchCmdDeg = pitchCmd;
        LastRollCmdDeg = rollCmd;
        LastYawCmdDeg = yawCmd;

        // In-game yaw debug for banked turns (see LogYawBankTurnDebug): logs
        // the heading error, rudder command, yaw rate, gate authority, and
        // integral every 0.05 s while the bank is past the gate cutoff.
        LogYawBankTurnDebug(yawErr, yawCmd, yawRate, yawAuth, bankMag, dt);

        // In-game pitch debug monitor (see LogPitchDebug): logs the pitch
        // error, command, integral state, G, and rate every 0.25 s.
        LogPitchDebug(pitchErr, pitchCmd, pitchRate, fm.LoadFactorG, pitchAuth, dt);

        RouteCommands(rig);
    }

    /// <summary>The output rate limit on each axis's command (deg/s): stops a
    /// saturated double-integrator plant from being driven into a limit cycle.
    /// Kept writable for the offline step-probe tuner; not part of the normal
    /// tuning surface (the nine PID gains above are).</summary>
    [Export] public float CommandRateDegPerSec { get; set; } = 180f;

    /// <summary>Project <paramref name="aim"/> onto the plane normal to
    /// <paramref name="axisRef"/> and return the signed angle (deg) from
    /// <paramref name="bodyRef"/> to the projection, measured about
    /// <paramref name="axisRef"/> (right-hand rule about +axisRef). Returns 0
    /// when either in-plane vector degenerates (the aim lies along the axis).
    /// This is the one geometric primitive all three axes are built from —
    /// each axis just picks a different (reference, plane-normal) pair.</summary>
    private static float SignedProjectionAngle(Vector3 aim, Vector3 axisRef, Vector3 bodyRef, float maxDeg)
    {
        Vector3 inPlane = aim - axisRef * aim.Dot(axisRef);
        if (inPlane.LengthSquared() < 1e-8f) return 0f;
        Vector3 refPlane = bodyRef - axisRef * bodyRef.Dot(axisRef);
        if (refPlane.LengthSquared() < 1e-8f) return 0f;
        float sinPart = refPlane.Cross(inPlane).Dot(axisRef);
        float cosPart = refPlane.Dot(inPlane);
        float deg = Mathf.RadToDeg(Mathf.Atan2(sinPart, cosPart));
        // Beyond ±maxDeg the target is unreachable by this axis (e.g. the aim
        // behind/beside the nose for roll): taper back so the demand doesn't
        // wrap around.
        if (Mathf.Abs(deg) > maxDeg) deg = Mathf.Sign(deg) * (2f * maxDeg - Mathf.Abs(deg));
        return Mathf.Clamp(deg, -maxDeg, maxDeg);
    }

    /// <summary>
    /// A rate-damped PID step, stable on a pitch/roll double integrator with a
    /// servo delay: clamped integral (anti-windup) + a damping term on the LIVE
    /// angular rate (smooth, physically real — no noisy error differentiation to
    /// limit-cycle) + a rate-limited output. Returns the clamped command (deg).
    /// </summary>
    private static float RateDampedPi(ref float integral, ref float lastCmd,
        float errDeg, float rateDegPerSec, float dt, float kp, float ki, float kd,
        float maxOut, float rateLimit)
    {
        // Conditional integration (anti-windup): the integral only accumulates
        // while the command is NOT saturated OR the error would reduce the
        // saturation.
        float rawOut = kp * errDeg + ki * integral - kd * rateDegPerSec;
        bool saturated = rawOut > maxOut || rawOut < -maxOut;
        bool wouldRelieve = errDeg * Mathf.Sign(rawOut) < 0f;
        if (!saturated || wouldRelieve)
            integral += errDeg * dt;

        // BACK-OFF ANTI-WINDUP: even when NOT saturated, an integral that has
        // grown large enough to DRIVE the command toward the limit keeps
        // winding up (the error is still large, so the conditional above keeps
        // integrating) — and when the aircraft finally catches up the command
        // overshoots and the axis rings. Bleed the integral back whenever its
        // contribution exceeds 80% of the limit AND the error is not actively
        // relieving it, so the integrator can't store up overshoot.
        float intLimit = ki > 1e-3f ? maxOut / ki : maxOut; // ki·integral ∈ [−maxOut, maxOut]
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

        if (rateLimit > 0f && !float.IsNaN(lastCmd))
            outDeg = Mathf.MoveToward(lastCmd, outDeg, rateLimit * dt);
        lastCmd = outDeg;
        return outDeg;
    }

    // ======================================================================
    // Command routing → control surfaces
    // ======================================================================

    /// <summary>Send the pitch/roll/yaw commands to every mapped surface on the
    /// rig. Per-axis stick override: an axis whose stick keys are held is driven
    /// to the stick's deflection instead of the PID's command; the other axes
    /// use the PID commands as usual.</summary>
    private void RouteCommands(AirplaneRig rig)
    {
        // Open-loop plant probe: when set, the PID routing is skipped entirely
        // and RouteCommandsForProbe owns the surfaces (measures raw authority).
        if (_probeBypassRouting) return;

        // Per-axis command sources (stick override wins per axis).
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
                        // Rudder: the sign is handled entirely by EffectSign.
                        cmd = yawCmd * s.EffectSign;
                        break;
                    default:
                        continue; // not a pilot-mapped surface
                }
                airfoil.SetSurfaceTarget(i, cmd);
            }
        }
    }

    /// <summary>
    /// TEMP: drive ONE surface type directly to a fixed deflection for an
    /// open-loop plant measurement (bypasses the PID).
    /// </summary>
    public void RouteCommandsForProbe(AirplaneRig rig, ControlSurfaceKind kind, float deflectionDeg)
    {
        _probeBypassRouting = true; // suppress the PID routing while probing
        foreach (var airfoil in rig.Airfoils)
        {
            var surfaces = airfoil.Surfaces;
            if (surfaces == null) continue;
            for (int i = 0; i < surfaces.Length; i++)
                if (surfaces[i] != null && surfaces[i].Kind == kind)
                    airfoil.SetSurfaceTarget(i, deflectionDeg);
        }
    }

    /// <summary>Zero all mapped surface targets (used on disengage).</summary>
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
}
