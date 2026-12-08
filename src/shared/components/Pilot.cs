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
 /// FLIGHT CONTROL (the "Pilot" part): a two-loop CASCADE that flies the
 /// aircraft toward <see cref="DesiredDirection"/> — the direction the player's
 /// mouse is indicating (the client pushes the camera look direction here each
 /// frame).
 ///   * OUTER (slow): the velocity-direction error sets two attitude targets —
 ///     the pitch attitude (seeded by a feedforward trim AoA whose lift equals
 ///     weight) and the bank angle.
 ///   * INNER (fast): rate-damped PIs hold the actual pitch + bank at those
 ///     targets by deflecting the elevator + ailerons. The damping acts on the
 ///     live angular rate (stable, no noisy error derivative), and the integral
 ///     winds up to the steady elevator TRIM — which is what lets a cambered-wing
 ///     + tail-behind-the-CG aircraft hold level instead of stalling.
 /// The commands are routed to every <see cref="AirfoilControlSurface"/> mapped to
 /// <c>PilotAxis.Pitch</c> / <c>PilotAxis.Roll</c> / <c>PilotAxis.Yaw</c> (via each
 /// surface's <c>EffectSign</c> + the aileron wing-side sign). The actual surfaces
 /// move toward the command at their servo rate (the ESC rate limit) — the Pilot
 /// only sets targets, the airfoils actuate.
///
/// The controller disengages on the ground and below ~3 m/s (nothing to steer
/// with); integrators reset on disengage to avoid a kick on re-engage.
///
/// Runs on the CLIENT and in the headless fly-test (any non-server mode); the
/// headless server only reads <see cref="Stats"/>.
/// </summary>
[GlobalClass]
public partial class Pilot : VehicleComponent
{
    // ======================================================================
    // Flight-control configuration (all inspector-editable)
    // ======================================================================

    /// <summary>Master switch for the autopilot. The client also disables it when not in game.</summary>
    [Export] public bool Enabled { get; set; } = true;

    // INNER attitude loops: rate-damped PIs that hold the ACTUAL pitch attitude
    // and bank at the targets derived DIRECTLY from the aim (no outer loop) by
    // deflecting the elevator + ailerons.
    // The damping term acts on the aircraft's actual angular RATE (ω) — smooth and
    // physically real — which is what stabilizes the pitch/roll double integrator
    // and prevents the ±saturation limit cycle a noisy error-derivative would
    // cause. The integral winds up to the steady elevator TRIM (the tail's
    // downforce), which is what lets a cambered-wing + tail-behind-the-CG aircraft
    // hold level instead of pitching into a stall.
    [ExportGroup("Inner pitch (deg elevator / deg error, Kd per deg/s rate)")]
    [Export] public float PitchKp { get; set; } = 0.6f;
    [Export] public float PitchKi { get; set; } = 0.15f;
    [Export] public float PitchKd { get; set; } = 0.5f;

    /// <summary>Trim offset (deg) added to the pitch TARGET. The airframe's
    /// steady-state trim AoA means the nose rests a few degrees off the aim;
    /// this nudges the target so the resting point lands ON the crosshair.
    /// Positive = nose rides higher (aim → higher target). 0 = no offset.</summary>
    [Export] public float PitchTrimOffsetDeg { get; set; } = 0f;

    [ExportGroup("G limit")]

    /// <summary>The pitch-axis G limit (g): the ceiling on the commanded G.
    /// 9 = fighter-jet limit.</summary>
    [Export] public float MaxPitchG { get; set; } = 9f;

    /// <summary>Internal: extra rate damping (deg per deg/s) per g over the
    /// limit — how the G limit is enforced inside the PID. Not exposed.</summary>
    private const float GLimitKdPerG = 1.0f;

    [ExportGroup("Inner roll (deg aileron / deg error, Kd per deg/s rate)")]
    [Export] public float RollKp { get; set; } = 1.2f;
    [Export] public float RollKi { get; set; } = 0.15f;
    [Export] public float RollKd { get; set; } = 0.6f;

