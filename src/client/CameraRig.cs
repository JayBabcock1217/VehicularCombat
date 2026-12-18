using Godot;

namespace VehicularCombat.Client;

/// <summary>
/// Third-person camera rig that follows the local vehicle and is driven by the
/// aim yaw/pitch (mouse-look). "Air realistic" chase cam: the camera sits
/// BEHIND the aircraft and the direction it LOOKS (camera → plane,
/// <see cref="LookDirection"/>) is what the <see cref="Pilot"/> flies the
/// aircraft toward. The mouse orbits the camera around the aircraft (full 360°
/// yaw, limited pitch); the camera trails the nose, so it always looks forward
/// in the flight direction. In steady state the plane's heading equals the look
/// direction and the camera sits directly behind the plane.
///
/// SERVER-INDEPENDENT: this camera reads ONLY the local vehicle's rendered
/// position (interpolated) and the local mouse aim. It never touches server
/// data. The camera eases toward its desired orbit position each frame
/// (frame-rate-independent exponential), so it is always smooth — even when the
/// vehicle is accelerating, falling, or being corrected. The only snap is the
/// one-time snap when a NEW vehicle becomes the target (spawn); the camera
/// simply chases from then on, and a large gap is bridged by the same easing
/// (which converges quickly at high FollowSmooth).
///
/// When there is no local vehicle yet (before spawn), the camera idles in a high
/// overview of the spawn area.
/// </summary>
public partial class CameraRig : Node3D
{
    [Export] private float OrbitDistance = 26f;   // how far back the camera sits
    [Export] private float FollowSmooth = 10f;     // higher = snappier; ~10 is fluid, not rubber-bandy
    [Export] private float IdleHeight = 200f;      // overview height before spawning

    // --- Pivot offsets ------------------------------------------------------
    // PivotUp / PivotBack (m) offset the camera's orbit point relative to the
    // aircraft: PivotUp lifts it above the plane (a higher view over the nose),
    // PivotBack pulls it farther behind. They move WHERE the camera sits, never
    // WHICH WAY it points (the orientation is always the aim direction), so the
    // aim alignment is preserved. The values live on the local aircraft's PILOT
    // (per-aircraft inspector exports in the vehicle scene, e.g. f5e.tscn).
    private float _pivotUpOverride = float.NaN;
    private float _pivotBackOverride = float.NaN;

    /// <summary>
    /// Live-override the pivot offsets (meters) at runtime. Pass NaN for either
    /// value to fall back to the local aircraft Pilot's export
    /// (PivotUp / PivotBack).
    /// </summary>
    public void SetPivotOffsets(float up, float back)
    {
        _pivotUpOverride = up;
        _pivotBackOverride = back;
    }

    private Camera3D _cam;
    private Node3D _target;
    private InputController _input;
    private Vector3 _camPos;
    private bool _posInitialized;

    /// <summary>
    /// The orbit direction: the unit world vector from the tracked vehicle's center
    /// OUT to the camera (i.e. the direction the camera sits relative to the plane).
    /// Useful for HUDs / debugging. The flight target is <see cref="LookDirection"/>.
    /// </summary>
    public Vector3 OrbitDirection { get; private set; } = Vector3.Right;

    /// <summary>
    /// The direction the camera LOOKS: EXACTLY the aim direction derived from
    /// the mouse angles (camera → forward). This is the single source of truth:
    /// the crosshair is projected along it, the Pilot flies it, and the camera
    /// sits OrbitDistance behind the aircraft along -it. No pivot offsets, no
    /// ground clamp, no look-at lag — the camera's front can never drift off
    /// the aim, so the heading sprite converges onto the crosshair exactly.
    /// </summary>
    public Vector3 LookDirection { get; private set; } = Vector3.Right;

    /// <summary>
    /// The camera's ACTUAL front vector — identical to <see cref="LookDirection"/>
    /// (the orientation is set from it directly every frame, never LookAt). Kept
    /// as a separate property because the HUD reads "where the camera points"
    /// through this name.
    /// </summary>
    public Vector3 CameraFront => LookDirection;

    public override void _Ready()
    {
        // FAR = 50000 m: the safe maximum for Godot's Forward+ renderer. The
        // projection matrix breaks when far/near exceeds ~1e6 (float32
        // precision — culling fails, black screen). With the default near
        // plane (0.05 m), far must stay ≤ ~50000 m. 50 km covers the 10×10 km
        // field with margin. (The aim/HUD rays are drawn at 1,000,000 m but
        // they are PROJECTED, not rendered — the far plane only culls rendered
        // geometry.)
        _cam = new Camera3D { Name = "Camera3D", Current = true, Fov = 72f, Far = 50000f, Position = new Vector3(0f, IdleHeight, -OrbitDistance) };
        AddChild(_cam);
        _target = new Node3D { Name = "TargetProxy" };
        AddChild(_target);
    }

    public void Setup(InputController input, Node3D localVehicle)
    {
        _input = input;
        if (localVehicle != null) _target = localVehicle;
    }

    /// <summary>The rig's active camera (for HUD projection / debug).</summary>
    public Camera3D Camera => _cam;

