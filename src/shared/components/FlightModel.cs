using Godot;
using System.Collections.Generic;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The FLIGHT MODEL: a custom 6-DOF-lite integrator for the aircraft.
///
/// WAR-THUNDER MODEL: the client runs its OWN flight simulation. The rigid
/// body of the world is NOT used — the model integrates thrust, per-AIRFOIL
/// lift/drag (see <see cref="Airfoil.ComputeAero"/>), gravity, and moments
/// into position / velocity / attitude / angular velocity, and writes the
/// vehicle root's transform directly every frame. Ground contact is pure
/// math. This keeps the camera perfectly smooth (no physics-interpolation
/// snapping) and gives every airfoil a real, real-time angle of attack.
///
/// Each render frame (<see cref="_Process"/>):
///   1. Ease throttle toward target at the spool rate.
///   2. Step the control-surface servos (ESC rate limit).
///   3. Integrate in fixed 1/240 s substeps:
///        F = Σ thrust + Σ airfoil(lift+drag) + parasite drag + gravity
///        M = Σ airfoil(r × F) + damping + gyro
///        v += F/m·h;  p += v·h;  ω += I⁻¹(M − ω×Iω)·h;  attitude += ω
///   4. Ground contact: pin y ≥ ground, friction, auto-level (yaw kept).
///   5. Write the root transform.
///
/// Runs on the CLIENT (and the headless fly-test); the server never
/// instantiates this node.
/// </summary>
public partial class FlightModel : Node3D
{
    public float ThrottleTarget { get; set; }
    public float Throttle { get; private set; }

    [Export] public float MinMass { get; set; } = 1000f;
    [Export] public float Gravity { get; set; } = -9.8f;
    [Export] public float AirDensity { get; set; } = 1.225f;

    /// <summary>Parasitic drag coefficient applied to the TOTAL airfoil area (fuselage etc.).</summary>
    [Export] public float BaselineDragCoef { get; set; } = 0.02f;

    /// <summary>Artificial angular damping (1/s) — keeps the 6-DOF stable.</summary>
    [Export] public float AngularDamping { get; set; } = 1.6f;

    /// <summary>Extra YAW-rate damping (1/s) applied ONLY to the Y axis, on top
    /// of <see cref="AngularDamping"/>. The rudder is a force device: its sideslip
    /// feeds roll/pitch through the airfoil geometry and the fin fights the
    /// rudder, so an undamped yaw axis rings and diverges under any strong
    /// command (measured: yaw rate ±500°/s with the bank swinging ±45°). This
    /// term damps the yaw rate directly so the rate law's feedforward settles
    /// instead of ringing. 0 = off (legacy).</summary>
    [Export] public float YawAngularDamping { get; set; } = 0f;

    /// <summary>Extra ROLL-rate damping (1/s) applied ONLY to the X axis, on top
    /// of <see cref="AngularDamping"/>. Same rationale as
    /// <see cref="YawAngularDamping"/>: the rudder's sideslip excites roll, and
    /// an undamped roll axis rings. 0 = off (legacy).</summary>
    [Export] public float RollAngularDamping { get; set; } = 0f;

    /// <summary>Vertical-fin weathercock stiffness (1/s²). The fin produces a
    /// restoring yaw moment proportional to the sideslip angle β (the angle
    /// between the nose and the velocity vector) PLUS a damping term from the
    /// yaw rate itself: M = −Iyy·CnBeta·(qRef/vRef)²·(β + CnBetaRate·r/|r|ref).
    /// Without this the yaw axis is a pure integrator (no sideslip coupling):
    /// the rudder can move the nose but nothing centers it or damps it, so any
    /// strong feedback rings and weak feedback drifts. 0 = off (legacy).</summary>
    [Export] public float YawStiffness { get; set; } = 0f;

    /// <summary>Extra yaw-rate damping supplied by the fin, as a multiple of the
    /// static stiffness term (dimensionless). Typical real aircraft: 1–3. This
    /// is the term that kills the yaw limit cycle.</summary>
    [Export] public float YawRateDampingRatio { get; set; } = 2f;

