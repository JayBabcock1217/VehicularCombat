using Godot;

namespace VehicularCombat.Client;

/// <summary>
/// DEBUG overlay: draws the aircraft's NOSE ray as a visible 3D BEAM in the
/// world:
///
///   * NOSE BEAM (yellow) — from the AIRCRAFT's position along its NOSE
///     direction (where the heading indicator points).
///
/// Toggle with the debug key (F9).
///
/// Implemented as a thin BOX mesh (not PrimitiveType.Lines — GL clamps line
/// width to 1 px on most drivers, making lines nearly invisible). The beam is
/// unshaded and depth-test off, so it reads clearly against sky and ground.
/// </summary>
public partial class DebugAimLines : Node3D
{
    /// <summary>Aircraft position (the nose beam's origin). Set by the owner.</summary>
    public System.Func<Vector3> VehiclePositionProvider { get; set; } = () => Vector3.Zero;

    /// <summary>Nose direction in world space (body +X).</summary>
    public System.Func<Vector3> NoseDirectionProvider { get; set; } = () => Vector3.Right;

    /// <summary>Beam length in meters (how far the ray is drawn). Default 2000.</summary>
    [Export] public float BeamLength { get; set; } = 2000f;

    /// <summary>Beam thickness in meters (the box cross-section). Default 2 m —
    /// visible at any distance without being a wall up close.</summary>
    [Export] public float BeamThickness { get; set; } = 2f;

    /// <summary>True while the overlay is drawn. Toggled by the debug key.</summary>
    public bool VisibleBeams { get; set; } = true;

    private MeshInstance3D _noseBeam;

    public override void _Ready()
    {
        _noseBeam = MakeBeam(new Color(1f, 1f, 0f)); // yellow
        AddChild(_noseBeam);
    }

    private MeshInstance3D MakeBeam(Color color)
    {
        var mesh = new BoxMesh
        {
            Size = new Vector3(1f, 1f, 1f), // scaled per-frame to thickness/thickness/length
            Material = new StandardMaterial3D
            {
                ShadingMode = BaseMaterial3D.ShadingModeEnum.Unshaded,
                AlbedoColor = color,
                NoDepthTest = true, // always visible, even through the aircraft/terrain
            },
        };
        return new MeshInstance3D { Mesh = mesh };
    }

    public override void _Process(double delta)
    {
        if (_noseBeam == null) return;

        _noseBeam.Visible = VisibleBeams;
        if (!VisibleBeams) return;

        // NOSE BEAM: aircraft position -> + nose direction * length.
        PlaceBeam(_noseBeam, VehiclePositionProvider.Invoke(), NoseDirectionProvider.Invoke());
    }

    /// <summary>Place a unit box as a beam from `origin` along `dir` (normalized):
    /// centered at origin + dir·L/2, its local +Z (the box's long axis) aligned
    /// with dir, cross-section = thickness.</summary>
    private void PlaceBeam(MeshInstance3D beam, Vector3 origin, Vector3 dir)
    {
        if (beam.Mesh is not BoxMesh box) return;
        Vector3 d = dir.Length() > 1e-4f ? dir.Normalized() : Vector3.Forward;
        float t = BeamThickness;
        box.Size = new Vector3(t, t, BeamLength);
        beam.GlobalPosition = origin + d * (BeamLength * 0.5f);
        // LookAt orients the node's local -Z toward the target. The box's long
        // axis is Z and it is CENTERED, so orientation sign doesn't matter —
        // look BACKWARD (at origin - d) so the node's +Z points along the beam.
        // Pick an up-vector that isn't parallel to the beam direction (a purely
        // vertical beam would make LookAt degenerate): use world -Z as the
        // reference up when the beam is near-vertical.
        Vector3 up = Mathf.Abs(d.Dot(Vector3.Up)) > 0.99f ? Vector3.Back : Vector3.Up;
        beam.LookAt(origin - d, up);
    }

    /// <summary>Toggle the overlay (bound to the debug key).</summary>
    public void Toggle() => VisibleBeams = !VisibleBeams;
}
