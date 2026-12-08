using Godot;
using System.Collections.Generic;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// One live projectile (bullet, missile, rocket, bomb) spawned by a weapon.
/// The <see cref="ProjectileManager"/> integrates its motion each frame (flat
/// flight for guns/missiles/rockets, gravity for bombs), expires it when its
/// range is spent or it hits the ground, and renders it (client).
///
/// This is a plain data object, NOT a Node — the owning manager keeps the list
/// and the visual meshes. Stage 0: no world/vehicle collision (projectiles fly
/// and expire); hit detection is a combat-system follow-up.
/// </summary>
public partial class Projectile
{
    /// <summary>World position (m).</summary>
    public Vector3 Position;
    /// <summary>Velocity (m/s).</summary>
    public Vector3 Velocity;
    /// <summary>The weapon definition that fired this (drives speed/kind/damage).</summary>
    public WeaponDef Def;
    /// <summary>Remaining travel distance (m). Depleted by motion; ≤ 0 = expired.</summary>
    public float RemainingRange;
    /// <summary>Seconds since launch.</summary>
    public float Age;
    /// <summary>True once this projectile is done (removed by the manager).</summary>
    public bool Dead;
    /// <summary>Visual mesh instance (client only), managed by the manager.</summary>
    public MeshInstance3D? Visual;

    /// <summary>
    /// Step the projectile: integrate motion, apply gravity for bombs, deplete
    /// range. Returns true when it expired (ground or range spent).
    /// </summary>
    public bool Step(float dt)
    {
        if (Dead) return true;
        Age += dt;

        // Bombs fall under gravity; guns/missiles/rockets fly flat (Stage 0).
        if (Def != null && Def.Kind == WeaponKind.Bomb)
            Velocity += new Vector3(0f, -9.8f * dt, 0f);

        Vector3 move = Velocity * dt;
        Position += move;
        RemainingRange -= move.Length();

        if (Position.Y <= 0f || RemainingRange <= 0f)
        {
            Dead = true;
            return true;
        }
        return false;
    }
}

/// <summary>
/// Manages the live projectiles for one vehicle: spawns them when a weapon
/// fires, integrates their motion each frame, and renders them (client-only
/// visuals). Created and owned by the <see cref="WeaponSystem"/>.
/// </summary>
public partial class ProjectileManager
{
    private readonly List<Projectile> _projectiles = new();
    private Node? _sceneRoot; // where visual meshes are parented (the rig)

    public ProjectileManager(Node? sceneRoot)
    {
        _sceneRoot = sceneRoot;
    }

    /// <summary>Spawn a projectile from <paramref name="def"/> at <paramref name="origin"/> along <paramref name="direction"/>.</summary>
    public Projectile Fire(WeaponDef? def, Vector3 origin, Vector3 direction)
    {
        float speed = def != null && def.IsGun ? def.BulletSpeed : (def != null ? def.ProjectileSpeed : 300f);
        if (speed <= 0f) speed = def != null && def.Kind == WeaponKind.Bomb ? 0f : 300f;
        float range = def != null ? (def.IsGun ? def.Range : def.ProjectileRange) : 1000f;

        var p = new Projectile
        {
            Def = def,
            Position = origin,
            // A zero launch velocity is valid for bombs (they only fall). Anything
            // else that ends up near-zero is replaced with the firing direction.
            Velocity = (direction.LengthSquared() > 1e-6f && speed > 0f ? direction.Normalized() : Vector3.Right) * speed,
            RemainingRange = range > 0f ? range : 100000f,
        };
        _projectiles.Add(p);
        EnsureVisual(p);
        return p;
    }

    private void EnsureVisual(Projectile p)
    {
        if (p.Visual != null || _sceneRoot == null) return;
        var mi = new MeshInstance3D
        {
            Mesh = new SphereMesh { Radius = 0.18f, Height = 0.36f },
        };
        // Guns: hot yellow tracer. Missiles/rockets: orange. Bombs: grey.
        Color c = p.Def == null ? Colors.White : p.Def.Kind switch
        {
            WeaponKind.Gun => new Color(1f, 0.85f, 0.3f),
            WeaponKind.Missile or WeaponKind.Rocket => new Color(1f, 0.5f, 0.2f),
            WeaponKind.Bomb => new Color(0.6f, 0.6f, 0.62f),
            _ => Colors.White,
        };
        mi.MaterialOverride = CompMat.Emissive(c, 2f);
        _sceneRoot.AddChild(mi);
        p.Visual = mi;
    }

    /// <summary>Step all live projectiles; remove the expired ones.</summary>
    public void Step(float dt)
    {
        for (int i = _projectiles.Count - 1; i >= 0; i--)
        {
            var p = _projectiles[i];
            bool expired = p.Step(dt);
            if (p.Visual != null)
            {
                if (expired)
                {
                    p.Visual.QueueFree();
                    p.Visual = null;
                }
                else
                {
                    p.Visual.GlobalPosition = p.Position;
                }
            }
            if (p.Dead) _projectiles.RemoveAt(i);
        }
    }

    /// <summary>Remove all live projectiles (e.g. on despawn).</summary>
    public void Clear()
    {
        foreach (var p in _projectiles)
        {
            if (p.Visual != null) { p.Visual.QueueFree(); p.Visual = null; }
        }
        _projectiles.Clear();
    }

    /// <summary>Number of live projectiles.</summary>
    public int Count => _projectiles.Count;
}
