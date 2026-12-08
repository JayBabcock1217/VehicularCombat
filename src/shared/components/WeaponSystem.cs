using Godot;
using System.Collections.Generic;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The weapon brain of a vehicle. Drop ONE under the rig (next to the Pilot)
/// and it:
///   * collects every <see cref="Hardpoint"/> on the host rig (tree order) and
///     tracks which one is SELECTED (TAB cycles it),
///   * fires ALL <see cref="Gun"/> components on the host when asked (LMB),
///   * fires the SELECTED hardpoint's mounted weapon when asked (Space),
///   * tracks ammo per gun / per hardpoint weapon (0 = infinite, never depletes),
///   * spawns + simulates the projectiles (<see cref="ProjectileManager"/>).
///
/// The client drives it each frame from input (see Client._Process /
/// AircraftTestDriver): <see cref="ProcessInput"/>. The headless server never
/// calls it — server-side hit resolution is a combat-system follow-up.
///
/// Firing rules:
///   * GUNS (Gun components, and gun-kind weapons on the selected hardpoint):
///     stream while held, rate-limited by FireRate (rounds/s).
///   * DISCRETE weapons (missile / rocket / bomb): ONE shot per press.
///   * Ammo 0 = infinite; otherwise each shot decrements and an empty weapon
///     cannot fire.
/// </summary>
[GlobalClass]
public partial class WeaponSystem : VehicleComponent
{
    private readonly List<Hardpoint> _hardpoints = new();
    private readonly List<Gun> _guns = new();
    private int _selected;
    private float _clock;
    private ProjectileManager? _projectiles;

    // Per-weapon firing state: next time the weapon may fire (guns stream), and
    // remaining ammo (0 = infinite). Keyed by the component instance (guns) or
    // hardpoint index (hardpoint weapons).
    private readonly Dictionary<Gun, float> _gunNextFire = new();
    private readonly Dictionary<Gun, int> _gunAmmo = new();
    private readonly Dictionary<int, float> _hardpointNextFire = new();
    private readonly Dictionary<int, int> _hardpointAmmo = new();

    /// <summary>All hardpoints on the host rig, in tree order.</summary>
    public IReadOnlyList<Hardpoint> Hardpoints => _hardpoints;

    /// <summary>Index of the currently selected hardpoint.</summary>
    public int SelectedIndex => _hardpoints.Count > 0 ? _selected % _hardpoints.Count : -1;

    /// <summary>The currently selected hardpoint (null when there are none).</summary>
    public Hardpoint? SelectedHardpoint => SelectedIndex >= 0 ? _hardpoints[SelectedIndex] : null;

    /// <summary>The weapon mounted on the selected hardpoint (null when empty).</summary>
    public WeaponDef? SelectedWeapon => SelectedHardpoint?.MountedWeapon;

    /// <summary>Name of the selected hardpoint's mounted weapon ("" when none).</summary>
    public string SelectedWeaponName => SelectedWeapon?.Name ?? "";

    /// <summary>Remaining ammo of the selected weapon (int.MaxValue = infinite).</summary>
    public int SelectedWeaponAmmo
    {
        get
        {
            var w = SelectedWeapon;
            if (w == null) return 0;
            if (w.Ammo <= 0) return int.MaxValue;
            int idx = SelectedIndex;
            if (!_hardpointAmmo.TryGetValue(idx, out int left)) return w.Ammo;
            return left;
        }
    }

    public override void _Ready()
    {
        EnsureDefaults();
        base._Ready();
    }

    protected internal override void OnClientReady()
    {
        // The rig attaches components to the host before OnClientReady runs, and
        // by then all sibling components exist — collect the hardpoints + guns now.
        var rig = Host;
        if (rig == null) return;
        _hardpoints.Clear();
        _guns.Clear();
        foreach (var c in rig.Components)
        {
            if (c.Stats.Enabled && c is Hardpoint h) _hardpoints.Add(h);
            if (c.Stats.Enabled && c is Gun g) _guns.Add(g);
        }
        _selected = 0;
        _clock = 0f;
        _gunNextFire.Clear();
        _gunAmmo.Clear();
        _hardpointNextFire.Clear();
        _hardpointAmmo.Clear();
        foreach (var g in _guns) _gunAmmo[g] = g.Stats.Ammo; // 0 = infinite
        _projectiles ??= new ProjectileManager(this);
        UpdateHardpointHighlight();
    }