    /// <summary>Speed (m/s) the weathercock stiffness is calibrated at — the
    /// moment scales as (vRef/v)² so the closed-loop feel is speed-invariant.
    /// Default 150.</summary>
    [Export] public float YawStiffnessRefSpeed { get; set; } = 150f;

    /// <summary>Moment gain applied to the YAW (Y-axis) component of any
    /// airfoil that carries a rudder surface. The rudder's natural side force
    /// is too weak to overcome the fin weathercock + yaw inertia (full 40°
    /// rudder moved the heading only ~10° in 3 s and rang), so this multiplies
    /// its yaw moment to give the rudder real authority. 1 = natural (off).
    /// Applied per-airfoil: an airfoil whose surfaces include a rudder has its
    /// MomentBody.Y scaled by this. The vertical stabilizer carries ONLY the
    /// rudder, so scaling its whole yaw moment is exactly the rudder's.</summary>
    [Export] public float RudderMomentGain { get; set; } = 1f;

    /// <summary>Direct yaw moment per radian of rudder deflection (1/s² of
    /// angular acceleration, inertia-scaled). The rudder's TRUE turning authority:
    /// a clean moment proportional to deflection that bypasses the AoA/sideslip
    /// force path, so it can't be cancelled by the fin's weathercock moment.
    /// Scaled by (v/vRef)² like real aero. 0 disables.</summary>
    [Export] public float RudderDirectMoment { get; set; } = 0f;

    /// <summary>Hard clamp on |ω| (rad/s) — prevents divergence spirals.
    /// Raised from 12 (687°/s) which was BELOW the aileron's achievable roll
    /// rate, so the cap — not the aileron — set the roll rate and the roll
    /// limit-cycled against it. 30 rad/s (1719°/s) is above any commanded rate,
    /// so the aileron controls roll and the stopping-distance law can brake.</summary>
    [Export] public float MaxAngularVel { get; set; } = 30f;

    /// <summary>Integration substep (s). 1/240 is plenty stable for these dynamics.</summary>
    [Export] public float SubStep { get; set; } = 1f / 240f;

    /// <summary>Floor height the vehicle rests on (m).</summary>
    [Export] public float GroundHeight { get; set; } = 0.5f;

    // --- Live state -----------------------------------------------------------
    private Node3D? _root;
    private AirplaneRig? _rig;
    private List<JetEngine> _engines = new();
    private List<Airfoil> _airfoils = new();

    // --- Load-factor (g) telemetry -------------------------------------------
    // Accelerometer-grade estimate of the AIRFRAME load factor: the total non-
    // gravitational force (thrust + aero + parasite drag) divided by mass and
    // by |g|. In straight-and-level flight this reads exactly 1.0 g; a hard
    // pull reads several g. Smoothed lightly so the HUD is readable.
    private Vector3 _nonGravForceAvg = Vector3.Zero;
    private float _loadFactorG = 1f;
    private float _loadFactorGInstant = 1f;
    private float _loadFactorGLimiter = 1f; // short-filtered G for the ceiling
    private float _lastGTime = -1f;

    // Cached engine data (body-local position + direction + thrust), computed once on ready.
    private struct EngineCache { public Vector3 PosBody; public Vector3 DirBody; public float MaxThrust; public float SpoolSec; }
    private List<EngineCache> _engineCache = new();

    /// <summary>
    /// Center of mass in BODY space (the moment + inertia center). Set from the
    /// <see cref="CenterOfMass"/> component on ready; falls back to the body
    /// origin (the old behavior) if none is present.
    /// </summary>
    public Vector3 ComBody { get; private set; } = Vector3.Zero;

    private float _mass = 1000f;
    private float _ixx, _iyy, _izz;
    private float _totalArea;

    private Vector3 _position;
    private Vector3 _velocity;
    private Basis _attitude = Basis.Identity;
    private Vector3 _omega;          // body-frame angular velocity
    private float _acc;              // substep accumulator
    private bool _ready;

