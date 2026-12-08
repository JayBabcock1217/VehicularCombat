using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The aircraft's CENTER OF MASS. Drop ONE under the rig and position it where
/// the CoM actually sits on the model. Its BODY-SPACE position (<see cref="BodyPosition"/>)
/// is the point about which the <see cref="FlightModel"/> computes ALL moments
/// (aerodynamic + thrust) and the inertia tensor.
///
/// WHY THIS MATTERS: rigid-body torque must be taken about the CoM for the
/// dynamics to be correct. Previously the flight model used the rig ROOT (the
/// body origin) as the moment center, which for the F-5E is the wing trailing
/// edge — not the CoM. Taking moments about the wrong point injects a spurious
/// coupling between the net force and the angular acceleration, corrupting the
/// pitch/roll stability derivatives (a real contributor to the pitch oscillation).
///
/// It ALSO sets the static-stability margin: with the CoM forward of the wing's
/// aerodynamic center the aircraft is longitudinally stable; behind it, unstable.
/// Moving this node is the primary tuning knob for that.
///
/// The flight model finds this node by type (<c>GetComponents&lt;CenterOfMass&gt;</c>);
/// if none is present it falls back to the body origin (the old behavior), so an
/// existing scene keeps flying until a CoM is placed.
///
/// On the client / editor it draws a small marker so the CoM is visible.
/// </summary>
[GlobalClass]
public partial class CenterOfMass : VehicleComponent
{
    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.CenterOfMass;
        EnsureDefaults();
        base._Ready();
    }

    /// <summary>
    /// The CoM in BODY space (relative to the rig root). This is the moment +
    /// inertia center the flight model uses. Read this (not GlobalPosition) so
    /// it is independent of the vehicle's world transform.
    /// </summary>
    public Vector3 BodyPosition => Position;

    protected internal override void OnClientReady()
    {
        // A small crosshair marker: a sphere + three thin axis boxes, so the
        // CoM is clearly visible and its position is unambiguous in the editor.
        var gizmo = new MeshInstance3D
        {
            Name = "Gizmo",
            Mesh = new SphereMesh { Radius = 0.3f, Height = 0.6f },
        };
        gizmo.MaterialOverride = CompMat.Translucent(new Color(1f, 0.2f, 0.2f, 0.8f));
        AddChild(gizmo);

        var x = new MeshInstance3D
        {
            Name = "AxisX",
            Mesh = new BoxMesh { Size = new Vector3(1.2f, 0.06f, 0.06f) },
        };
        x.MaterialOverride = CompMat.Std(new Color(1f, 0.2f, 0.2f), 0.6f);
        AddChild(x);
        var y = new MeshInstance3D
        {
            Name = "AxisY",
            Mesh = new BoxMesh { Size = new Vector3(0.06f, 1.2f, 0.06f) },
        };
        y.MaterialOverride = CompMat.Std(new Color(0.3f, 1f, 0.3f), 0.6f);
        AddChild(y);
        var z = new MeshInstance3D
        {
            Name = "AxisZ",
            Mesh = new BoxMesh { Size = new Vector3(0.06f, 0.06f, 1.2f) },
        };
        z.MaterialOverride = CompMat.Std(new Color(0.3f, 0.5f, 1f), 0.6f);
        AddChild(z);
    }
}
