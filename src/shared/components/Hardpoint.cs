using Godot;
using System.Collections.Generic;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// A hardpoint / weapon attachment point — a mount on the wing or belly where
/// external stores (missiles, bombs, fuel tanks) can be attached. Drop one per
/// hardpoint, position it, and give it a <see cref="VehicleComponent.Stats.Label"/>
/// (e.g. "Wing-Left-1").
///
/// WEAPON MOUNT: list the weapons this station can carry in
/// <see cref="AvailableWeapons"/> (any number of <see cref="WeaponDef"/>
/// sub-resources, configured in the editor). The FIRST entry is mounted by
/// default; <see cref="MountedWeapon"/> is what the <see cref="WeaponSystem"/>
/// fires (Space) and what the HUD shows.
///
/// On the client this node draws a small bracket so the empty mount is visible,
/// highlighted while it is the SELECTED hardpoint (TAB cycles selection).
/// </summary>
[GlobalClass]
public partial class Hardpoint : VehicleComponent
{
    [ExportGroup("Weapon Mount")]

    /// <summary>
    /// Weapons this hardpoint can carry (editor-configured). The first entry is
    /// mounted by default. Add entries in the inspector; empty = empty mount.
    /// </summary>
    [Export] public Godot.Collections.Array<WeaponDef> AvailableWeapons { get; set; } = new();

    /// <summary>Index into <see cref="AvailableWeapons"/> of the currently mounted weapon.</summary>
    [Export] public int MountedIndex { get; set; } = 0;

    private MeshInstance3D? _bracket;
    private StandardMaterial3D? _bracketMat;
    private bool _selected;

    /// <summary>The weapon currently mounted on this hardpoint (null when empty).</summary>
    public WeaponDef? MountedWeapon =>
        AvailableWeapons.Count > 0 && MountedIndex >= 0 && MountedIndex < AvailableWeapons.Count
            ? AvailableWeapons[MountedIndex]
            : null;

    /// <summary>True while this hardpoint is the SELECTED one (TAB target).</summary>
    public bool Selected => _selected;

    /// <summary>
    /// Set the selection state (used by the WeaponSystem to highlight the
    /// selected hardpoint). Also refreshes the mounted-weapon visual.
    /// </summary>
    public void SetSelected(bool selected)
    {
        _selected = selected;
        ApplyBracketTint();
    }

    public override void _Ready()
    {
        if (Stats.Kind == ComponentKind.Unknown) Stats.Kind = ComponentKind.Hardpoint;
        EnsureDefaults();
        base._Ready();
    }

    protected internal override void OnClientReady()
    {
        var bracket = new MeshInstance3D
        {
            Name = "Bracket",
            Mesh = new BoxMesh { Size = new Vector3(1.2f, 0.3f, 0.3f) },
        };
        bracket.MaterialOverride = CompMat.Std(new Color(0.55f, 0.55f, 0.58f), 0.6f, 0.5f);
        AddChild(bracket);
        _bracket = bracket;
        _bracketMat = bracket.MaterialOverride as StandardMaterial3D;

        var pin = new MeshInstance3D
        {
            Name = "Pin",
            Mesh = new CylinderMesh { TopRadius = 0.08f, BottomRadius = 0.08f, Height = 0.5f },
            Position = new Vector3(0f, 0.3f, 0f),
        };
        pin.MaterialOverride = CompMat.Std(new Color(0.3f, 0.3f, 0.32f), 0.5f, 0.7f);
        AddChild(pin);

        ApplyBracketTint();
    }

    /// <summary>Tint the bracket: green glow while selected, neutral otherwise.</summary>
    private void ApplyBracketTint()
    {
        if (_bracketMat == null) return;
        if (_selected)
        {
            _bracketMat.AlbedoColor = new Color(0.3f, 0.9f, 0.35f);
            CompMat.SetEmission(_bracketMat, 0.8f);
        }
        else
        {
            _bracketMat.AlbedoColor = new Color(0.55f, 0.55f, 0.58f);
            CompMat.SetEmission(_bracketMat, 0f);
        }
    }
}