    // INNER yaw (rudder) loop: a rate-damped PI that holds the actual HEADING at
    // the desired direction's horizontal heading by deflecting the rudder. The
    // rudder's side force acts behind the CG and yaws the aircraft. Damping acts
    // on the live yaw rate (ω_y).
    [ExportGroup("Inner yaw (deg rudder / deg error, Kd per deg/s rate)")]
    [Export] public float YawKp { get; set; } = 1.0f;
    [Export] public float YawKi { get; set; } = 0.1f;
    [Export] public float YawKd { get; set; } = 0.6f;

    /// <summary>Hard clamp on each inner-loop output (deg).</summary>
    [Export] public float MaxCommandDeg { get; set; } = 25f;

    /// <summary>Rate limit on the inner-loop output (deg/s) — stops a saturated
    /// double-integrator plant from being driven into a limit cycle.</summary>
    [Export] public float CommandRateDegPerSec { get; set; } = 120f;

    /// <summary>Max commanded bank (deg).</summary>
    [Export] public float MaxBankDeg { get; set; } = 45f;

    /// <summary>Max commanded aim elevation (deg) — the ceiling on the pitch
    /// target the nose is driven to (guards against a near-vertical aim).</summary>
    [Export] public float MaxAimElevDeg { get; set; } = 60f;

    /// <summary>Bank commanded per deg of lateral aim error (deg of bank per deg
    /// of error). The bank target = this × the heading error to the aim, clamped
    /// to MaxBankDeg. 3.5° of bank per ° of error: a 17° error → full 60° bank.</summary>
    [Export] public float BankPerDegErr { get; set; } = 3.5f;

    // --- Per-axis inversion (testing) -----------------------------------------
    // Quick editor checkboxes to flip a command's sign while you're figuring out
    // which way each surface should move. They multiply that axis's routed command
    // by −1, AFTER the per-surface EffectSign / wing-side sign, so you can sanity
    // check the visual deflection of each axis in isolation. Default off (normal).
    [ExportGroup("Axis inversion (testing)")]
    /// <summary>Testing: flip the pitch command (elevator) sign.</summary>
    [Export] public bool InvertPitch { get; set; } = false;

    /// <summary>Testing: flip the roll command (aileron) sign.</summary>
    [Export] public bool InvertRoll { get; set; } = false;

    /// <summary>Testing: flip the yaw command (rudder) sign.</summary>
    [Export] public bool InvertYaw { get; set; } = false;

    // --- HUD & camera (per-aircraft, editor-tunable) -------------------------
    // These used to be project settings; they now live on the Pilot so every
    // aircraft type carries its own values in its scene (f5e.tscn etc.). The
    // CameraRig and HudSprites read them from the local aircraft's Pilot each
    // frame.
    [ExportGroup("HUD & camera")]

    /// <summary>The crosshair sprite's TEXTURE, assignable in the editor from the
    /// Pilot's inspector (per-aircraft HUD art). When set, HudSprites uses it
    /// instead of the built-in asset — this is how you center/replace the
    /// crosshair without touching code. Empty (default) = use the built-in
    /// asset at res://assets/hud/crosshair.png.</summary>
    [Export] public Texture2D CrosshairTexture { get; set; }

    /// <summary>The heading-indicator sprite's TEXTURE, assignable in the editor
    /// from the Pilot's inspector. When set, HudSprites uses it instead of the
    /// built-in asset. Empty (default) = use res://assets/hud/heading.png.</summary>
    [Export] public Texture2D HeadingTexture { get; set; }

    /// <summary>Scale multiplier on the crosshair sprite (1 = native texture
    /// size). Read by HudSprites for the local aircraft.</summary>
    [Export] public float CrosshairScale { get; set; } = 1f;

    /// <summary>Scale multiplier on the heading-indicator sprite (1 = native
    /// texture size). Read by HudSprites for the local aircraft.</summary>
    [Export] public float HeadingScale { get; set; } = 1f;

