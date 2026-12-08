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
    [Export] public float AngularDamping { get; set; } = 0.8f;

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

    /// <summary>Hard clamp on |ω| (rad/s) — prevents divergence spirals.</summary>
    [Export] public float MaxAngularVel { get; set; } = 12f;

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

    /// <summary>The vehicle's mass (kg) as resolved from the rig aggregate. Exposed
    /// so the Pilot's lift feedforward (AoA whose lift equals weight) can use it.</summary>
    public float Mass => _mass;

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
        GD.Print($"FlightModel '{Name}': {_engines.Count} engine(s), {_airfoils.Count} airfoil(s), " +
                 $"mass={_mass:F0} kg, area={_totalArea:F1} m², com=({_ComPrint()}), " +
                 $"I=({_ixx:F0},{_iyy:F0},{_izz:F0})");
    }

    private string _ComPrint() => $"{ComBody.X:F1},{ComBody.Y:F1},{ComBody.Z:F1}";

    public override void _Process(double delta)
    {
        if (!_ready || _root == null || _root.IsInsideTree() == false) return;
        float dt = (float)delta;
        if (dt <= 0f) return;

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
            momentBody += res.MomentBody;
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
            // Exponential smoothing (~0.2 s) so the HUD number is readable
            // without hiding real G loads.
            float a = 1f - Mathf.Exp(-h / 0.2f);
            _loadFactorG = Mathf.Lerp(_loadFactorG, instG.Length(), a);
        }

        // --- Moments (body) -----------------------------------------------------
        Vector3 inertiaOmega = new Vector3(_ixx * _omega.X, _iyy * _omega.Y, _izz * _omega.Z);
        Vector3 gyro = _omega.Cross(inertiaOmega);
        Vector3 damping = -_omega * AngularDamping;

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
