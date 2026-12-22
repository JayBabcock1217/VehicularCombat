using Godot;
using VehicularCombat.Client;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// Standalone AIRCRAFT TEST SCENE — for tuning the flight model + Pilot PID
/// without a server. Spawns the editor-selected <see cref="AircraftScene"/> at
/// the configured <see cref="SpawnPosition"/> / <see cref="SpawnVelocity"/> and
/// flies it with the REAL client control chain:
///   mouse-look → camera orbit direction → Pilot.SetDesiredDirection
///   LShift / LCtrl → throttle → FlightModel.ThrottleTarget
///
/// Controls:
///   ESC        — capture / release the mouse (the Pilot steers only while captured)
///   Left Shift — throttle up
///   Left Ctrl  — throttle down
///   R          — respawn the aircraft at the configured spawn state
///
/// Everything is configured on the root node's inspector. Run the scene (F6)
/// or: <c>godot res://src/scenes/aircraft_test.tscn</c>
/// </summary>
public partial class AircraftTestDriver : Node
{
    /// <summary>The aircraft scene to spawn (any scene whose root is an AirplaneRig).</summary>
    [Export] public PackedScene AircraftScene;

    /// <summary>Where the aircraft spawns (world position; Y = altitude in meters).</summary>
    [Export] public Vector3 SpawnPosition { get; set; } = new Vector3(0f, 100f, 0f);

    /// <summary>The aircraft's initial velocity (m/s, world space).</summary>
    [Export] public Vector3 SpawnVelocity { get; set; } = new Vector3(60f, 0f, 0f);

    /// <summary>Throttle (0..1) the aircraft starts at.</summary>
    [Export] public float InitialThrottle { get; set; } = 1f;

    /// <summary>Debug beams: beam length in meters (F9 overlay). See
    /// <see cref="DebugAimLines"/>. Exposed here so it's editable in this
    /// scene's inspector (the beam node itself is created in code).</summary>
    [Export(PropertyHint.Range, "1,20000,1")] public float DebugBeamLength { get; set; } = 2000f;

    /// <summary>Debug beams: beam thickness in meters (cross-section).</summary>
    [Export(PropertyHint.Range, "0.1,50,0.1")] public float DebugBeamThickness { get; set; } = 2f;

    /// <summary>Debug beams: start visible? (F9 still toggles at runtime).</summary>
    [Export] public bool DebugBeamsVisible { get; set; } = true;

    /// <summary>Pitch-command log rate in Hz (0 = off). When &gt;0 the Pilot
    /// logs every computed pitch command (raw PID output, applied authority,
    /// slew-limited command, driving error) to the console.</summary>
    [Export] public float PitchLogHz { get; set; } = 0f;

    private InputController _input;
    private CameraRig _camera;
    private Node3D _plane;
    private FlightModel _fm;
    private Pilot _pilot;
    private Label _telemetry;
    private DebugAimLines _debugLines;

    public override void _Ready()
    {
        // This scene IS a client-side rig: force the shared component system
        // into client mode so the per-frame behavior (control-surface servos)
        // and the component visuals (airfoil plates, exhaust, cockpit marker)
        // run even though the scene was launched without the --client flag.
        Vehicles.Init(Mode.Client);

        AddChild(new WorldVisual { Name = "World" });

        _input = new InputController { Name = "Input" };
        AddChild(_input);
        _camera = new CameraRig { Name = "CameraRig" };
        AddChild(_camera);
        _camera.Setup(_input, null);

        BuildTelemetry();
        BuildSprites();
        BuildDebugBeams();
        Spawn();
    }

    /// <summary>Build the F9 debug overlay: the aim beam (cyan, from the camera)
    /// and the nose beam (yellow, from the aircraft) drawn as visible 3D beams,
    /// so the nose-on-aim error can be seen directly in the world.</summary>
    private void BuildDebugBeams()
    {
        _debugLines = new DebugAimLines { Name = "DebugAimLines" };
        _debugLines.VehiclePositionProvider = () => _fm != null ? _fm.Position : Vector3.Zero;
        _debugLines.NoseDirectionProvider = () => _fm != null ? _fm.Attitude.X : Vector3.Right;
        // Inspector-tunable geometry (the exports live on THIS driver, which is
        // the scene root you edit; the beam node is code-created).
        _debugLines.BeamLength = DebugBeamLength;
        _debugLines.BeamThickness = DebugBeamThickness;
        _debugLines.VisibleBeams = DebugBeamsVisible;
        AddChild(_debugLines);
        _input.DebugLinesToggle = () => _debugLines.Toggle();
    }

