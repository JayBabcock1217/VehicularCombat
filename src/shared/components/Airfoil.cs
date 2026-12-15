using Godot;
using System.Collections.Generic;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// An aerodynamic surface: wing section, tailplane, or fuselage section.
///
/// GEOMETRY: the area is a planar QUAD defined by four child Node3Ds
/// (Corner0 = LE inboard, Corner1 = TE inboard, Corner2 = TE outboard,
/// Corner3 = LE outboard). In the editor you drag the corners with the native
/// Transform tool; the plate + control-surface meshes rebuild live. Corners
/// missing from the scene are created at defaults on ready and persist when
/// the scene is saved.
///
/// AERO: every physics substep the host <see cref="FlightModel"/> calls
/// <see cref="ComputeAero"/> which tracks this section's ANGLE OF ATTACK in
/// real time, evaluates the <see cref="AirfoilPolar"/> (Cl/Cd vs AoA graph),
/// applies the current control-surface deflections, and returns the FINAL
/// lift+drag force vector (world) and the moment about the body origin.
///
/// CONTROL SURFACES: the <see cref="Surfaces"/> array holds
/// <see cref="AirfoilControlSurface"/> resources (flap/aileron/elevator
/// regions, authority, servo rate, pilot mapping). Their actual deflections
/// are rate-limited (ESC) toward the pilot's commands each frame, and they
/// render as colored quads on the plate that visibly deflect.
///
/// Orientation: +X forward, +Y up, +Z left. The quad's normal is chosen to
/// point UP in body space (<see cref="NormalUp"/>) so both wings lift up.
/// </summary>
// [Tool]: the plate, corner handles and control-surface quads must be visible
// in the editor so you can drag the corners with the Transform tool and see
// the section live. In-editor _Process only polls for edits (see below); all
// physics/servo work stays gated on Vehicles.IsServer / IsClient at runtime.
[Tool]
[GlobalClass]
public partial class Airfoil : VehicleComponent
{
    /// <summary>Result of one aero evaluation for this airfoil.</summary>
    public struct AeroResult
    {
        public Vector3 ForceWorld;   // lift + drag, world space
        public Vector3 MomentBody;   // about the body origin (CoM), body space
        public float AoADeg;
        public float Cl;
        public float Cd;
        public float Speed;
    }

    private static readonly string[] CornerNames = { "Corner0", "Corner1", "Corner2", "Corner3" };
    // Default quad (m): a 4 m chord x 4 m span section, LE at origin.
    private static readonly Vector3[] CornerDefaults =
    {
        new Vector3(0f, 0f, 0f),     // LE inboard
        new Vector3(4f, 0f, 0f),     // TE inboard
        new Vector3(4f, 0f, 4f),     // TE outboard
        new Vector3(0f, 0f, 4f),     // LE outboard
    };

    // NOTE: there is deliberately NO constructor here. The four corner
    // children are created on ready by EnsureCorners() (idempotent). The C#
    // constructor runs BEFORE the scene loader adds the corners that are saved
    // in the .tscn, so creating them in the constructor produced a DUPLICATE
    // set for any airfoil that already had saved corners (8 Corner nodes
    // total), and the gizmo/plate resolved corners by name (first match wins)
    // — always the constructor's defaults, never the saved ones.

    [Export] public AirfoilPolar Polar { get; set; } = new();

    /// <summary>Trailing-edge devices on this section (each is an editable resource block).</summary>
    [Export] public AirfoilControlSurface[] Surfaces { get; set; } = new AirfoilControlSurface[0];

    /// <summary>Force the quad normal to point up (+Y) in body space (both wings lift up).</summary>
    [Export] public bool NormalUp { get; set; } = true;

    /// <summary>Draw the plate + corner handles + indicators (auto on for client/editor).</summary>
    [Export] public bool ShowVisual { get; set; } = true;

    // --- Cached geometry (body-local) ----------------------------------------
    private Node3D[] _cornerNodes = new Node3D[4];
    private Vector3[] _corners = new Vector3[4];
    private Vector3 _chord, _span, _normal, _center;
    private Vector3 _centerBody;  // center of area in BODY space (for the moment)
    private float _area;
    private Basis _basisLocal;   // airfoil rotation relative to the rig (body)

