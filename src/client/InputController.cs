using Godot;
using Godot.Collections;
using VehicularCombat.Shared;

namespace VehicularCombat.Client;

/// <summary>
/// Captures the player's flight input: the camera (mouse-look) aim AND the
/// throttle. Movement/firing (WASD + LMB) are still disabled for now.
///
/// Mapping:
///   Mouse       -> aim yaw / pitch (from captured mouse motion)
///   Left Shift  -> raise throttle (held, ramps 0..1)
///   Left Ctrl   -> lower throttle (held, ramps 0..1)
///   ESC         -> toggle cursor between captured (in-game) and visible (UI)
///
/// Throttle changes only while InGame (cursor captured), matching how the
/// mouse-look is gated.
/// </summary>
public partial class InputController : Node
{
    // Camera aim (mouse-look). These are the TARGET angles, set directly by the
    // mouse each event. The chase camera reads the SMOOTHED versions (SmoothAimYaw/
    // SmoothAimPitch) so the orbit stays rock-stable when the mouse is still.
    public float AimYaw { get; private set; }
    public float AimPitch { get; private set; }

    // Smoothed aim (what the camera actually orbits). Eased toward AimYaw/AimPitch
    // each frame so per-event mouse deltas don't produce a shivering orbit.
    public float SmoothAimYaw { get; private set; }
    public float SmoothAimPitch { get; private set; }

    // Aim smoothing rate (1/s). Higher = snappier but less stable; ~10 is a good
    // balance for a chase camera (responds to the mouse, no hand-held shiver).
    private const float AimSmooth = 10f;

    // --- Free-look (hold C) --------------------------------------------------
    // While C is held, the mouse orbits the CAMERA freely (CamYaw/CamPitch)
    // WITHOUT changing the aim the aircraft flies toward (AimYaw/AimPitch stay
    // frozen). This lets the player look around without steering. On release,
    // the camera snaps back to the aim direction (Cam = Aim).
    //
    // CamYaw/CamPitch are the angles the camera actually orbits by. Normally
    // they EQUAL the aim (so the chase cam follows the aim), but free-look
    // decouples them: the mouse moves Cam while C is held, Aim is untouched.
    public float CamYaw { get; private set; }
    public float CamPitch { get; private set; }

    /// <summary>True while the free-look key (C) is held.</summary>
    public bool FreeLookActive { get; private set; }

    /// <summary>
    /// The world-space direction the aircraft should fly toward, derived from
    /// the AIM angles (AimYaw/AimPitch) — NOT the camera's orbit angles. This is
    /// what the Pilot chases. During free-look (C held) the camera orbits freely
    /// (CamYaw/CamPitch) while the aim is frozen, so this stays constant — the
    /// flight target never changes while looking around. Same convention as
    /// CameraRig.LookDirection: (cos·cos, −sin, cos·sin).
    /// </summary>
    public Vector3 AimLookDirection
    {
        get
        {
            float cp = Mathf.Cos(AimPitch);
            return new Vector3(cp * Mathf.Cos(AimYaw), -Mathf.Sin(AimPitch), cp * Mathf.Sin(AimYaw));
        }
    }

    // The free-look key. Held-state is read fresh each frame in _Process.
    private const Key FreeLookKey = Key.C;

    /// <summary>Key that toggles the debug aim/nose ray overlay (see
    /// <see cref="DebugAimLines"/>). Default F9.</summary>
    private const Key DebugLinesKey = Key.F9;

    /// <summary>Raised when the debug-lines toggle key is pressed (the Client
    /// wires this to DebugAimLines.Toggle). Invoked from _UnhandledInput.</summary>
    public System.Action? DebugLinesToggle { get; set; }

    // Throttle 0..1. Raised by Left Shift, lowered by Left Ctrl (held), only while
    // InGame. Sent to the server each input tick (see BuildInputMsg).
    public float Throttle { get; private set; }

    // In-game (mouse-look) state. Explicit flag, NOT derived from MouseMode —
    // deriving from MouseMode made look silently dead whenever the mode wasn't
    // exactly Captured at the instant an event arrived.
    public bool InGame { get; private set; }

    // Sensitivity (radians per pixel). Tune here if look feels too fast/slow.
    private const float MouseSensitivity = 0.0026f;

    // Throttle ramp rate (throttle units per second) while the key is held.
    // 0.5 => a full 0..1 ramp takes 2 seconds.
    private const float ThrottleRate = 0.5f;