    /// <summary>Build the HUD sprite overlay (crosshair + heading indicator) —
    /// the same reusable HudSprites node the in-game HUD uses. Textures load
    /// from res://assets/hud/crosshair.png and .../heading.png if present.</summary>
    private void BuildSprites()
    {
        var sprites = new HudSprites { Name = "HudSprites" };
        sprites.HeadingProvider = () =>
        {
            if (_fm == null) return 0f;
            Vector3 fwd = _fm.Attitude.X;   // body +X in world space (the nose)
            return Mathf.Wrap(Mathf.RadToDeg(Mathf.Atan2(fwd.Z, fwd.X)), 0f, 360f);
        };
        sprites.NoseDirectionProvider = () =>
            _fm != null ? _fm.Attitude.X : Vector3.Right;
        sprites.VehiclePositionProvider = () =>
            _fm != null ? _fm.Position : Vector3.Zero;
        sprites.AimDirectionProvider = () =>
            _camera != null ? _camera.CameraFront
                            : (_input != null ? _input.AimLookDirection : Vector3.Right);
        sprites.AimCamera = _camera?.Camera;
        sprites.ScaleProvider = () =>
            _pilot != null ? (_pilot.CrosshairScale, _pilot.HeadingScale) : (1f, 1f);
        sprites.TextureProvider = () =>
            _pilot != null ? (_pilot.CrosshairTexture, _pilot.HeadingTexture) : (null, null);
        AddChild(sprites);
    }

    public override void _Process(double delta)
    {
        // Throttle is FORCED to full (100%) — the test scene always runs at max
        // thrust so the flight tests aren't confounded by throttle position.
        if (_fm != null)
            _fm.ThrottleTarget = 1f;

        // Feed the Pilot the direction the mouse is indicating (same as the
        // client): "air realistic" aim — the plane flies where the camera
        // POINTS (its look direction), not where the camera sits. Only while
        // the cursor is captured, so a menu mouse never steers the plane.
        //
        // FREE-LOOK (hold C): the camera orbits freely while the AIM is frozen,
        // so the flight target comes from the AIM angles (AimLookDirection),
        // not the camera's orbit direction — looking around never steers.
        //
        // MANUAL STICK OVERRIDE (WASDQE), PER AXIS: each key group overrides ONLY
        // its own axis — the surface on that axis is driven DIRECTLY to its full
        // commanded deflection (PID bypassed for that axis only), while the other
        // axes keep flying the mouse aim. Pressing A on top of a held W adds a
        // max roll WHILE the aircraft keeps pitching. Releasing a key's group
        // hands that axis back to the PID (fresh state).
        if (_pilot != null && _input.InGame)
        {
            // Scale the unit stick commands by the Pilot's full authority.
            // ONLY push the override while a stick key is actually held —
            // pushing zeros every frame would clobber the PID's telemetry
            // (Last*CmdDeg) and interfere with tuning. On release, hand the
            // axis back to the PID with fresh state (EndStickOverride).
            if (_input.StickKeysHeld)
            {
                float a = _pilot.MaxCommandDeg;
                var (sp, sr, sy) = _input.StickCommands;
                _pilot.SetStickOverride(sp * a, sr * a, sy * a);
            }
            else
            {
                _pilot.EndStickOverride();
            }
            // Feed the flight target from the CAMERA'S FRONT (its live look
            // direction) — the SAME ray the crosshair is projected along
            // (origin = camera, length 1,000,000 m). The ray's far end IS the
            // target, so when the aircraft converges on the aim the heading
            // sprite lands exactly on the crosshair. Frozen during free-look
            // (the aim angles, not the camera). Only pushed while no stick key
            // is held (the stick axes bypass the aim on their own; the aim still
            // feeds the non-stick axes).
            if (!_input.StickKeysHeld)
            {
                Vector3 aim = _input.FreeLookActive
                    ? _input.AimLookDirection
                    : _camera.CameraFront;
                // Feed the LIVE aim — all three axes track the crosshair.
                _pilot.SetDesiredDirection(aim);
            }
        }

        // Weapon system: LMB streams all guns, Space fires the selected
        // hardpoint's weapon, TAB cycles the hardpoint selection (same as the
        // client).
        if (_plane is AirplaneRig rig2)
        {
            var weapons = rig2.GetNodeOrNull<WeaponSystem>("Weapons");
            if (weapons != null)
                weapons.ProcessInput((float)delta, _input.GunsHeld, _input.FireSelectedHeld,
                    _input.FireSelectedPressed, _input.CycleHardpointPressed);
        }

        UpdateTelemetry();
    }

    public override void _UnhandledInput(InputEvent evt)
    {
        if (evt is InputEventKey key && key.Pressed && !key.Echo && key.Keycode == Key.R)
            Spawn();
    }