    // --- Telemetry (last ComputeAero) ----------------------------------------
    public float AoADeg { get; private set; }
    public float Cl { get; private set; }
    public float Cd { get; private set; }
    public float Speed { get; private set; }

    // --- Visuals --------------------------------------------------------------
    private MeshInstance3D _plateMi;
    private MeshInstance3D[] _surfaceMis;
    private float[] _builtDefl;   // deflections baked into the current meshes
    private float[] _builtVisual; // visual-signed deflections baked into the meshes
    private bool[] _surfaceBuilt; // whether each surface mesh has been built yet

    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.Airfoil;
        if (Polar == null) Polar = new AirfoilPolar();
        EnsureDefaults();
        base._Ready();

        // Each airfoil must own its control surfaces (see DeduplicateSurfaces):
        // a mirrored wing pair shares one surface resource, which would make the
        // two ailerons deflect identically instead of differentially. Skipped in
        // the editor so the shared resource stays editable and saving the scene
        // can't split it into inline copies. Note: OS.HasFeature("editor") is NOT
        // reliable here (this dev build reports it true at runtime), so the real
        // editor is detected via EditedSceneRoot (set only in the editor).
        var tree = GetTree();
        bool inEditor = tree != null && tree.EditedSceneRoot != null;
        if (!inEditor) DeduplicateSurfaces();