    // --- Public telemetry -------------------------------------------------------
    public Vector3 Velocity => _velocity;
    public Basis Attitude => _attitude;
    public Vector3 AngularVelocity => _omega;

    /// <summary>Set the angular velocity directly (test/tooling hook).</summary>
    public void SetAngularVelocity(Vector3 omega) => _omega = omega;

    public bool Grounded { get; private set; }
    public float CurrentThrust { get; private set; }
    public Vector3 Position => _position;

    /// <summary>
    /// Total load factor magnitude in g (smoothed): |(thrust + aero + drag) /
    /// (mass·|g|)|. Level flight reads 1.0; a hard pull reads higher. Used for
    /// the HUD G-meter and the Pilot's G-limit pitch aggressiveness.
    /// </summary>
    public float LoadFactorG => _loadFactorG;

    /// <summary>The UNsmoothed instantaneous load factor magnitude (g), for
    /// feedback loops that must not lag (e.g. the Pilot's G ceiling).</summary>
    public float LoadFactorGInstant => _loadFactorGInstant;

    /// <summary>Short-filtered load factor (~60 ms): fast enough to catch a
    /// real sustained pull, but immune to the microsecond spikes a surface
    /// deflection creates. Used by the Pilot's G ceiling so the limiter reacts
    /// to REAL G loads, not integration transients.</summary>
    public float LoadFactorGLimiter => _loadFactorGLimiter;

    /// <summary>The vehicle's mass (kg) as resolved from the rig aggregate. Exposed
    /// so the Pilot's lift feedforward (AoA whose lift equals weight) can use it.</summary>
    public float Mass => _mass;

    /// <summary>Yaw inertia about the CoM (kg·m²). Exposed so the Pilot's yaw
    /// RATE feedforward (cmd = rateCmd / plantGain) can size the rudder moment
    /// the airframe actually needs to achieve a commanded yaw rate.</summary>
    public float YawInertia => _iyy;

    // ======================================================================
    // TUNING CONFIG — the aircraft-specific half of the control law.
    // The Pilot ADOPTS these once at startup (SyncFromFlightModel), so the
    // Pilot component itself carries NO aircraft-specific values and behaves
    // identically on every airframe. NaN = "not set" → the Pilot keeps its
    // own code default / scene value.
    // ======================================================================

    /// <summary>PID gains (deg of surface per deg of error; Kd per deg/s).</summary>
    [Export] public float PitchKp { get; set; } = float.NaN;
    [Export] public float PitchKi { get; set; } = float.NaN;
    [Export] public float PitchKd { get; set; } = float.NaN;

    /// <summary>Roll feedforward (deg of aileron per deg of bank error). Pure
    /// feedback is painfully slow — the command only grows as the error is
    /// chased — and the tuned RollKp is deliberately small (a big P term
    /// oscillates the roll axis), so this term carries the roll AUTHORITY:
    /// aileron proportional to the bank error itself, signed toward the
    /// error, with the PID trimming the arrival. 0 = off (pure feedback).</summary>
    [Export] public float RollFeedforward { get; set; } = float.NaN;
    [Export] public float RollKp { get; set; } = float.NaN;
    [Export] public float RollKi { get; set; } = float.NaN;
    [Export] public float RollKd { get; set; } = float.NaN;
    [Export] public float YawKp { get; set; } = float.NaN;
    [Export] public float YawKi { get; set; } = float.NaN;
    [Export] public float YawKd { get; set; } = float.NaN;

    /// <summary>Hard clamp on each axis's surface command (deg).</summary>
    [Export] public float MaxCommandDeg { get; set; } = float.NaN;
    /// <summary>Separate pitch command ceiling (deg). 0 = use MaxCommandDeg.</summary>
    [Export] public float MaxPitchCommandDeg { get; set; } = float.NaN;

    /// <summary>Command slew rate (deg/s) — how fast the pilot may move the
    /// surfaces; sized against the airframe's actual servo authority.</summary>
    [Export] public float CommandRateDegPerSec { get; set; } = float.NaN;

