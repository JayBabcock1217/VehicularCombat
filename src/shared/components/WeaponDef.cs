using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// What kind of weapon a <see cref="WeaponDef"/> is. Drives the firing behavior
/// (guns = sustained stream, everything else = discrete launch) and the default
/// visuals spawned for the projectile.
/// </summary>
public enum WeaponKind
{
    /// <summary>Untyped (no firing behavior).</summary>
    None = 0,
    /// <summary>Gun / cannon: a sustained stream of bullets while firing.</summary>
    Gun = 1,
    /// <summary>Missile: a single guided-ish projectile per shot.</summary>
    Missile = 2,
    /// <summary>Rocket: an unguided high-drag projectile per shot.</summary>
    Rocket = 3,
    /// <summary>Bomb: a gravity-dominated dropped store per shot.</summary>
    Bomb = 4,
}

/// <summary>
/// A WEAPON DEFINITION: the editor-editable stat block describing one weapon
/// type (e.g. "M61 Vulcan", "AIM-9 Sidewinder", "MK-82 bomb"). Drop these as
/// sub-resources (or .tres files) and list them on a <see cref="Hardpoint"/>'s
/// <c>AvailableWeapons</c> to configure what that station can carry/fire.
///
/// Same design rule as <see cref="ComponentStats"/>: a [GlobalClass] Resource so
/// the inspector gives you a full editable stat block, and the SAME definition
/// is read by the client (firing + visuals) and the server (authoritative sim).
///
/// Field meanings by kind:
///   Gun     — FireRate (rounds/s), Damage per round, BulletSpeed, Range, Ammo.
///   Missile — MissileSpeed, MissileRange, Damage, Ammo (rounds).
///   Rocket  — MissileSpeed (muzzle velocity), Damage, Ammo.
///   Bomb    — Damage, Ammo; the bomb falls under gravity (no motor).
/// </summary>
[GlobalClass]
public partial class WeaponDef : Resource
{
    /// <summary>Human name shown in the HUD / selector (e.g. "AIM-9").</summary>
    [Export] public string Name { get; set; } = "Weapon";

    /// <summary>What kind of weapon this is (drives firing behavior + visuals).</summary>
    [Export] public WeaponKind Kind { get; set; } = WeaponKind.Gun;

    // --- Gun -----------------------------------------------------------------
    /// <summary>Rounds per second (Gun).</summary>
    [Export] public float FireRate { get; set; } = 30f;
    /// <summary>Damage per round (all kinds).</summary>
    [Export] public float Damage { get; set; } = 10f;
    /// <summary>Bullet speed, m/s (Gun).</summary>
    [Export] public float BulletSpeed { get; set; } = 900f;
    /// <summary>Effective range, m (Gun).</summary>
    [Export] public float Range { get; set; } = 1000f;

    // --- Missile / rocket / bomb --------------------------------------------
    /// <summary>Projectile speed, m/s (Missile/Rocket). Bombs start at 0 (gravity).</summary>
    [Export] public float ProjectileSpeed { get; set; } = 500f;
    /// <summary>Maximum travel range, m (Missile/Rocket).</summary>
    [Export] public float ProjectileRange { get; set; } = 60000f;

    // --- Common ---------------------------------------------------------------
    /// <summary>Rounds carried. 0 = infinite (no ammo limit).</summary>
    [Export] public int Ammo { get; set; } = 0;
    /// <summary>Mass of ONE round/store, kg (for future weight/ballistics).</summary>
    [Export] public float MassPerRound { get; set; } = 0f;

    public WeaponDef() { }

    public WeaponDef(string name, WeaponKind kind)
    {
        Name = name;
        Kind = kind;
    }

    /// <summary>True when this weapon is a gun/cannon (sustained stream).</summary>
    public bool IsGun => Kind == WeaponKind.Gun;

    /// <summary>True when this weapon fires a discrete projectile per shot.</summary>
    public bool IsDiscrete => Kind != WeaponKind.Gun && Kind != WeaponKind.None;

    /// <summary>How many rounds this weapon can fire before dry (int.MaxValue = infinite).</summary>
    public int AmmoOrInfinite => Ammo > 0 ? Ammo : int.MaxValue;
}
