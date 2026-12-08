using Godot;

namespace VehicularCombat.Client;

/// <summary>
/// Reusable HUD sprite overlay used by BOTH the in-game <see cref="Hud"/> and
/// the standalone aircraft test scene:
///
///   * CROSSHAIR (res://assets/hud/crosshair.png) — projected from a ray cast
///     FORWARD from the CAMERA's position along the CAMERA'S FRONT to a point
///     1,000,000 m away, then projected to screen space. The ray's far end IS
///     the aircraft's flight target (the Client feeds the same direction to the
///     Pilot), so converging on the aim centers the heading sprite on the
///     crosshair.
///
///   * HEADING INDICATOR (res://assets/hud/heading.png) — projected from a ray
///     cast from the AIRCRAFT's position along its NOSE direction to a point
///     1,000,000 m away, then projected to screen space. Shows where the nose
///     points in the world. A numeric "HDG" readout sits below it.
///
/// Missing textures are simply skipped (no errors) — the numeric heading
/// readout still shows either way.
/// </summary>
public partial class HudSprites : CanvasLayer
{
    public const string CrosshairTexturePath = "res://assets/hud/crosshair.png";
    public const string HeadingSpriteTexturePath = "res://assets/hud/heading.png";

    // --- Sprite scale (per-aircraft, via the Pilot) --------------------------
    // The scale multipliers live on the local aircraft's PILOT (per-aircraft
    // inspector exports in the vehicle scene, e.g. f5e.tscn) and are read each
    // frame via ScaleProvider. The [Export]s here are fallbacks used when no
    // provider is set (e.g. the node placed standalone in a scene).
    [Export] public float CrosshairScale { get; set; } = 1f;
    [Export] public float HeadingScale { get; set; } = 1f;

    /// <summary>Callback supplying the local aircraft's sprite scales
    /// (crosshair, heading) — read from its Pilot's exports each frame. When
    /// null, the [Export] defaults above are used.</summary>
    public System.Func<(float crosshair, float heading)>? ScaleProvider { get; set; }

    /// <summary>Callback supplying the local aircraft's HUD TEXTURES
    /// (crosshair, heading) — read from its Pilot's inspector exports each
    /// frame, so you can swap/center the sprite art from the vehicle scene's
    /// inspector without code changes. Null texture = fall back to the built-in
    /// asset. Null provider = always use the built-in assets.</summary>
    public System.Func<(Texture2D? crosshair, Texture2D? heading)>? TextureProvider { get; set; }

    /// <summary>Ray length for the forward projection (m). Huge, so the far
    /// point is effectively "at infinity" along the direction.</summary>
    private const float RayLength = 1000000f;

    private Sprite2D _crosshair;      // tracks the camera's forward (mouse aim)
    private Sprite2D _headingSprite;  // tracks the aircraft's nose direction
    private Label _headingLabel;      // numeric "HDG" readout below the sprite

    /// <summary>Callback supplying the aircraft's NOSE direction in world space
    /// (body +X). The heading indicator is projected from a ray cast from the
    /// aircraft's position along this direction. Set by the owner.</summary>
    public System.Func<Vector3> NoseDirectionProvider { get; set; } = () => Vector3.Right;

    /// <summary>Callback supplying the aircraft's world POSITION (the heading
    /// ray's origin). Set by the owner.</summary>
    public System.Func<Vector3> VehiclePositionProvider { get; set; } = () => Vector3.Zero;

    /// <summary>Callback supplying the AIM direction in world space (where the
    /// mouse points / the aircraft flies toward). The crosshair is projected
    /// from a ray cast from the CAMERA's position along this direction — and the
    /// Client feeds the SAME direction to the Pilot as the flight target, so the
    /// ray's far end is literally the target the aircraft converges on. Defaults
    /// to the camera's forward when unset.</summary>
    public System.Func<Vector3>? AimDirectionProvider { get; set; }

    /// <summary>Callback supplying the aircraft's nose heading (deg, 0..360,
    /// 0 = +X forward) for the numeric readout. Set by the owner.</summary>
    public System.Func<float> HeadingProvider { get; set; } = () => 0f;

    /// <summary>The camera to project through (set by the owner — the rig's
    /// active Camera3D). Without it both sprites fall back to screen center.</summary>
    public Camera3D AimCamera { get; set; }