    /// <summary>GLOBAL AGGRESSIVENESS KNOB: multiplier on every command slew
    /// rate (pitch/roll/yaw + in-cone boosts). 1 = the tuned baseline; &gt;1 =
    /// snappier, &lt;1 = lazier. Rate limits, not gains — the divergence-safe
    /// lever. See Pilot.Aggressiveness.</summary>
    [Export] public float Aggressiveness { get; set; } = float.NaN;

    /// <summary>Copy any NON-NaN tuning config from this FlightModel onto the
    /// rig's Pilot. Called once at startup (Pilot.SyncFromFlightModel) so the
    /// Pilot node itself stays aircraft-agnostic.</summary>
    internal void AdoptTuningInto(Pilot pilot)
    {
        if (pilot == null) return;
        if (!float.IsNaN(PitchKp)) pilot.PitchKp = PitchKp;
        if (!float.IsNaN(PitchKi)) pilot.PitchKi = PitchKi;
        if (!float.IsNaN(PitchKd)) pilot.PitchKd = PitchKd;
        if (!float.IsNaN(RollKp)) pilot.RollKp = RollKp;
        if (!float.IsNaN(RollKi)) pilot.RollKi = RollKi;
        if (!float.IsNaN(RollKd)) pilot.RollKd = RollKd;
        if (!float.IsNaN(RollFeedforward)) pilot.RollFeedforward = RollFeedforward;
        if (!float.IsNaN(YawKp)) pilot.YawKp = YawKp;
        if (!float.IsNaN(YawKi)) pilot.YawKi = YawKi;
        if (!float.IsNaN(YawKd)) pilot.YawKd = YawKd;
        if (!float.IsNaN(MaxCommandDeg)) pilot.MaxCommandDeg = MaxCommandDeg;
        if (!float.IsNaN(MaxPitchCommandDeg)) pilot.MaxPitchCommandDeg = MaxPitchCommandDeg;
        if (!float.IsNaN(CommandRateDegPerSec)) pilot.CommandRateDegPerSec = CommandRateDegPerSec;
        // Aggressiveness MULTIPLIES onto the Pilot's own value (it is NOT a
        // replace like every other tuning value): the Pilot node's scene value
        // is the base the designer edits and it always survives; a FlightModel
        // value acts as an extra multiplier on top (NaN = 1 = no effect). This
        // is why editing the Pilot node's Aggressiveness takes effect — the old
        // replace semantics let a FlightModel value silently clobber it.
        if (!float.IsNaN(Aggressiveness)) pilot.Aggressiveness *= Aggressiveness;
    }

    public override void _Ready()
    {
        _rig = GetParent() as AirplaneRig;
        _root = _rig;

        if (_rig == null)
            GD.PushWarning($"FlightModel '{Name}': expected an AirplaneRig parent.");
        else
            Callable.From(OnRigReady).CallDeferred();
    }