    /// <summary>How far ABOVE the plane the camera's orbit pivot sits (m). The
    /// camera rises with it — a higher view over the nose. Read by CameraRig.</summary>
    [Export] public float PivotUp { get; set; } = 3f;

    /// <summary>How far BEHIND the plane the camera's orbit pivot sits (m). The
    /// camera comes back with it — a pulled-back chase view. Read by
    /// CameraRig.</summary>
    [Export] public float PivotBack { get; set; } = 3f;

    // --- Speed response curve ---------------------------------------------------
    // Editor-editable graph that scales control response against aircraft speed:
    // X = speed (m/s), Y = response as a FRACTION (1 = 100%, the full PID
    // command; 0.5 = half authority; 2 = double authority). All three axes
    // share one curve. A null curve means fixed gains (factor 1 at every speed).
    [ExportGroup("Speed response curve")]

    /// <summary>Response multiplier vs speed (X = m/s, Y = fraction, 1 = 100%).
    /// Null = fixed gains. Sampled in RouteCommands and applied to every
    /// command (PID or manual stick).</summary>
    [Export] public Curve ResponseCurve { get; set; }

    /// <summary>Upper clamp on the curve factor — guards against an extreme
    /// editor value over-controlling the surfaces. Default 4 (= 400%).</summary>
    [Export] public float ResponseMaxFactor { get; set; } = 4f;

    /// <summary>Lower clamp on the curve factor — keeps a little authority even
    /// if the curve dips to 0 at some speed. Default 0.</summary>
    [Export] public float ResponseMinFactor { get; set; } = 0f;

    // --- Live input / telemetry ---------------------------------------------

    /// <summary>
    /// The world direction the aircraft should fly (unit vector, any magnitude is
    /// normalized). Set by the client from the mouse aim, or by tests.
    /// </summary>
    public Vector3 DesiredDirection { get; private set; } = Vector3.Right;

    /// <summary>True once a desired direction has been supplied this session.</summary>
    public bool HasDesired { get; private set; }

    /// <summary>Last commanded pitch deflection (deg, for the HUD).</summary>
    public float LastPitchCmdDeg { get; private set; }

    /// <summary>Last commanded roll deflection (deg, for the HUD).</summary>
    public float LastRollCmdDeg { get; private set; }

    /// <summary>Last commanded yaw (rudder) deflection (deg, for the HUD).</summary>
    public float LastYawCmdDeg { get; private set; }

    /// <summary>Live G-command target (g) the pitch loop is driving toward
    /// (1 = level, up to MaxPitchG). For the HUD / telemetry.</summary>
    public float LastPitchGCmdG { get; private set; } = 0f;

    /// <summary>Live G-command pitch-target offset (deg of extra AoA). For
    /// debug / telemetry.</summary>
    public float LastPitchGOffsetDeg { get; private set; } = 0f;

    /// <summary>The lateral (heading) aim error the bank target is computed
    /// from (deg, + = aim left). For the HUD / telemetry.</summary>
    public float LastLateralErrDeg { get; private set; }

    /// <summary>True while the controller is actively driving surfaces.</summary>
    public bool Engaged { get; private set; }

    /// <summary>Set the desired flight direction (world space).</summary>
    public void SetDesiredDirection(Vector3 dirWorld)
    {
        if (dirWorld.LengthSquared() < 1e-8f) return;
        DesiredDirection = dirWorld.Normalized();
        HasDesired = true;
    }

    // --- Manual stick override (WASDQE) --------------------------------------
    // PER-AXIS: each key group overrides ONLY its own axis. While W/S is held,
    // the elevator is driven to its full deflection and the PID's pitch output
    // is bypassed — but the ailerons/rudder keep flying the mouse aim as usual.
    // Pressing A on top of a held W adds a max roll WHILE the aircraft keeps
    // pitching; releasing W hands the pitch axis back to the PID. Each axis
    // tracks its own held state, so an axis that was never touched keeps its
    // clean PID state (no reset kick).
    private enum StickAxis { Pitch, Roll, Yaw }