    public override void _Ready()
    {
        // CROSSHAIR — tracks the camera's forward (the mouse aim).
        _crosshair = new Sprite2D { Centered = true };
        var crossTex = LoadTextureOrNull(CrosshairTexturePath);
        if (crossTex != null) _crosshair.Texture = crossTex;
        AddChild(_crosshair);

        // HEADING INDICATOR — tracks the aircraft's nose direction.
        _headingSprite = new Sprite2D { Centered = true };
        var headTex = LoadTextureOrNull(HeadingSpriteTexturePath);
        if (headTex != null) _headingSprite.Texture = headTex;
        AddChild(_headingSprite);

        // Numeric heading readout below the sprite.
        _headingLabel = new Label
        {
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _headingLabel.AddThemeFontSizeOverride("font_size", 20);
        _headingLabel.AddThemeColorOverride("font_color", Colors.White);
        AddChild(_headingLabel);
    }

    /// <summary>The crosshair's CURRENT texture (built-in asset or whatever the
    /// Pilot's TextureProvider supplied) — exposed for tests/debugging.</summary>
    public Texture2D? CrosshairCurrent => _crosshair?.Texture;

    /// <summary>The heading sprite's CURRENT texture.</summary>
    public Texture2D? HeadingCurrent => _headingSprite?.Texture;

    /// <summary>Load a texture if the file exists (no error spam when the
    /// user hasn't added their sprite yet).</summary>
    private static Texture2D? LoadTextureOrNull(string path)
    {
        if (!ResourceLoader.Exists(path)) return null;
        return GD.Load<Texture2D>(path);
    }

    /// <summary>True when a screen-space point falls within the viewport (with
    /// a small margin so the sprite isn't clipped at the exact edge).</summary>
    private static bool IsOnScreen(Vector2 screenPoint, Vector2 size)
    {
        const float margin = 8f;
        return screenPoint.X >= -margin && screenPoint.X <= size.X + margin &&
               screenPoint.Y >= -margin && screenPoint.Y <= size.Y + margin;
    }

    /// <summary>Project a world point to screen space. Returns false (and the
    /// fallback) when the point is behind the camera or no camera is set.</summary>
    private bool ProjectToScreen(Vector3 worldPoint, out Vector2 screen)
    {
        screen = Vector2.Zero;
        if (AimCamera == null) return false;
        // The camera looks down its local -Z. A point is IN FRONT when the
        // vector from the camera to the point has a NEGATIVE component along
        // the camera's +Z (i.e. dot(toPoint, GlobalBasis.Z) < 0). Behind the
        // camera, UnprojectPosition returns garbage — reject it.
        Vector3 toPoint = worldPoint - AimCamera.GlobalPosition;
        float zDot = AimCamera.GlobalBasis.Z.Dot(toPoint);
        if (zDot >= -1e-3f) return false; // behind the camera (local +Z points backward)
        screen = AimCamera.UnprojectPosition(worldPoint);
        return true;
    }

    public override void _Process(double delta)
    {
        var win = GetWindow();
        if (win == null) return;
        Vector2 size = new Vector2(win.Size.X, win.Size.Y);

        // Sprite scales: read live from the local aircraft's Pilot (via the
        // ScaleProvider) so inspector changes apply without a restart. Falls
        // back to the [Export] defaults when no provider is set.
        float crossScale = CrosshairScale, headScale = HeadingScale;
        if (ScaleProvider != null)
            (crossScale, headScale) = ScaleProvider.Invoke();
        if (_crosshair != null) _crosshair.Scale = new Vector2(crossScale, crossScale);
        if (_headingSprite != null) _headingSprite.Scale = new Vector2(headScale, headScale);

        // HUD TEXTURES: apply whatever the local aircraft's Pilot exposes in its
        // inspector (TextureProvider). A null texture leaves the built-in asset
        // in place — so "unset" on the Pilot means "use the default art".
        if (TextureProvider != null)
        {
            var (crossTex, headTex) = TextureProvider.Invoke();
            if (_crosshair != null && crossTex != null && _crosshair.Texture != crossTex)
                _crosshair.Texture = crossTex;
            if (_headingSprite != null && headTex != null && _headingSprite.Texture != headTex)
                _headingSprite.Texture = headTex;
        }

        // CROSSHAIR: raycast from the CAMERA's position along the CAMERA'S FRONT
        // (its live look direction) to a point 1,000,000 m away, project to
        // screen. The far point IS the plane's flight target (the Client feeds
        // the same CameraFront to the Pilot), so when the aircraft converges on
        // the aim the heading sprite lands exactly on the crosshair. Falls back
        // to the aim angles when no provider is set.
        if (_crosshair != null)
        {
            if (AimCamera != null)
            {
                Vector3 dir = AimDirectionProvider?.Invoke() ?? -AimCamera.GlobalBasis.Z;
                Vector3 farPoint = AimCamera.GlobalPosition + dir * RayLength;
                if (ProjectToScreen(farPoint, out Vector2 sp))
                    _crosshair.Position = sp;
                else
                    _crosshair.Position = size * 0.5f;
                _crosshair.Visible = true;
            }
            else
            {
                _crosshair.Position = size * 0.5f;
                _crosshair.Visible = true;
            }
        }

        // HEADING INDICATOR: raycast from the aircraft's position along its
        // nose direction, project to screen. Shows where the nose points. When
        // the projected position falls OFF-SCREEN (the nose points away from
        // the camera's view), the sprite is HIDDEN rather than clamped to an
        // edge.
        if (_headingSprite != null)
        {
            Vector3 nose = NoseDirectionProvider?.Invoke() ?? Vector3.Right;
            Vector3 origin = VehiclePositionProvider?.Invoke() ?? Vector3.Zero;
            Vector3 farPoint = origin + nose * RayLength;
            if (ProjectToScreen(farPoint, out Vector2 sp) && IsOnScreen(sp, size))
            {
                _headingSprite.Position = sp;
                _headingSprite.Visible = true;
            }
            else
            {
                _headingSprite.Visible = false; // off-screen: hide the sprite
            }
        }

        // Numeric readout: centered near the top, below the heading sprite's
        // usual area (kept at a fixed spot so it's always readable).
        if (_headingLabel != null)
        {
            _headingLabel.Position = new Vector2(size.X * 0.5f - 100f, size.Y * 0.5f + 60f);
            _headingLabel.Size = new Vector2(200f, 30f);
            _headingLabel.Text = $"HDG {HeadingProvider():F0}°";
        }
    }
}