    private void OnRigReady()
    {
        if (_rig != null)
        {
            _airfoils = _rig.GetComponents<Airfoil>();
            _engines = _rig.GetComponents<JetEngine>();
            foreach (var e in _engines)
                _engineCache.Add(new EngineCache
                {
                    PosBody = e.Position,              // engine in body space (thrust-line moment arm)
                    DirBody = e.Basis * Vector3.Right, // engine forward in body space
                    MaxThrust = e.Stats.MaxThrust,
                    SpoolSec = e.Stats.SpoolUpSec,
                });

            // Center of mass: the moment + inertia center. If a CenterOfMass
            // component is present, use it; otherwise fall back to the body
            // origin (the old behavior) so existing scenes keep flying.
            var coms = _rig.GetComponents<CenterOfMass>();
            if (coms.Count > 0)
                ComBody = coms[0].BodyPosition;
        }
        _mass = _rig != null && _rig.Aggregate.Mass > 0f ? _rig.Aggregate.Mass : MinMass;

        // Inertia: box estimate from the airfoil bounding box. Computed in BODY
        // space directly (airfoil.Position + airfoil.Basis * local corner), which
        // is stable and does NOT depend on the root's GlobalTransform — reading
        // GlobalTransform at deferred-ready can be racy with the tree and yields
        // ±Inf, which made the inertia (and thus angular response) infinite.
        Vector3 min = Vector3.Inf, max = -Vector3.Inf;
        bool any = false;
        foreach (var a in _airfoils)
        {
            a.CacheGeometry();
            var corners = a.CornersLocal;
            for (int i = 0; i < 4 && corners != null && i < corners.Length; i++)
            {
                Vector3 p = a.Position + a.Basis * corners[i]; // body space
                if (float.IsNaN(p.X) || float.IsNaN(p.Y) || float.IsNaN(p.Z)) continue;
                min = new Vector3(Mathf.Min(min.X, p.X), Mathf.Min(min.Y, p.Y), Mathf.Min(min.Z, p.Z));
                max = new Vector3(Mathf.Max(max.X, p.X), Mathf.Max(max.Y, p.Y), Mathf.Max(max.Z, p.Z));
                any = true;
            }
        }
        if (!any) { min = new Vector3(-5f, -1f, -4f); max = new Vector3(5f, 1f, 4f); }
        _totalArea = 0f;
        foreach (var a in _airfoils) _totalArea += a.Area;
        if (_totalArea <= 0f) _totalArea = 1f;
        // Box inertia about the box's own center, then shifted to the CoM via the
        // parallel-axis theorem (I_com = I_box + m·d⊥²). The box center is the
        // airfoil bounding-box center; the CoM is where moments are actually
        // taken, so the two must match for the dynamics to be correct.
        Vector3 ext = (max - min) * 0.5f + new Vector3(1f, 1f, 1f);
        Vector3 boxCenter = (min + max) * 0.5f;
        Vector3 d = boxCenter - ComBody;
        _ixx = _mass / 12f * (ext.Y * ext.Y + ext.Z * ext.Z) + _mass * (d.Y * d.Y + d.Z * d.Z);
        _iyy = _mass / 12f * (ext.X * ext.X + ext.Z * ext.Z) + _mass * (d.X * d.X + d.Z * d.Z);
        _izz = _mass / 12f * (ext.X * ext.X + ext.Y * ext.Y) + _mass * (d.X * d.X + d.Y * d.Y);
        if (_ixx < 50f) _ixx = 50f;
        if (_iyy < 50f) _iyy = 50f;
        if (_izz < 50f) _izz = 50f;

        _position = _root != null ? _root.Position : Vector3.Zero;
        _attitude = _root != null ? _root.Basis : Basis.Identity;
        _ready = true;
        // (Silenced: the startup banner is not needed for tuning runs.)
    }

    private string _ComPrint() => $"{ComBody.X:F1},{ComBody.Y:F1},{ComBody.Z:F1}";

    public override void _Process(double delta)
    {
        if (ManualMode) return; // the offline tuner drives ManualStep() instead
        if (!_ready || _root == null || _root.IsInsideTree() == false) return;
        float dt = (float)delta;
        if (dt <= 0f) return;

        StepFrame(dt);
    }

    /// <summary>When true, _Process is a no-op and the simulation is driven
    /// exclusively by <see cref="ManualStep"/> (offline tuner / deterministic
    /// trials). Default false = normal real-time operation.</summary>
    public bool ManualMode { get; set; }

    /// <summary>Advance the simulation by dt seconds (throttle spool + fixed
    /// substeps + root transform write). Same math as _Process — used by the
    /// offline tuner for deterministic, real-time-independent trials.</summary>
    public void ManualStep(float dt)
    {
        if (!_ready || _root == null) return;
        if (dt <= 0f) return;
        StepFrame(dt);
    }