    /// <summary>
    /// Point the rig at the local vehicle (call after spawn).
    ///
    /// IMPORTANT: this is called on EVERY server snapshot (~25 Hz) for the local
    /// vehicle, so it MUST only reset the snap flag when the target node actually
    /// CHANGES. Unconditionally resetting _posInitialized made the next frame
    /// hard-snap _camPos/_lookPos to the vehicle's current orbit point ~25 times
    /// per second: with a stationary vehicle the target barely moves so the snap
    /// is invisible, but while falling under gravity the target moves every frame,
    /// so each snap teleported the camera forward by the accumulated easing lag —
    /// a 20–25 Hz sawtooth wobble of the whole view ("the vehicle stutters as it
    /// falls"). Snapping on every call was the jitter; snapping once when the
    /// tracked vehicle changes (spawn) is what _posInitialized is for.
    /// </summary>
    public void SetTarget(Node3D localVehicle)
    {
        if (localVehicle == null) return;
        bool targetChanged = !ReferenceEquals(_target, localVehicle);
        _target = localVehicle;
        if (targetChanged)
            _posInitialized = false; // snap to the new vehicle only once (on spawn)
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;
        if (dt <= 0f) return;

        // The camera orbits by the INPUT's camera angles (CamYaw/CamPitch), NOT
        // the aim directly. Normally Cam == Aim (the chase cam follows the aim),
        // but while the free-look key (C) is held the mouse moves Cam freely
        // while the aim is frozen — so the player can look around without
        // steering. On release, Cam snaps back to Aim (see InputController).
        float yaw = _input != null ? _input.CamYaw : 0f;
        float pitch = _input != null ? _input.CamPitch : -0.4f;

        Vector3 aimCenter;
        bool haveVehicle = _target != null && _target != GetNodeOrNull<Node3D>("TargetProxy");
        if (haveVehicle)
        {
            // The FlightModel integrates position at RENDER framerate and writes
            // the vehicle root's (LOCAL) Position every frame. The root's parent
            // (VehicleRoot) has a plain transform — no physics, no interpolation
            // — so the vehicle's true world position is just:
            //     parent.GlobalTransform * root.Position
            // Do NOT read _target.GlobalPosition here: with physics interpolation
            // enabled, the RigidBody3D parked inside the vehicle (CollisionBody)
            // makes the renderer offset the whole subtree once per physics tick,
            // and that offset is what GlobalPosition returns — a 1-tick-old
            // position that snaps forward every tick (the fall jitter). The root's
            // own Position is written at render rate and never lags, so
            // parent.GlobalTransform * root.Position is exact and smooth.
            var parent = _target.GetParent() as Node3D;
            if (parent != null)
            {
                aimCenter = parent.GlobalTransform * _target.Position;
            }
            else
            {
                // Fallback for cases where parent might be null, but should not happen
                aimCenter = _target.Position;
            }
        }
        else
        {
            aimCenter = new Vector3(-700f, 0f, -700f);
            pitch = -0.5f;
        }

        // WAR THUNDER CHASE CAM: the aim angle IS the camera's front direction.
        // The camera sits OrbitDistance BEHIND the aircraft along -look and its
        // front is EXACTLY `look` — the mouse aim is the single source of truth:
        // the crosshair is projected along `look`, the Pilot flies the same
        // direction, and when the aircraft converges the heading sprite lands
        // dead-center on the crosshair.
        //
        // PivotUp / PivotBack (from the local aircraft's Pilot) OFFSET the
        // camera's position — PivotUp lifts it above the plane (a higher view
        // over the nose), PivotBack pulls it farther behind. The orientation is
        // STILL set directly from `look`, so the pivot changes WHERE the camera
        // sits, never WHICH WAY it points — the aim alignment is preserved.
        float cp = Mathf.Cos(pitch);
        Vector3 look = new Vector3(cp * Mathf.Cos(yaw), -Mathf.Sin(pitch), cp * Mathf.Sin(yaw));
        LookDirection = look;
        OrbitDirection = -look; // center → camera (kept for HUDs/debug)

        float pivotUp = 3f, pivotBack = 3f;
        if (_target is VehicularCombat.Shared.Components.AirplaneRig rig)
        {
            var pilot = rig.Cockpit;
            if (pilot != null) { pivotUp = pilot.PivotUp; pivotBack = pilot.PivotBack; }
        }
        if (!float.IsNaN(_pivotUpOverride)) pivotUp = _pivotUpOverride;
        if (!float.IsNaN(_pivotBackOverride)) pivotBack = _pivotBackOverride;

        // The pivot point: above the plane and pulled back toward the camera.
        // The camera orbits THAT point, so it rises/comes back with it.
        Vector3 pivot = aimCenter + Vector3.Up * pivotUp - look * pivotBack;
        Vector3 desired = pivot - look * OrbitDistance;

        // EASE the camera position toward its orbit point (frame-rate-
        // independent exponential). The camera's ORIENTATION is set directly
        // from `look` below — never LookAt, never lagged — so the front is
        // exactly the aim direction at all times. On spawn the first frame
        // snaps (the camera appears at the vehicle immediately).
        float t = 1f - Mathf.Exp(-FollowSmooth * dt);
        if (!_posInitialized)
        {
            _camPos = desired;
            _posInitialized = true;
        }
        else
        {
            _camPos = _camPos.Lerp(desired, t);
        }

        _cam.GlobalPosition = _camPos;
        // Set the front DIRECTLY: the camera looks down its local -Z, so build
        // the basis whose -Z axis is `look` (the aim direction) with world-up
        // as close to up as possible. Basis.LookingAt is a static factory:
        // LookingAt(target, up) returns a basis whose -Z points from the origin
        // toward `target` — passing the aim VECTOR itself gives exactly that.
        _cam.GlobalBasis = Basis.LookingAt(look, Vector3.Up);
    }
}