    // --- Manual stick override (WASDQE) --------------------------------------
    // While ANY of these keys is held, the pilot's mouse aim is overridden:
    // the surfaces are driven to their full commanded deflection, as if the
    // player had the control stick pinned to its stop.
    //   W / S → elevator max NEGATIVE (nose down) / max POSITIVE (nose up)
    //   A / D → ailerons max right / max left roll
    //   Q / E → rudder max right / max left yaw
    // Held-state is read fresh each frame in _Process (Input.IsKeyPressed).
    private static readonly Key[] StickKeys = { Key.W, Key.A, Key.S, Key.D, Key.Q, Key.E };

    private bool _stickKeysHeld;

    /// <summary>True while any manual-stick key (WASDQE) is held.</summary>
    public bool StickKeysHeld => _stickKeysHeld;

    // --- Weapon fire inputs ---------------------------------------------------
    //   LMB (held)      → fire ALL guns on the aircraft (stream).
    //   Space (press)   → fire the SELECTED hardpoint's weapon (discrete shots).
    //   TAB (press)     → cycle the selected hardpoint.
    // Edge state is tracked in _Process (fresh each frame) so the discrete
    // actions fire exactly once per press.
    private bool _firePressed;
    private bool _cyclePressed;
    private bool _lastFireHeld;
    private bool _lastCycleHeld;

    /// <summary>True while LMB is held (fire all guns).</summary>
    public bool GunsHeld => InGame && Input.IsMouseButtonPressed(MouseButton.Left);

    /// <summary>True while Space is held (fire the selected hardpoint's weapon).</summary>
    public bool FireSelectedHeld => InGame && Input.IsKeyPressed(Key.Space);

    /// <summary>True on the frame Space was PRESSED (discrete weapon shot).</summary>
    public bool FireSelectedPressed => _firePressed;

    /// <summary>True on the frame TAB was PRESSED (cycle hardpoint selection).</summary>
    public bool CycleHardpointPressed => _cyclePressed;

    /// <summary>
    /// The manual stick commands for the current frame, in PILOT-COMMAND space
    /// (deg): pitch &gt; 0 = nose up, roll &gt; 0 = roll left, yaw &gt; 0 = nose
    /// left. All zeros when no stick key is held. Magnitudes are the surfaces'
    /// full authority (MaxCommandDeg), i.e. "stick pinned to its stop".
    /// </summary>
    public (float Pitch, float Roll, float Yaw) StickCommands
    {
        get
        {
            float authority = 1f; // the Pilot scales this by its MaxCommandDeg
            float pitch = 0f, roll = 0f, yaw = 0f;
            if (Input.IsKeyPressed(Key.W)) pitch = -authority;   // nose down (max negative deflection)
            if (Input.IsKeyPressed(Key.S)) pitch = authority;    // nose up (max positive deflection)
            if (Input.IsKeyPressed(Key.A)) roll = -authority;    // roll right
            if (Input.IsKeyPressed(Key.D)) roll = authority;     // roll left
            if (Input.IsKeyPressed(Key.Q)) yaw = -authority;     // yaw right
            if (Input.IsKeyPressed(Key.E)) yaw = authority;      // yaw left
            return (pitch, roll, yaw);
        }
    }

    public override void _UnhandledInput(InputEvent evt)
    {
        // ESC toggles in-game (captured cursor) <-> UI (visible cursor).
        if (evt is InputEventKey key && key.Pressed && !key.Echo && key.Keycode == Key.Escape)
        {
            ToggleGameMode();
            return;
        }

        // F9 toggles the debug aim/nose ray overlay.
        if (evt is InputEventKey dk && dk.Pressed && !dk.Echo && dk.Keycode == DebugLinesKey)
        {
            DebugLinesToggle?.Invoke();
            return;
        }

        // Mouse-look: gated on the EXPLICIT InGame flag (NOT on MouseMode, which is
        // brittle and made look silently dead when the mode wasn't exactly Captured
        // at the instant an event arrived). While InGame the cursor is captured, so
        // Relative is unbounded and the camera can orbit the full 360°.
        if (InGame && evt is InputEventMouseMotion mm)
        {
            // Convention (FPS standard, Option A): mouse RIGHT -> look right,
            // mouse UP -> look up. Signs confirmed correct by the user
            // (yaw in build VC-2026-11-21d, pitch in VC-2026-11-21e).
            float dyaw = (float)mm.Relative.X * MouseSensitivity;
            float dpitch = (float)mm.Relative.Y * MouseSensitivity;
            if (FreeLookActive)
            {
                // Free-look (C held): the mouse orbits the CAMERA freely; the
                // aim the aircraft flies toward is NOT changed.
                CamYaw += dyaw;
                CamPitch = Mathf.Clamp(CamPitch + dpitch, -1.5f, 1.5f);
            }
            else
            {
                // Normal: the mouse moves the AIM (and the camera follows it).
                AimYaw += dyaw;
                AimPitch = Mathf.Clamp(AimPitch + dpitch, -1.5f, 1.5f);
                CamYaw = AimYaw;
                CamPitch = AimPitch;
            }
        }
    }