    private void StepFrame(float dt)
    {
        // 1. Throttle spool (rate = 1/slowest engine's spool time).
        float spoolSec = 0f;
        foreach (var e in _engineCache) spoolSec = Mathf.Max(spoolSec, e.SpoolSec);
        if (spoolSec > 0.001f)
        {
            float rate = 1f / spoolSec;
            if (Throttle < ThrottleTarget)
                Throttle = Mathf.Min(ThrottleTarget, Throttle + rate * dt);
            else
                Throttle = Mathf.Max(ThrottleTarget, Throttle - rate * dt);
        }
        else
            Throttle = Mathf.Clamp(ThrottleTarget, 0f, 1f);
        foreach (var e in _engines) e.SetThrottle(Throttle); // visuals (exhaust/prop)

        // (Control-surface servos step themselves in Airfoil._Process.)

        // 3. Fixed substeps.
        _acc += Mathf.Min(dt, 0.1f);
        float h = SubStep;
        while (_acc >= h)
        {
            _acc -= h;
            StepOnce(h);
        }

        // 5. Write the root transform (visual + source of truth).
        _root.Position = _position;
        _root.Basis = _attitude;
    }

    /// <summary>One fixed integration substep.</summary>
    private void StepOnce(float h)
    {
        float speed = _velocity.Length();
        Vector3 vHat = speed > 0.01f ? _velocity / speed : _attitude.X;

        // --- Forces (world) -----------------------------------------------------
        Vector3 forceWorld = Vector3.Zero;
        Vector3 momentBody = Vector3.Zero;

        // Thrust: each engine along its body-local +X, acting at the engine's
        // BODY-SPACE position. The thrust line is usually BELOW/BEHIND the CoM,
        // so it contributes a moment about the CoM too (previously ignored —
        // another source of wrong pitch/roll stability derivatives).
        float thrust = 0f;
        Vector3 thrustBody = Vector3.Zero;
        foreach (var e in _engineCache)
        {
            float t = e.MaxThrust * Throttle;
            thrust += t;
            Vector3 fE = e.DirBody * t;
            thrustBody += fE;
            momentBody += (e.PosBody - ComBody).Cross(fE);
        }
        var fThrust = _attitude * thrustBody;
        forceWorld += fThrust;
        CurrentThrust = thrust;

        // Aerodynamics: per-airfoil lift/drag + moments about the CoM.
        var fAero = Vector3.Zero;
        foreach (var a in _airfoils)
        {
            var res = a.ComputeAero(_velocity, _attitude, AirDensity, ComBody);
            fAero += res.ForceWorld;
            forceWorld += res.ForceWorld;
            Vector3 m = res.MomentBody;
            // Rudder moment gain: scale the yaw moment of any airfoil that
            // carries a rudder (the vertical stabilizer holds ONLY the rudder,
            // so this is exactly the rudder's yaw authority). Gives the rudder
            // real turning power instead of being overpowered by the fin.
            // NOTE: this scales the TOTAL airfoil moment (sideslip weathercock +
            // rudder deflection), so it amplifies BOTH. The sideslip weathercock
            // moment is what FIGHTS the turn, so raising this gain strengthens
            // the very moment opposing the rudder — which is why more gain made
            // the freeze worse. The rudder's true authority must come from a
            // DIRECT moment (RudderDirectMoment) that depends only on deflection.
            if (Mathf.Abs(RudderMomentGain - 1f) > 1e-3f && a.HasRudderSurface())
                m.Y *= RudderMomentGain;
            momentBody += m;
            // Direct rudder moment: a clean yaw moment proportional to rudder
            // deflection, INDEPENDENT of the AoA/sideslip path. This is the
            // rudder's true turning authority — it can't be cancelled by the
            // fin's weathercock moment because it doesn't go through the aero
            // force path at all. Scaled by dynamic pressure so it fades with
            // speed like a real control surface. Sign: a NEGATIVE rudder
            // deflection (nose-right command) must produce a NEGATIVE yaw moment
            // (ω.Y negative = nose right), so the moment carries the SAME sign
            // as the deflection.
            if (a.HasRudderSurface() && Mathf.Abs(RudderDirectMoment) > 1e-4f)
            {
                float rDefl = a.GetRudderDeflectionDeg();
                float q = 0.5f * AirDensity * speed * speed;
                float qRef = 0.5f * AirDensity * YawStiffnessRefSpeed * YawStiffnessRefSpeed;
                float scale = q / Mathf.Max(qRef, 1f);
                momentBody.Y += -RudderDirectMoment * Mathf.DegToRad(rDefl) * scale * _iyy;
            }
        }

        // Parasite drag (fuselage etc.) on total area, opposing velocity.
        var fParasite = 0.5f * AirDensity * speed * speed * _totalArea * BaselineDragCoef * (-vHat);
        forceWorld += fParasite;

        // Gravity.
        var fGrav = new Vector3(0f, Gravity, 0f) * _mass;
        forceWorld += fGrav;

        // Load-factor (g) estimate: every force EXCEPT gravity accelerates the
        // airframe relative to free-fall — that's exactly what a pilot feels.
        // n = (thrust + aero + parasite) / (m · |g|); level flight reads 1 g.
        Vector3 nonGrav = forceWorld - fGrav;
        float gMag = Mathf.Abs(Gravity);
        if (gMag > 1e-4f && _mass > 0f)
        {
            Vector3 instG = nonGrav / (_mass * gMag);
            _loadFactorGInstant = instG.Length();
            // Exponential smoothing (~0.2 s) so the HUD number is readable
            // without hiding real G loads.
            float a = 1f - Mathf.Exp(-h / 0.2f);
            _loadFactorG = Mathf.Lerp(_loadFactorG, instG.Length(), a);
            // Short filter (~60 ms) for the G-ceiling limiter: reacts to real
            // sustained G but ignores the sub-frame spikes a surface snap makes.
            float aLim = 1f - Mathf.Exp(-h / 0.06f);
            _loadFactorGLimiter = Mathf.Lerp(_loadFactorGLimiter, instG.Length(), aLim);
        }

        // --- Moments (body) -----------------------------------------------------
        Vector3 inertiaOmega = new Vector3(_ixx * _omega.X, _iyy * _omega.Y, _izz * _omega.Z);
        Vector3 gyro = _omega.Cross(inertiaOmega);
        Vector3 damping = -_omega * AngularDamping;

        // Per-axis extra rate damping (yaw + roll), scaled by the axis inertia so
        // the value is in 1/s (a damping RATE: the axis's rate decays with time
        // constant 1/this). The rudder is a FORCE device: its sideslip feeds
        // roll/pitch through the airfoil geometry and the fin fights the rudder,
        // so an undamped yaw/roll axis rings and diverges under any strong
        // command. NOTE: the legacy AngularDamping above is in raw moment units
        // (N·m per rad/s) and is ~10000× too weak to matter at this inertia —
        // these terms are inertia-scaled so a value of e.g. 4.0 means a real
        // 0.25 s time constant.
        if (Mathf.Abs(YawAngularDamping) > 1e-4f)
            damping.Y -= _omega.Y * YawAngularDamping * _iyy;
        if (Mathf.Abs(RollAngularDamping) > 1e-4f)
            damping.X -= _omega.X * RollAngularDamping * _ixx;

        // Vertical-fin weathercock (yaw stability + damping). The fin sits behind
        // the CoM, so a sideslip angle β (nose off the velocity vector) pushes the
        // tail and rotates the nose BACK into the relative wind; the yaw rate
        // itself adds damping because turning the nose changes β. This gives the
        // yaw axis the natural stability it lacks (no sideslip coupling elsewhere
        // in the model). Scaled by (vRef/v)² like real aero moments would be, so
        // the closed-loop feel is speed-invariant once the controller is tuned.
        if (YawStiffness > 1e-4f)
        {
            // Velocity in body frame (same transform Airfoil.ComputeAero uses):
            // β = angle of v off the nose, + = velocity coming from the right.
            Vector3 vBody = _attitude.Transposed() * _velocity;
            float beta = speed > 5f
                ? Mathf.Atan2(-vBody.Z, Mathf.Max(vBody.X, 0.01f))
                : 0f;
            float qScale = (YawStiffnessRefSpeed * YawStiffnessRefSpeed)
                         / Mathf.Max(speed * speed, 1f);
            // Restoring moment (α·β) plus rate damping (α·κ·r). Both in moment
            // units (N·m per rad/s² of inertia) so they divide cleanly by Iyy.
            float finMoment = -_iyy * YawStiffness * qScale
                            * (beta + YawRateDampingRatio * _omega.Y / YawStiffnessRefSpeed);
            momentBody.Y += finMoment;
        }

        Vector3 angAccel = momentBody + damping - gyro;
        _omega.X += (angAccel.X / _ixx) * h;
        _omega.Y += (angAccel.Y / _iyy) * h;
        _omega.Z += (angAccel.Z / _izz) * h;
        if (_omega.Length() > MaxAngularVel)
            _omega = _omega.Normalized() * MaxAngularVel;

        // --- Integrate -----------------------------------------------------------
        _velocity += (forceWorld / _mass) * h;
        _position += _velocity * h;
        if (_omega.Length() > 1e-6f)
        {
            _attitude = _attitude * new Basis(_omega.Normalized(), _omega.Length() * h);
            _attitude = Basis.FromEuler(_attitude.GetEuler()); // re-orthonormalize
        }

        // --- Ground contact (Stage-0: clamp + friction + auto-level) ------------
        if (_position.Y <= GroundHeight)
        {
            _position = new Vector3(_position.X, GroundHeight, _position.Z);
            if (_velocity.Y < 0f) _velocity = new Vector3(_velocity.X, 0f, _velocity.Z);
            float fr = Mathf.Max(0f, 1f - 1.5f * h);
            _velocity = new Vector3(_velocity.X * fr, _velocity.Y, _velocity.Z * fr);
            float wd = Mathf.Max(0f, 1f - 8f * h);
            _omega = new Vector3(_omega.X * wd, _omega.Y, _omega.Z * wd);
            Vector3 e = _attitude.GetEuler();
            e.X = Mathf.MoveToward(e.X, 0f, 6f * h);
            e.Z = Mathf.MoveToward(e.Z, 0f, 6f * h);
            _attitude = Basis.FromEuler(e);
            Grounded = true;
        }
        else
        {
            Grounded = false;
        }

        if (_rig != null) _rig.Airborne = !Grounded;
    }