    /// <summary>
    /// Drive the weapon system for one frame (called by the client from input).
    /// </summary>
    /// <param name="dt">Frame time (s).</param>
    /// <param name="gunsHeld">True while the gun-fire input (LMB) is held.</param>
    /// <param name="selectedHeld">True while the selected-hardpoint fire input (Space) is held.</param>
    /// <param name="fireSelectedPressed">True on the frame the fire input (Space) was PRESSED (discrete shots).</param>
    /// <param name="cycleHardpointPressed">True on the frame the cycle input (TAB) was pressed.</param>
    public void ProcessInput(float dt, bool gunsHeld, bool selectedHeld,
        bool fireSelectedPressed, bool cycleHardpointPressed)
    {
        _clock += dt;

        if (cycleHardpointPressed && _hardpoints.Count > 0)
        {
            _selected = (_selected + 1) % _hardpoints.Count;
            UpdateHardpointHighlight();
        }

        // LMB: stream every gun component.
        if (gunsHeld)
        {
            foreach (var g in _guns) FireGun(g);
        }

        // Space: gun-kind hardpoint weapons stream while held; discrete weapons
        // (missile/rocket/bomb) fire ONE shot per press.
        var sw = SelectedWeapon;
        if (sw != null)
        {
            if (selectedHeld && sw.IsGun) FireHardpointWeapon();
            if (fireSelectedPressed && sw.IsDiscrete) FireHardpointWeapon();
        }

        _projectiles?.Step(dt);
    }

    /// <summary>Cycle the selected hardpoint forward (bound to TAB by the client).</summary>
    public void CycleHardpoint()
    {
        if (_hardpoints.Count == 0) return;
        _selected = (_selected + 1) % _hardpoints.Count;
        UpdateHardpointHighlight();
    }

    /// <summary>Number of live projectiles currently in flight (for telemetry).</summary>
    public int ProjectileCount => _projectiles?.Count ?? 0;

    /// <summary>Fire one round from a gun component (rate-limited, ammo-aware).</summary>
    private void FireGun(Gun g)
    {
        if (_gunNextFire.TryGetValue(g, out float next) && _clock < next) return;
        // Ammo convention: Stats.Ammo <= 0 = INFINITE (never depletes). Otherwise
        // the tracked count decrements per shot and 0 = dry.
        int start = g.Stats.Ammo;
        if (!_gunAmmo.TryGetValue(g, out int ammo)) { _gunAmmo[g] = start; ammo = start; }
        bool infinite = start <= 0;
        if (!infinite && ammo <= 0) return; // dry

        float rate = g.Stats.FireRate > 0f ? g.Stats.FireRate : 10f;
        _gunNextFire[g] = _clock + 1f / rate;
        if (!infinite) _gunAmmo[g] = ammo - 1;

        g.SetFiring(true);
        Vector3 fwd = GlobalTransform.Basis.X.Normalized();
        _projectiles?.Fire(MakeGunDef(g), g.GlobalPosition + fwd * 1.5f, fwd);
    }

    /// <summary>Fire the selected hardpoint's mounted weapon (one shot).</summary>
    private void FireHardpointWeapon()
    {
        var hp = SelectedHardpoint;
        var w = hp?.MountedWeapon;
        if (hp == null || w == null) return;
        int idx = SelectedIndex;

        // Rate-limit gun-kind hardpoint weapons; discrete weapons fire per press.
        if (w.IsGun)
        {
            if (_hardpointNextFire.TryGetValue(idx, out float next) && _clock < next) return;
            _hardpointNextFire[idx] = _clock + 1f / (w.FireRate > 0f ? w.FireRate : 10f);
        }

        // Ammo convention: w.Ammo <= 0 = INFINITE. Otherwise decrement per shot,
        // 0 = dry.
        int start = w.Ammo;
        if (!_hardpointAmmo.TryGetValue(idx, out int ammo)) { _hardpointAmmo[idx] = start; ammo = start; }
        bool infinite = start <= 0;
        if (!infinite && ammo <= 0) return; // dry
        if (!infinite) _hardpointAmmo[idx] = ammo - 1;

        Vector3 fwd = GlobalTransform.Basis.X.Normalized();
        _projectiles?.Fire(w, hp.GlobalPosition + fwd * 1.0f, fwd);
    }

    /// <summary>
    /// Build a transient WeaponDef from a Gun component's stats so the gun's
    /// bullets use its configured BulletSpeed/Range/Damage.
    /// </summary>
    private static WeaponDef MakeGunDef(Gun g) => new()
    {
        Name = string.IsNullOrEmpty(g.Stats.Label) ? "Gun" : g.Stats.Label,
        Kind = WeaponKind.Gun,
        FireRate = g.Stats.FireRate,
        Damage = g.Stats.Damage,
        BulletSpeed = g.Stats.BulletSpeed,
        Range = g.Stats.Range,
        Ammo = 0, // ammo is tracked per-component in _gunAmmo, not on the def
    };

    private void UpdateHardpointHighlight()
    {
        for (int i = 0; i < _hardpoints.Count; i++)
            _hardpoints[i].SetSelected(i == SelectedIndex);
    }
}