    public override void _Process(double delta)
    {
        float dt = (float)delta;

        // The smoothed aim tracks the raw aim 1:1 (no lag). The camera's
        // POSITION smoothing (CameraRig.TargetSmooth/FollowSmooth) is what
        // makes the orbit fluid — smoothing the ANGLES adds latency and a
        // rubber-band feel. So we just copy: SmoothAim = Aim, every frame.
        SmoothAimYaw = AimYaw;
        SmoothAimPitch = AimPitch;

        // Free-look (hold C): track the held state and handle the snap-back.
        // While C is held, CamYaw/CamPitch are driven by the mouse (see
        // _UnhandledInput) and the aim is frozen. The moment C is RELEASED,
        // the camera snaps back to the aim direction (Cam = Aim) so the chase
        // cam re-centers on where the aircraft is flying.
        bool wasFreeLook = FreeLookActive;
        FreeLookActive = InGame && Input.IsKeyPressed(FreeLookKey);
        if (wasFreeLook && !FreeLookActive)
        {
            // Released: snap the camera back to the aim direction.
            CamYaw = AimYaw;
            CamPitch = AimPitch;
        }
        else if (!wasFreeLook && FreeLookActive)
        {
            // Just engaged: seed the camera angles from the current aim so the
            // orbit starts exactly where it was (no jump on press).
            CamYaw = AimYaw;
            CamPitch = AimPitch;
        }

        // Throttle: ramp up while Left Shift is held, down while Left Ctrl is held.
        // Only while InGame (cursor captured), so the menu can't change throttle.
        if (InGame)
        {
            if (Input.IsKeyPressed(Key.Shift))
                Throttle = Mathf.Clamp(Throttle + ThrottleRate * dt, 0f, 1f);
            if (Input.IsKeyPressed(Key.Ctrl))
                Throttle = Mathf.Clamp(Throttle - ThrottleRate * dt, 0f, 1f);
        }

        // Manual stick override (WASDQE): track whether ANY stick key is held
        // this frame. The Client reads StickCommands + StickKeysHeld each frame
        // and drives the Pilot accordingly (see Client._Process).
        bool anyStick = false;
        foreach (var k in StickKeys)
            if (Input.IsKeyPressed(k)) { anyStick = true; break; }
        _stickKeysHeld = InGame && anyStick;

        // Weapon fire inputs: track edge state so discrete actions (Space fire,
        // TAB cycle) fire exactly once per press.
        bool fireHeld = InGame && Input.IsKeyPressed(Key.Space);
        bool cycleHeld = InGame && Input.IsKeyPressed(Key.Tab);
        _firePressed = fireHeld && !_lastFireHeld;
        _cyclePressed = cycleHeld && !_lastCycleHeld;
        _lastFireHeld = fireHeld;
        _lastCycleHeld = cycleHeld;
    }

    public void ToggleGameMode()
    {
        InGame = !InGame;
        Input.MouseMode = InGame ? Input.MouseModeEnum.Captured : Input.MouseModeEnum.Visible;
        GD.Print("Client: mouse " + (InGame ? "locked (captured)" : "released (visible)"));
    }

    /// <summary>Enter in-game mouse-look (capture cursor). Call after spawn.</summary>
    public void EnterGameMode()
    {
        InGame = true;
        Input.MouseMode = Input.MouseModeEnum.Captured;
        // Snap the smoothed aim to the current target so the camera doesn't ease
        // from a stale angle when (re)entering game mode.
        SmoothAimYaw = AimYaw;
        SmoothAimPitch = AimPitch;
        // Keep the camera orbit synced to the aim (free-look is off on entry).
        CamYaw = AimYaw;
        CamPitch = AimPitch;
        FreeLookActive = false;
    }

    /// <summary>Leave in-game (show cursor for UI).</summary>
    public void EnterUiMode()
    {
        InGame = false;
        Input.MouseMode = Input.MouseModeEnum.Visible;
        FreeLookActive = false;
    }

    /// <summary>Build the protocol input message. Throttle (Left Shift / Left Ctrl)
    /// and the camera aim are live; turn/pitch/firing are still disabled (sent as
    /// zero/false) until the flight model adds full 3D controls. The SendInput RPC
    /// + its message shape are kept so the client/server per-node checksum stays in
    /// sync.</summary>
    public Dictionary BuildInputMsg() => NetProtocol.InputMsg(
        throttle: Throttle, turn: 0f, pitch: 0f, aimYaw: AimYaw, aimPitch: AimPitch, firing: false);
}