    private bool _stickPitchActive, _stickRollActive, _stickYawActive;
    private float _stickPitch, _stickRoll, _stickYaw;

    /// <summary>Response multiplier (fraction of the PID command) sampled from
    /// <see cref="ResponseCurve"/> at the current speed; applied to every
    /// command in RouteCommands. 1 = fixed gains.</summary>
    private float _responseFactor = 1f;

    /// <summary>Sample the speed response curve at the given speed (m/s).
    /// Returns 1 when no curve is set. Clamped to [ResponseMinFactor,
    /// ResponseMaxFactor].</summary>
    private float SampleResponseFactor(float speed)
    {
        if (ResponseCurve == null || ResponseCurve.PointCount < 2) return 1f;
        // Widen the curve's domain/value range only if it cannot hold the
        // mapping (same binding clamp caveat as AirfoilPolar); the editor-
        // managed range is otherwise kept.
        if (ResponseCurve.MinDomain > 0f) ResponseCurve.MinDomain = 0f;
        if (ResponseCurve.MaxValue < ResponseMaxFactor) ResponseCurve.MaxValue = ResponseMaxFactor;
        if (ResponseCurve.MinValue > ResponseMinFactor) ResponseCurve.MinValue = ResponseMinFactor;
        float y = ResponseCurve.Sample(Mathf.Max(speed, 0f));
        return Mathf.Clamp(y, ResponseMinFactor, ResponseMaxFactor);
    }

    /// <summary>True while any manual stick override is active.</summary>
    public bool StickOverrideActive => _stickPitchActive || _stickRollActive || _stickYawActive;