    // ======================================================================
    // State access / correction
    // ======================================================================

    /// <summary>Set the full state directly (tests, spawn seeding, future reconcile).</summary>
    public void SetState(Vector3 pos, Vector3 vel, Basis attitude)
    {
        _position = pos;
        _velocity = vel;
        _attitude = attitude;
        _omega = Vector3.Zero;
        if (_root != null)
        {
            _root.Position = pos;
            _root.Basis = attitude;
        }
    }

    /// <summary>Set the throttle directly, skipping the spool ramp (test/tooling
    /// hook — the offline tuner seeds every trial at full throttle).</summary>
    public void SetThrottleImmediate(float t) => Throttle = Mathf.Clamp(t, 0f, 1f);

    /// <summary>
    /// Desync guard: if the server's position has drifted, blend (or snap) back.
    /// Kept for future reconciliation; the local sim is the render truth.
    /// </summary>
    [Export] public float CorrectThreshold { get; set; } = 20f;
    [Export] public float SnapThreshold { get; set; } = 100f;
    [Export] public float CorrectBlend { get; set; } = 0.7f;

    public void MaybeCorrectTo(Vector3 serverPos)
    {
        if (_root == null) return;
        float drift = (_position - serverPos).Length();
        if (drift < CorrectThreshold) return;
        if (drift > SnapThreshold)
        {
            _position = serverPos;
            _velocity = Vector3.Zero;
        }
        else
        {
            _position = _position.Lerp(serverPos, CorrectBlend);
        }
        _root.Position = _position;
    }
}