    /// <summary>(Re)spawn the aircraft at the configured position/velocity.</summary>
    public void Spawn()
    {
        if (_plane != null)
        {
            _plane.QueueFree();
            _plane = null;
        }
        if (AircraftScene == null)
        {
            GD.PushError("AircraftTest: no AircraftScene set on the test driver.");
            return;
        }

        _plane = AircraftScene.Instantiate<Node3D>();
        _plane.Position = SpawnPosition;
        AddChild(_plane);

        _fm = _plane.GetNodeOrNull<FlightModel>("FlightModel");
        _pilot = _plane is AirplaneRig rig ? rig.Cockpit : null;

        if (_fm != null)
        {
            // Seed the flight model's state. Its deferred init re-reads the
            // position/attitude from the node but never touches velocity, so
            // this seed survives (same trick as the headless fly test).
            _fm.SetState(SpawnPosition, SpawnVelocity, _plane.Basis);
            _fm.ThrottleTarget = InitialThrottle;
        }
        else
        {
            GD.PushWarning("AircraftTest: scene has no FlightModel — the aircraft will not simulate.");
        }
        if (_pilot == null)
            GD.PushWarning("AircraftTest: scene has no Pilot — the mouse will not steer the aircraft.");
        else if (PitchLogHz > 0f)
            _pilot.PitchLogHz = PitchLogHz;

        _camera.SetTarget(_plane);
        GD.Print($"AircraftTest: spawned '{_plane.Name}' at pos={SpawnPosition}, vel={SpawnVelocity}, throttle={InitialThrottle:F2}");
    }

    private void BuildTelemetry()
    {
        var layer = new CanvasLayer { Name = "Telemetry" };
        AddChild(layer);
        _telemetry = new Label
        {
            Position = new Vector2(16f, 16f),
        };
        _telemetry.AddThemeFontSizeOverride("font_size", 18);
        _telemetry.AddThemeColorOverride("font_color", Colors.White);
        layer.AddChild(_telemetry);
    }

    private void UpdateTelemetry()
    {
        if (_telemetry == null) return;
        if (_plane == null)
        {
            _telemetry.Text = "No aircraft — set AircraftScene on the test driver in the inspector.";
            return;
        }
        if (_fm == null)
        {
            _telemetry.Text = $"{_plane.Name}: no FlightModel found in the scene.";
            return;
        }

        float speed = _fm.Velocity.Length();

        float aoa = 0f;
        int n = 0;
        AirplaneRig? rig = _plane as AirplaneRig;
        if (rig != null)
        {
            foreach (var a in rig.Airfoils) { aoa += a.AoADeg; n++; }
        }
        aoa = n > 0 ? aoa / n : 0f;

        string pilot = _pilot == null ? "none"
            : _pilot.Engaged
                ? $"pitch {_pilot.LastPitchCmdDeg:F1}°  roll {_pilot.LastRollCmdDeg:F1}°  yaw {_pilot.LastYawCmdDeg:F1}°"
                : "idle (ESC to capture mouse)";

        // PILOT INNER-STATE debug: per-axis errors vs actuals — everything
        // needed to SEE why the nose is where it is.
        string dbg = _pilot == null ? ""
            : $"  |  pErr {_pilot.DebugPitchOffsetDeg:F1}° act {_pilot.DebugPitchActualDeg:F1}°  " +
              $"bank act {_pilot.DebugBankActualDeg:F1}°  " +
              $"yErr {_pilot.DebugYawOffsetDeg:F1}°  " +
              $"rates p{_pilot.DebugPitchRateDegPerSec:F1} b{_pilot.DebugBankRateDegPerSec:F1}°/s";

        _telemetry.Text =
            $"{_plane.Name}   {speed:F0} m/s   alt {_fm.Position.Y:F0} m   AoA {aoa:F1}°   " +
            $"thr {_fm.Throttle * 100f:F0}%   {(_fm.Grounded ? "grounded" : "airborne")}\n" +
            $"G: {_fm.LoadFactorG:F2}\n" +
            $"Pilot: {pilot}\n" +
            $"Pilot inner: {dbg}\n" +
            $"{WeaponLine(rig)}\n" +
            "ESC mouse · LShift/LCtrl throttle · R respawn · WASDQE manual stick · " +
            "LMB guns · Space fire selected · TAB cycle hardpoint";
    }

    /// <summary>
    /// One-line weapon selector readout: the name of the weapon mounted on the
    /// currently selected hardpoint (TAB cycles), plus its ammo when finite.
    /// </summary>
    private static string WeaponLine(AirplaneRig? rig)
    {
        if (rig == null) return "";
        var ws = rig.GetNodeOrNull<WeaponSystem>("Weapons");
        if (ws == null || ws.Hardpoints.Count == 0) return "Weapon: — (no hardpoints)";
        string name = ws.SelectedWeaponName;
        int ammo = ws.SelectedWeaponAmmo;
        string ammoStr = ammo == int.MaxValue ? "" : $"  [{ammo}]";
        return $"Weapon ({ws.Hardpoints.Count}): {(string.IsNullOrEmpty(name) ? "—" : name)}{ammoStr}";
    }
}