    /// <summary>
    /// Drive the control surfaces directly for one frame, as if the stick were
    /// pushed to its stops: <paramref name="pitchCmdDeg"/>/&gt;0 = nose up,
    /// <paramref name="rollCmdDeg"/>&gt;0 = roll left, <paramref name="yawCmdDeg"/>&gt;0
    /// = nose left. Any nonzero value latches the override; the PID is bypassed
    /// until <see cref="EndStickOverride"/> (or the keys are released and the
    /// override decays).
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
            case StickAxis.Pitch:
                _pitchInt = 0f;
                _pitchLastCmd = float.NaN;
                break;
            case StickAxis.Roll:
                _rollInt = 0f;
                _rollLastCmd = float.NaN;
                break;
            case StickAxis.Yaw:
                _yawInt = 0f;
                _yawLastCmd = float.NaN;
                break;
        }
    }

    // ======================================================================
    // Node lifecycle
    // ======================================================================

    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.Pilot;
        EnsureDefaults();
        base._Ready();
    }

    /// <summary>
    /// The camera anchor node (a bare Node3D at the pilot's head/eye position).
    /// Cameras can be parented to it, or target <c>GlobalPosition</c>.
    /// </summary>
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
    // Control law (per frame, non-server) — a two-loop CASCADE
    // ======================================================================
    //
    // The classic reason a single flight-path PID stalls a cambered-wing +
    // tail-behind-the-CG aircraft: holding level needs a steady elevator TRIM
    // (the tail's downforce), but a flight-path controller only reacts to
    // velocity-direction error, which is zero in level flight, so it can never
    // wind that trim up. The fix is a cascade:
    //
    //   OUTER (slow): the velocity-direction error sets two attitude TARGETS —
    //     the angle of attack (lift needed to hold the flight path) and the bank
    //     angle (turn rate). A feedforward term seeds the AoA target at the AoA
    //     whose lift equals weight, so the trim is present from the first frame.
    //   INNER (fast): two PIDs hold the ACTUAL AoA and ACTUAL bank at those
    //     targets by deflecting the elevator + ailerons. The AoA loop's integral
    //     winds up to exactly the steady trim deflection — that is what lets the
    //     aircraft hold level instead of pitching into a stall. A third PID holds
    //     the HEADING at the desired direction's heading by deflecting the rudder
    //     (its side force acts behind the CG), keeping the nose on the commanded
    //     heading while bank does the turning.
    //
    // AoA, bank and heading are fast, direct aerodynamic states (unlike attitude,
    // which is a double integrator of the surface deflection), so the inner loops
    // are well-conditioned and don't limit-cycle.

    // Inner-loop state (per axis: clamped integral + last emitted command for the
    // output rate limit). The damping term uses the LIVE angular rate (no stored
    // derivative state), so there's no noisy error-differentiation to limit-cycle.
    private float _pitchInt, _rollInt, _yawInt;
    private float _pitchLastCmd = float.NaN, _rollLastCmd = float.NaN, _yawLastCmd = float.NaN;
    // Open-loop plant probe: when true, RouteCommands skips the PID routing.
    private bool _probeBypassRouting;
    private void ResetPid()
    {
        _pitchInt = _rollInt = _yawInt = 0f;
        _pitchLastCmd = _rollLastCmd = _yawLastCmd = float.NaN;
    }

    public override void _Process(double delta)
    {
        // The headless server only reads stats; editor never _Process-es.
        if (Vehicles.IsServer) return;

        var rig = Host as AirplaneRig;
        if (rig == null) return;
        var fm = rig.GetNodeOrNull<FlightModel>("FlightModel");
        if (fm == null) return;

        // MANUAL STICK OVERRIDE (WASDQE), PER AXIS: each key group overrides ONLY
        // its own axis — the surface on that axis is driven straight to the stick's
        // full deflection (PID bypassed for that axis only). The OTHER axes keep
        // flying the mouse aim through the normal PID path, so pressing A on top
        // of a held W adds a max roll WHILE the aircraft keeps pitching, and so
        // on for every combination. Releasing a key's group hands that axis back
        // to the PID (fresh state); the axes that were never touched keep their
        // state. The override also works when the pilot would otherwise disengage
        // (no mouse aim / slow / grounded): the stick axes are driven regardless.
        float speed = fm.Velocity.Length();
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
        var airfoils = rig.Airfoils;
        if (airfoils.Count == 0) return;

        // --- SPEED RESPONSE CURVE ---------------------------------------------
        // Sample the editor graph at the current speed: X = speed (m/s),
        // Y = response fraction (1 = 100% of the PID command). The factor is
        // applied to every command in RouteCommands (PID and manual stick alike).
        _responseFactor = SampleResponseFactor(speed);

        // Pitch target: the aim's own WORLD ELEVATION. The nose points exactly at
        // the aim's elevation above the horizon (the YAW loop points the nose's
        // heading at the aim's heading — together they put the nose ON the aim).
        // NOT the error vector's direction (atan2 of the error would saturate
        // near ±90° for any nonzero error and the inner loop would limit-cycle
        // chasing a saturated target).
        float aimElev = Mathf.Asin(Mathf.Clamp(DesiredDirection.Y, -1f, 1f));
        float pitchTarget = Mathf.Clamp(Mathf.RadToDeg(aimElev) + PitchTrimOffsetDeg,
            -MaxAimElevDeg, MaxAimElevDeg);

        // --- BANK: bank INTO the lateral aim error -----------------------------
        // Lateral (heading) error: the difference between the aim's heading and
        // the heading the loops steer — the NOSE's heading (the guns fire along
        // it, so the nose must sit on the aim). Wrapped to (−180, 180] — NOT the
        // angle of the error vector (which would be ~90° for a purely lateral
        // error). The bank target is the error scaled into a commanded bank
        // (sign: +Z = left, so a positive error commands a LEFT bank), clamped
        // to the max bank. A pure P: no integrator, no coordination band.
        float aimHeading = Mathf.Atan2(DesiredDirection.Z, DesiredDirection.X);
        float steerHeading = Mathf.Atan2(fm.Attitude.X.Z, fm.Attitude.X.X);  // the NOSE (body +X)
        float lateralErr = Mathf.RadToDeg(Mathf.Wrap(aimHeading - steerHeading, -Mathf.Pi, Mathf.Pi));
        LastLateralErrDeg = lateralErr;

        Vector3 eul = fm.Attitude.GetEuler();
        float pitchActual = Mathf.RadToDeg(eul.Z);   // +Z euler = nose up
        float bankActual = Mathf.RadToDeg(eul.X);    // +X euler = left wing down (roll)

        // Bank target: the lateral error turned into bank (deg of bank per deg
        // of error), clamped to the max bank. The sign matches the error: aim
        // left (+Z = left) → positive lateral error → left bank.
        float bankTarget = Mathf.Clamp(BankPerDegErr * lateralErr, -MaxBankDeg, MaxBankDeg);

        // --- INNER: rate-damped PI on pitch attitude + bank + heading -------
        // AXIS MAPPING (verified against the FlightModel's own integration for
        // this body frame, +X forward / +Y up / +Z left):
        //   PITCH (nose up) = rotation about the lateral +Z axis -> eul.Z, rate omega.Z
        //   ROLL  (left wing down) = rotation about the forward +X axis -> eul.X, rate omega.X
        //   YAW   (nose right) = rotation about the vertical +Y axis -> eul.Y, rate omega.Y
        // (Godot's GetEuler() labels the X-rotation "pitch" and the Z-rotation
        // "roll" per the CAMERA convention, which is the OPPOSITE of this
        // forward-is-X body frame — reading them naively cross-wires the loops.)

        // Angular rates (deg/s) — the live damping terms (no error differentiation).
        Vector3 omega = fm.AngularVelocity;
        float pitchRate = Mathf.RadToDeg(omega.Z);   // rotation about +Z (lateral)
        float bankRate = Mathf.RadToDeg(omega.X);    // rotation about +X (forward)

        // --- INNER: rate-damped PI on pitch attitude -------------------------
        // G LIMIT: the measured load factor is fed back into the damping term.
        // As the wings load up toward MaxPitchG the added damping resists further
        // pull, so the commanded G rides the ceiling instead of exceeding it.
        // MaxPitchG is the ONLY G control — there is no separate G-command loop.
        float gOver = Mathf.Max(fm.LoadFactorG - (MaxPitchG - 1f), 0f);
        float pitchKdEff = PitchKd + gOver * GLimitKdPerG;
        float pitchErrNow = pitchTarget - pitchActual;
        LastPitchCmdDeg = RateDampedPi(ref _pitchInt, ref _pitchLastCmd,
            pitchErrNow, pitchRate, dt, PitchKp, PitchKi, pitchKdEff,
            MaxCommandDeg, CommandRateDegPerSec);
        LastPitchGCmdG = fm.LoadFactorG; // HUD shows the actual G
        LastPitchGOffsetDeg = 0f;

        LastRollCmdDeg = RateDampedPi(ref _rollInt, ref _rollLastCmd,
            bankTarget - bankActual, bankRate, dt, RollKp, RollKi, RollKd,
            MaxCommandDeg, CommandRateDegPerSec);

        // --- YAW: hold the heading at the desired direction's heading --------
        // The heading target is the horizontal heading of DesiredDirection (the
        // rudder's job is to keep the nose on the commanded heading; bank/roll
        // does the turning, this is the weathervane + trim). The ACTUAL heading
        // is the aircraft's forward vector (body +X, the nose) projected onto the
        // horizontal plane — robust to bank/pitch, and unambiguous (no reliance
        // on the euler axis convention). The error is wrapped to (−π, π] so it
        // never jumps across ±180°.
        Vector3 fwd = fm.Attitude.X;   // body +X in world space (the nose direction)
        float headingTarget = Mathf.Atan2(DesiredDirection.Z, DesiredDirection.X);
        float headingActual = Mathf.Atan2(fwd.Z, fwd.X);
        float headingErr = Mathf.Wrap(headingTarget - headingActual, -Mathf.Pi, Mathf.Pi);
        float yawRate = Mathf.RadToDeg(omega.Y);   // body-frame yaw rate (rotation about +Y up)

        LastYawCmdDeg = RateDampedPi(ref _yawInt, ref _yawLastCmd,
            Mathf.RadToDeg(headingErr), yawRate, dt, YawKp, YawKi, YawKd,
            MaxCommandDeg, CommandRateDegPerSec);

        RouteCommands(rig);
    }

    /// <summary>
    /// A rate-damped PI step, stable on a pitch/roll double integrator with a
    /// servo delay: clamped integral (anti-windup) + a damping term on the LIVE
    /// angular rate (smooth, physically real — no noisy error differentiation to
    /// limit-cycle) + a rate-limited output. Returns the clamped command (deg).
    ///
    /// The integral is clamped so that its CONTRIBUTION (ki·integral) is bounded
    /// by maxOut — i.e. integral ∈ [−maxOut/ki, +maxOut/ki]. This is what lets
    /// the integral wind up to the steady TRIM deflection (the tail's downforce
    /// for a cambered wing): without it the integral is capped too low to ever
    /// supply the trim and the aircraft settles at the wrong attitude (a dive).
    /// </summary>
    private static float RateDampedPi(ref float integral, ref float lastCmd,
        float errDeg, float rateDegPerSec, float dt, float kp, float ki, float kd,
        float maxOut, float rateLimit)
    {
        // Conditional integration (anti-windup): the integral only accumulates
        // while the command is NOT saturated OR the error would reduce the
        // saturation. Without this, a step input winds the integral up to its
        // clamp while the error is large, and the overshoot lingers long after
        // the command has come back off the rail.
        float rawOut = kp * errDeg + ki * integral - kd * rateDegPerSec;
        bool saturated = rawOut > maxOut || rawOut < -maxOut;
        bool wouldRelieve = errDeg * Mathf.Sign(rawOut) < 0f; // error would pull output back
        if (!saturated || wouldRelieve)
            integral += errDeg * dt;
        float intLimit = ki > 1e-3f ? maxOut / ki : maxOut; // ki·integral ∈ [−maxOut, maxOut]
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

    /// <summary>Send the pitch/roll commands to every mapped surface on the rig.
    /// Per-axis stick override: an axis whose stick keys are held is driven to
    /// the stick's full deflection instead of the PID's command; the other axes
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

        // Speed response curve: scale every command (PID OR manual stick) by
        // the factor sampled from ResponseCurve at the current speed, so you
        // can shape control response against speed from the editor (1 = 100%,
        // 0.5 = half authority, 2 = double). Factor 1 when no curve is set.
        pitchCmd *= _responseFactor;
        rollCmd *= _responseFactor;
        yawCmd *= _responseFactor;

        // Per-axis inversion (testing): flips the routed command sign so you
        // can check each surface's visual deflection in isolation.
        float invPitch = InvertPitch ? -1f : 1f;
        float invRoll = InvertRoll ? -1f : 1f;
        float invYaw = InvertYaw ? -1f : 1f;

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
                        // Stick override (W/S held): drive to the stick's full
                        // deflection instead of the PID's pitch command.
                        cmd = pitchCmd * s.EffectSign * invPitch;
                        break;
                    case ControlAxis.Roll:
                        float rollSign = s.AileronSignOverride != 0f
                            ? Mathf.Sign(s.AileronSignOverride)
                            : latSign;
                        cmd = rollCmd * rollSign * s.EffectSign * invRoll;
                        break;
                    case ControlAxis.Yaw:
                        // Rudder: the sign is handled entirely by EffectSign. A
                        // fin whose normal points RIGHT (−Z) uses +1: a positive
                        // deflection pushes the tail right and yaws the nose left
                        // (the pilot's positive command). No wing-side auto sign —
                        // there is only one fin.
                        cmd = yawCmd * s.EffectSign * invYaw;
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
    /// open-loop plant measurement (bypasses inversion and PID).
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