        EnsureCorners();
        CacheGeometry();
        if (WantsVisuals()) BuildVisuals();
    }

    public override void _Process(double delta)
    {
        PollEditorEdits(); // editor only: live rebuild when exports change

        // Servo/ESC actuation: each surface's actual deflection chases its
        // commanded target at the servo rate. Runs on client + fly-test
        // (non-server); cheap no-op when nothing is commanded.
        if (Vehicles.IsServer) return;
        if (ManualMode) return; // the offline tuner drives ManualStep() instead
        StepServos((float)delta);
    }

    /// <summary>When true, _Process does not step the servos; the offline tuner
    /// drives <see cref="ManualStep"/> for deterministic trials.</summary>
    public bool ManualMode { get; set; }

    /// <summary>Step the servos by dt seconds (offline tuner hook).</summary>
    public void ManualStep(float dt) => StepServos(dt);

    /// <summary>
    /// Give this airfoil its OWN copies of any control surface it shares with
    /// another airfoil on the same rig.
    ///
    /// WHY: a mirrored wing pair is usually built from one shared
    /// <see cref="AirfoilControlSurface"/> resource (the .tscn references the same
    /// sub-resource for both wings). The Pilot routes the roll command with the
    /// correct OPPOSITE wing-side sign for each airfoil, but both wings then write
    /// into the SAME resource — the second SetSurfaceTarget overwrites the first,
    /// so both ailerons deflect identically (a pitch/roll moment, not a differential
    /// roll) and they visually rotate the wrong way. Cloning the resource per
    /// airfoil makes each wing's aileron an independent instance, so the per-wing
    /// signs take effect.
    ///
    /// Only surfaces actually referenced by more than one airfoil on the rig are
    /// cloned; single-use surfaces are left as-is (so elevators on a symmetric
    /// tail — which must move together — stay shared, and flaps are untouched).
    /// Runs at runtime (client / fly-test), NOT in the editor, so the shared
    /// resource stays editable and saving the scene can't split it into inline
    /// copies. The rig's own _Ready runs AFTER the children's, so the host/
    /// component list isn't populated yet — we walk the tree directly instead.
    /// </summary>
    private void DeduplicateSurfaces()
    {
        if (Surfaces == null || Surfaces.Length == 0) return;
        // Nearest ancestor rig (the scene root is an AirplaneRig). The tree is
        // fully built before any _Ready runs, so every sibling airfoil and its
        // Surfaces already exist even though the rig hasn't collected them yet.
        Node3D rig = this;
        while (rig != null && rig is not VehicleRig)
            rig = rig.GetParent() as Node3D;
        if (rig == null) return;

        // Every Airfoil under the rig (this one included).
        var airfoils = new List<Airfoil>();
        CollectAirfoils(rig, airfoils);

        // Count how many airfoils reference each surface instance.
        var refCount = new Dictionary<ulong, int>();
        foreach (var other in airfoils)
        {
            if (other == null || other.Surfaces == null) continue;
            foreach (var s in other.Surfaces)
            {
                if (s == null) continue;
                ulong id = s.GetInstanceId();
                refCount.TryGetValue(id, out int n);
                refCount[id] = n + 1;
            }
        }

        bool changed = false;
        var mine = new AirfoilControlSurface[Surfaces.Length];
        for (int i = 0; i < Surfaces.Length; i++)
        {
            var s = Surfaces[i];
            if (s == null) { mine[i] = null; continue; }
            ulong id = s.GetInstanceId();
            int n = refCount.TryGetValue(id, out int nn) ? nn : 0;
            if (n > 1)
            {
                // Shared with another airfoil → clone it so this airfoil owns its own.
                mine[i] = (AirfoilControlSurface)s.Duplicate();
                changed = true;
            }
            else
                mine[i] = s;
        }
        if (changed) Surfaces = mine;
    }

    private static void CollectAirfoils(Node node, List<Airfoil> outList)
    {
        foreach (var child in node.GetChildren())
        {
            if (child is Airfoil af) outList.Add(af);
            if (child is Node cn) CollectAirfoils(cn, outList);
        }
    }

    /// <summary>True when this node should render its plate/indicators.</summary>
    public bool WantsVisuals() => ShowVisual && (Vehicles.IsClient || OS.HasFeature("editor"));

    // ======================================================================
    // Corners (editor-draggable) + geometry cache
    // ======================================================================

    private void EnsureCorners()
    {
        for (int i = 0; i < 4; i++)
        {
            var existing = GetNodeOrNull<Node3D>(CornerNames[i]);
            if (existing is not MeshInstance3D)
            {
                // The corner IS the handle: a small opaque sphere that is
                // always visible in the 3D viewport, so it can be clicked to
                // select and dragged with the native Transform tool. (A plain
                // Node3D is invisible; a Marker3D's cross is only drawn as a
                // gizmo once the node is ALREADY selected, so it is useless as
                // a click target. A custom gizmo plugin was removed in favor
                // of these.) If a corner saved by an older build is a plain
                // Node3D or Marker3D, migrate it in place (same name +
                // position) so it becomes visible.
                var pos = existing != null ? existing.Position : CornerDefaults[i];
                if (existing != null)
                {
                    RemoveChild(existing);
                    existing.Free();
                }
                var dot = new MeshInstance3D
                {
                    Name = CornerNames[i],
                    Position = pos,
                    Mesh = new SphereMesh { Radius = 0.12f, Height = 0.24f },
                    MaterialOverride = CompMat.Translucent(new Color(0.2f, 0.9f, 1.0f, 0.5f), 0.4f),
                };
                AddChild(dot);
                existing = dot;
            }
            // Visible in the editor only; must not render in-game.
            ((MeshInstance3D)existing).Visible = OS.HasFeature("editor");

            // Make the corner part of the edited scene. The 3D viewport's click
            // picking resolves a picked mesh to the nearest ANCESTOR whose
            // owner is the edited scene root — a node created at runtime (by
            // this script) has no owner, so clicking its dot selected the
            // Airfoil instead of the corner. Owning the scene root makes the
            // dot itself selectable AND saves it into the .tscn.
            if (OS.HasFeature("editor"))
            {
                var sceneRoot = GetTree()?.EditedSceneRoot;
                if (sceneRoot != null && existing.Owner != sceneRoot)
                    existing.Owner = sceneRoot;
            }
            _cornerNodes[i] = existing;
        }
    }

    // Editor-only live feedback for [Export] edits AND corner drags. Godot C# has
    // no per-property "value changed" callback, and Node3D exposes no
    // TransformChanged event (only notifications), so in the editor we poll both
    // the exports that affect the visuals and the four corner positions each
    // frame, rebuilding when anything changes. Zero cost in-game: this only runs
    // under OS.HasFeature("editor").
    private string _visualSig = "";

    private void PollEditorEdits()
    {
        if (!OS.HasFeature("editor")) return;

        if (_visualRoot == null) return;

        int want = Surfaces?.Length ?? 0;
        if (_surfaceMis == null || _surfaceMis.Length != want)
        {
            // The surface array was resized in the inspector → rebuild visual nodes.
            var old = _visualRoot;
            _visualRoot = null;
            old.QueueFree();
            BuildVisuals();
            return;
        }

        var sb = new System.Text.StringBuilder(96);
        sb.Append(NormalUp ? 1 : 0).Append('|').Append(want);
        // Corner positions (dragged with the Transform tool) are part of the
        // visual signature too, so a drag rebuilds the plate + surfaces live.
        for (int i = 0; i < 4 && _cornerNodes[i] != null; i++)
            sb.Append('|').Append(_cornerNodes[i].Position);
        if (Surfaces != null)
            foreach (var s in Surfaces)
                if (s != null)
                    sb.Append('|').Append(s.Kind).Append(s.ChordStart).Append(s.ChordEnd)
                      .Append(s.SpanStart).Append(s.SpanEnd)
                      .Append(s.MaxDeflectionDeg).Append(s.MinDeflectionDeg)
                      .Append(s.VisualSign);
        string sig = sb.ToString();
        if (sig != _visualSig)
        {
            _visualSig = sig;
            CacheGeometry();
            RebuildMeshes();
        }
    }

    /// <summary>Re-read the four corner nodes and recompute chord/span/normal/area/center.</summary>
    public void CacheGeometry()
    {
        if (_cornerNodes[0] == null) return;
        for (int i = 0; i < 4; i++)
        {
            // Corners are children of THIS node: use their LOCAL positions.
            _corners[i] = _cornerNodes[i].Position;
        }
        _basisLocal = Basis; // this node's rotation relative to the rig (body space)

        Vector3 leMid = (_corners[0] + _corners[3]) * 0.5f;
        Vector3 teMid = (_corners[1] + _corners[2]) * 0.5f;
        Vector3 inMid = (_corners[0] + _corners[1]) * 0.5f;
        Vector3 outMid = (_corners[2] + _corners[3]) * 0.5f;

        _chord = (teMid - leMid).Normalized();
        if (_chord.IsZeroApprox()) _chord = Vector3.Right;
        _span = (outMid - inMid).Normalized();
        if (_span.IsZeroApprox()) _span = Vector3.Forward;

        _normal = _span.Cross(_chord).Normalized();
        if (_normal.IsZeroApprox()) _normal = Vector3.Up;
        if (NormalUp && _normal.Y < 0f) _normal = -_normal;

        // Exact planar-quad area via the diagonal cross product.
        _area = 0.5f * (_corners[2] - _corners[0]).Cross(_corners[3] - _corners[1]).Length();
        if (_area < 0.01f) _area = 0.01f;

        _center = (_corners[0] + _corners[1] + _corners[2] + _corners[3]) * 0.25f;

        // Body-space center of area: the airfoil node's body-local position plus
        // its rotated local center. The FLIGHT MODEL uses this to take moments
        // about the body origin (CoM) — ailerons/elevators only steer the plane
        // because their lift acts AWAY from the CoM (wing tips / tail).
        _centerBody = Position + _basisLocal * _center;
    }

    /// <summary>The four corner positions in airfoil-local space (C0..C3).</summary>
    public Vector3[] CornersLocal => _corners;

    /// <summary>Cached quad area (m²).</summary>
    public float Area => _area;

    /// <summary>Center of area in airfoil-local space.</summary>
    public Vector3 CenterLocal => _center;

    /// <summary>Center of area in BODY space (used by the flight model for moments).</summary>
    public Vector3 CenterBody => _centerBody;

    /// <summary>Step the servo/ESC actuation for all control surfaces (called per frame).</summary>
    public void StepServos(float dt)
    {
        if (Surfaces == null || dt <= 0f) return;
        bool changed = false;
        foreach (var s in Surfaces)
        {
            if (s == null) continue;
            float before = s.CurrentDeflectionDeg;
            s.StepServo(dt);
            if (s.CurrentDeflectionDeg != before) changed = true;
        }
        if (changed && _visualRoot != null) UpdateSurfaceMeshes();
    }

    /// <summary>Point on the quad at chord fraction c (0=LE) and span fraction s (0=inboard).
    /// Fractions are clamped to [0,1] so out-of-range inspector values can't poke through.</summary>
    public Vector3 QuadPoint(float c, float s)
    {
        c = Mathf.Clamp(c, 0f, 1f);
        s = Mathf.Clamp(s, 0f, 1f);
        Vector3 le = _corners[0].Lerp(_corners[3], s);
        Vector3 te = _corners[1].Lerp(_corners[2], s);
        return le.Lerp(te, c);
    }

    // ======================================================================
    // Control surfaces
    // ======================================================================

    /// <summary>Command surface i (deg). Clamped to its authority limits.</summary>
    public void SetSurfaceTarget(int i, float cmdDeg)
    {
        if (Surfaces == null || i < 0 || i >= Surfaces.Length) return;
        var s = Surfaces[i];
        if (s == null || s.Kind == ControlSurfaceKind.None) return;
        s.TargetDeflectionDeg = s.ClampCommand(cmdDeg);
    }

    /// <summary>Zero every surface's target AND actual deflection (test/tooling
    /// hook — the offline tuner resets all surfaces between gain trials).</summary>
    public void ResetSurfaces()
    {
        if (Surfaces == null) return;
        foreach (var s in Surfaces)
        {
            if (s == null) continue;
            s.TargetDeflectionDeg = 0f;
            s.CurrentDeflectionDeg = 0f;
        }
    }

    /// <summary>True if this airfoil carries at least one rudder surface (used
    /// by the FlightModel's RudderMomentGain to scale the rudder's yaw
    /// authority without touching the wing/fin lift).</summary>
    public bool HasRudderSurface()
    {
        if (Surfaces == null) return false;
        foreach (var s in Surfaces)
            if (s != null && s.Kind == ControlSurfaceKind.Rudder) return true;
        return false;
    }

    /// <summary>Current rudder deflection (deg), or 0 if no rudder. Used by the
    /// FlightModel's direct rudder moment.</summary>
    public float GetRudderDeflectionDeg()
    {
        if (Surfaces == null) return 0f;
        foreach (var s in Surfaces)
            if (s != null && s.Kind == ControlSurfaceKind.Rudder) return s.CurrentDeflectionDeg;
        return 0f;
    }

    /// <summary>
    /// Wing-side sign for aileron routing: +1 right wing, −1 left wing.
    ///
    /// Uses the BODY-space center Z (live transform), NOT the local center Z.
    /// WHY: a mirrored wing pair (identical local corners, mirrored node
    /// transform — the common way to build left/right wings) has the SAME local
    /// center Z on both wings, so a local-space sign would give them the SAME
    /// aileron direction and kill differential roll. The body-space center Z
    /// differs between the wings (+Z = left), so the sign is correct for both
    /// mirrored and non-mirrored layouts.
    /// </summary>
    public float AileronLateralSign()
    {
        Vector3 centerBody = Position + Basis * _center;
        return centerBody.Z >= 0f ? -1f : 1f;
    }

    // ======================================================================
    // Aerodynamics (called by the FlightModel every substep)
    // ======================================================================

    /// <summary>
    /// Evaluate lift/drag for this section given the body's world velocity and
    /// attitude. Tracks AOA in real time, applies control-surface deflections,
    /// and returns the final force (world) + moment about the CoM
    /// (<paramref name="comBody"/>, body space). The moment MUST be about the CoM
    /// for the rigid-body dynamics to be correct — the CoM is the rotation center.
    /// </summary>
    public AeroResult ComputeAero(Vector3 velWorld, Basis attitude, float airDensity, Vector3 comBody)
    {
        var r = new AeroResult();
        if (_area <= 0.001f) return r;

        // Refresh the body-space geometry from the live node transform each eval
        // (cheap field reads) so moving/rotating the airfoil node is always
        // reflected — not just when the corners or exports change.
        _basisLocal = Basis;
        Vector3 centerBody = Position + _basisLocal * _center;

        // Relative wind in airfoil-local space (air is still; the section moves).
        Vector3 vLocal = _basisLocal.Transposed() * (attitude.Transposed() * velWorld);
        Vector3 W = -vLocal;
        float speed = W.Length();
        r.Speed = speed;
        if (speed < 0.05f) return r; // no relative wind → no aero force

        Vector3 Wn = W / speed;
        // AOA: project the wind onto the chord-normal plane.
        //   straight flight → 0°; nose-up → positive.
        Vector3 Wp = W - W.Dot(_span) * _span;
        float aoa = Mathf.Atan2(Wp.Dot(_normal), -Wp.Dot(_chord));

        // Control surfaces shift the effective AoA (flaps/elevators add camber;
        // ailerons act locally) and add deflection drag.
        float aoaEff = aoa;
        float cdExtra = 0f;
        if (Surfaces != null)
        {
            foreach (var s in Surfaces)
            {
                if (s == null || s.Kind == ControlSurfaceKind.None) continue;
                float defRad = Mathf.DegToRad(s.CurrentDeflectionDeg);
                aoaEff += defRad * KindAoaFactor(s.Kind) * s.AreaFraction;
                cdExtra += 0.008f * defRad * defRad * s.AreaFraction;
            }
        }

        float cl = Polar.GetCl(aoaEff);
        float cd = Polar.GetCd(aoaEff) + cdExtra;
        float q = 0.5f * airDensity * speed * speed;

        // Lift is along the (upward) normal; drag opposes the relative wind.
        Vector3 fLocal = q * _area * (cl * _normal + cd * Wn);
        Vector3 fBody = _basisLocal * fLocal;
        Vector3 fWorld = attitude * fBody;

        r.ForceWorld = fWorld;
        // Moment about the CoM (NOT the body origin): the lever arm is from the
        // CoM to the center of area. Taking it about the CoM is what makes the
        // rigid-body dynamics correct AND sets the static-stability margin.
        r.MomentBody = (centerBody - comBody).Cross(fBody);
        r.AoADeg = Mathf.RadToDeg(aoa);
        r.Cl = cl;
        r.Cd = cd;

        AoADeg = r.AoADeg;
        Cl = cl;
        Cd = cd;
        Speed = speed;
        return r;
    }

    /// <summary>How strongly a kind of device changes section AoA per radian of deflection.</summary>
    private static float KindAoaFactor(ControlSurfaceKind kind) => kind switch
    {
        ControlSurfaceKind.Flap => 0.9f,
        ControlSurfaceKind.Aileron => 1.0f,
        ControlSurfaceKind.Elevator => 1.0f,
        ControlSurfaceKind.Rudder => 1.0f,
        _ => 1.0f,
    };

    // ======================================================================
    // Visuals (client + editor)
    // ======================================================================

    private Node3D _visualRoot;

    /// <summary>Editor-side refresh hook: drop the current visual root and rebuild.</summary>
    protected override void RebuildVisuals()
    {
        _visualRoot = null;
        BuildVisuals();
    }

    private void BuildVisuals()
    {
        if (_visualRoot != null) return;
        _visualRoot = new Node3D { Name = "AirfoilVisual" };
        AddChild(_visualRoot);

        _plateMi = new MeshInstance3D { Name = "Plate" };
        _plateMi.MaterialOverride = CompMat.TranslucentOnTop(new Color(0.4f, 0.7f, 1f, 0.22f));
        _visualRoot.AddChild(_plateMi);

        int surfCount = Mathf.Max(Surfaces?.Length ?? 0, 0);
        _surfaceMis = new MeshInstance3D[surfCount];
        _builtDefl = new float[surfCount];
        _builtVisual = new float[surfCount];
        _surfaceBuilt = new bool[surfCount];
        for (int i = 0; i < _surfaceMis.Length; i++)
        {
            var s = (Surfaces != null && i < Surfaces.Length) ? Surfaces[i] : null;
            var mi = new MeshInstance3D { Name = "Surface_" + (s != null ? s.Label : i) };
            mi.MaterialOverride = CompMat.TranslucentOnTop(SurfaceColor(s != null ? s.Kind : ControlSurfaceKind.None), 0.6f);
            _visualRoot.AddChild(mi);
            _surfaceMis[i] = mi;
        }

        // Chord + normal indicator arrows at the center of area.
        var chord = new MeshInstance3D
        {
            Name = "ChordIndicator",
            Mesh = new BoxMesh { Size = new Vector3(1.4f, 0.08f, 0.08f), Material = CompMat.Std(new Color(0.9f, 0.9f, 0.9f), 0.5f) },
        };
        _visualRoot.AddChild(chord);
        var normal = new MeshInstance3D
        {
            Name = "NormalIndicator",
            Mesh = new BoxMesh { Size = new Vector3(0.08f, 1.0f, 0.08f), Material = CompMat.Std(new Color(0.4f, 1f, 0.4f), 0.5f) },
        };
        _visualRoot.AddChild(normal);

        RebuildMeshes();
    }

    public static Color SurfaceColor(ControlSurfaceKind kind) => kind switch
    {
        ControlSurfaceKind.Flap => new Color(1f, 0.7f, 0.2f, 0.85f),
        ControlSurfaceKind.Aileron => new Color(0.3f, 0.9f, 1f, 0.85f),
        ControlSurfaceKind.Elevator => new Color(0.4f, 1f, 0.5f, 0.85f),
        ControlSurfaceKind.Rudder => new Color(0.9f, 0.5f, 1f, 0.85f),
        _ => new Color(1f, 1f, 1f, 0.6f),
    };

    /// <summary>Rebuild all meshes from the cached geometry + current deflections.</summary>
    private void RebuildMeshes()
    {
        if (_visualRoot == null) return;
        if (_plateMi != null)
            _plateMi.Mesh = BuildQuadMesh(_corners[0], _corners[1], _corners[2], _corners[3]);

        var chordInd = _visualRoot.GetNodeOrNull<MeshInstance3D>("ChordIndicator");
        var normalInd = _visualRoot.GetNodeOrNull<MeshInstance3D>("NormalIndicator");
        if (chordInd != null)
        {
            chordInd.Position = _center;
            chordInd.Scale = new Vector3(Mathf.Max(_chord.Length(), 0.01f), 1f, 1f);
            // Orient the box's +X along the chord.
            var b = new Basis();
            b.X = _chord;
            b.Y = _normal;
            b.Z = _span;
            chordInd.Basis = b;
        }
        if (normalInd != null)
            normalInd.Position = _center + _normal * 0.5f;

        UpdateSurfaceMeshes();
    }

    /// <summary>Rebuild just the control-surface quads (called when deflections move).</summary>
    private void UpdateSurfaceMeshes()
    {
        if (_surfaceMis == null || Surfaces == null) return;
        for (int i = 0; i < _surfaceMis.Length && i < Surfaces.Length; i++)
        {
            var s = Surfaces[i];
            if (s == null || s.Kind == ControlSurfaceKind.None)
            {
                if (_surfaceMis[i] != null) _surfaceMis[i].Mesh = null;
                continue;
            }
            // Build on the first pass, then only rebuild when the baked
            // deflection has actually moved (hysteresis). The first build is
            // required because the deflection starts at 0, which would otherwise
            // trip the hysteresis guard before any mesh exists. The baked VISUAL
            // sign is tracked too, so flipping VisualSign in the editor refreshes
            // the mesh even at zero deflection.
            float visualDeg = s.CurrentDeflectionDeg * s.VisualSign;
            if (_surfaceBuilt != null && _surfaceBuilt[i] &&
                Mathf.Abs(s.CurrentDeflectionDeg - _builtDefl[i]) < 0.2f &&
                Mathf.Abs(visualDeg - _builtVisual[i]) < 0.2f)
                continue;
            _builtDefl[i] = s.CurrentDeflectionDeg;
            _builtVisual[i] = visualDeg;
            if (_surfaceBuilt != null) _surfaceBuilt[i] = true;

            Vector3 a = QuadPoint(s.ChordStart, s.SpanStart);
            Vector3 b = QuadPoint(s.ChordEnd, s.SpanStart);
            Vector3 c = QuadPoint(s.ChordEnd, s.SpanEnd);
            Vector3 d = QuadPoint(s.ChordStart, s.SpanEnd);

            // Rotate the TE edge (b, c) about the LE span axis (a→d) by the
            // deflection: positive = trailing edge DOWN (toward −normal). The
            // surface's VisualSign flips the DRAWN direction only (physics is
            // untouched); default +1, set −1 on the F5's elevators, which drew
            // backwards with the physics sign.
            Vector3 axis = (d - a).Normalized();
            if (axis.IsZeroApprox()) axis = _span;
            var rot = new Quaternion(axis, -Mathf.DegToRad(s.CurrentDeflectionDeg * s.VisualSign));
            b = a + rot * (b - a);
            c = a + rot * (c - a);

            _surfaceMis[i].Mesh = BuildQuadMesh(a, b, c, d);
        }
    }

    private static Mesh BuildQuadMesh(Vector3 a, Vector3 b, Vector3 c, Vector3 d)
    {
        var st = new SurfaceTool();
        st.Begin(Mesh.PrimitiveType.Triangles);
        // Two triangles (a,b,c) (a,c,d). Cull is disabled in the material,
        // so winding only affects the default normal — fine for a thin plate.
        st.AddVertex(a); st.AddVertex(b); st.AddVertex(c);
        st.AddVertex(a); st.AddVertex(c); st.AddVertex(d);
        return st.Commit();
    }
}
