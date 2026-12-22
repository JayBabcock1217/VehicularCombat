using Godot;

namespace VehicularCombat.Shared.Components;

/// <summary>
/// The AERODYNAMIC POLAR of an airfoil: lift coefficient (Cl) and drag
/// coefficient (Cd) as a function of angle of attack.
///
/// EDITOR-FRIENDLY: the two curves are Godot <c>Curve</c> resources, so the
/// inspector gives you the full interactive GRAPH editor out of the box —
/// add points, drag them, and the airfoil's lift/drag behavior follows.
/// X axis = AoA (degrees), Y axis = the coefficient.
///
/// A fresh polar (constructor / "New Resource") comes pre-populated with a
/// classic cambered-wing polar (linear to ~13°, stall peak ~15° at Cl≈1.55,
/// post-stall drop, stall drag spike), so the graph is ready to edit right
/// away. If a curve is left EMPTY, the linear fallbacks are used instead:
///   Cl = ClSlopePerRad * (aoa − alpha0)
///   Cd = CdZero + InducedDragK * Cl²
/// </summary>
[Tool]
[GlobalClass]
public partial class AirfoilPolar : Resource
{
    /// <summary>Cl vs AoA(deg). X = AoA degrees, Y = Cl. Empty = use the linear fallback.</summary>
    [Export] public Curve ClCurve { get; set; }

    /// <summary>Cd vs AoA(deg). X = AoA degrees, Y = Cd. Empty = use the linear fallback.</summary>
    [Export] public Curve CdCurve { get; set; }

    // --- Linear fallbacks (used when the matching curve has no points) -------
    /// <summary>dCl/dα in 1/rad (≈5.7 is one lift-curve slope per radian, typical).</summary>
    [Export] public float ClSlopePerRad { get; set; } = 5.7f;

    /// <summary>AoA (deg) where Cl = 0 (negative for a cambered section).</summary>
    [Export] public float ZeroLiftAoADeg { get; set; } = -2f;

    /// <summary>Parasitic drag coefficient at zero lift.</summary>
    [Export] public float CdZero { get; set; } = 0.02f;

    /// <summary>Induced-drag factor: Cd_i = K·Cl² (≈ 1/(π·AR·e) for a finite wing).</summary>
    [Export] public float InducedDragK { get; set; } = 0.045f;

    // --- AoA clamp: beyond this the curve's endpoint value holds (stall is
    // --- encoded in the curve shape, not here).
    [Export] public float MinAoADeg { get; set; } = -15f;
    [Export] public float MaxAoADeg { get; set; } = 25f;

    public AirfoilPolar()
    {
        // A resource's constructor runs both when the user creates it in the
        // editor AND when a .tres/.tscn is loaded (file values override these),
        // so this is the right place to ship sensible default graph data.
        ClCurve = MakeDefaultClCurve();
        CdCurve = MakeDefaultCdCurve();
    }

    /// <summary>
    /// SYMMETRIC polar data for vertical surfaces (fins/rudders): Cl is
    /// antisymmetric (0 at zero AoA), Cd symmetric. Using the default cambered
    /// polar on a fin injects a CONSTANT lateral force at zero sideslip (a
    /// permanent yaw moment the rudder integral must fight — a phantom yaw).
    /// Assign these two curves to any vertical airfoil's Polar.
    /// </summary>
    public static Curve MakeSymmetricClCurve()
    {
        var c = new Curve();
        c.MinDomain = -25f;
        c.MaxDomain = 25f;
        c.MinValue = -1.5f;
        c.MaxValue = 2f;
        // (AoA deg, Cl) — odd-symmetric about (0,0)
        AddPts(c,
            (-25f, -0.35f), (-22f, -0.55f), (-18f, -0.9f), (-15f, -1.35f),
            (-13f, -1.29f), (-10f, -1.0f), (-5f, -0.5f), (0f, 0f),
            (5f, 0.5f), (10f, 1.0f), (13f, 1.29f), (15f, 1.35f),
            (18f, 0.9f), (22f, 0.55f), (25f, 0.35f));
        return c;
    }

    /// <summary>
    /// Symmetric Cd curve for a fin: even about 0°, minimum CdZero at zero AoA.
    /// </summary>
    public static Curve MakeSymmetricCdCurve()
    {
        var c = new Curve();
        c.MinDomain = -25f;
        c.MaxDomain = 25f;
        c.MinValue = 0f;
        c.MaxValue = 0.5f;
        // (AoA deg, Cd) — even-symmetric about 0°
        AddPts(c,
            (-25f, 0.3f), (-22f, 0.22f), (-18f, 0.12f), (-15f, 0.08f),
            (-13f, 0.05f), (-10f, 0.035f), (-5f, 0.025f), (0f, 0.022f),
            (5f, 0.025f), (10f, 0.035f), (13f, 0.05f), (15f, 0.08f),
            (18f, 0.12f), (22f, 0.22f), (25f, 0.3f));
        return c;
    }

    /// <summary>
    /// Make sure a curve's domain/value range can hold the AoA range and its own
    /// points. WHY: this GodotSharp build's <c>Curve.AddPoint</c> binding CLAMPS
    /// each point to the curve's domain (default 0..1) and value range (default
    /// 0..1), so any curve built in code with AoA degrees on the X axis must have
    /// its domain widened first — otherwise every point collapses to x=0 or x=1.
    /// We only ever WIDEN the range (never shrink), so curves the user shaped in
    /// the graph editor keep the domain/range the editor manages.
    /// </summary>
    private static void EnsureCurveRange(Curve c, float minDeg, float maxDeg)
    {
        if (c.MinDomain > minDeg) c.MinDomain = minDeg;
        if (c.MaxDomain < maxDeg) c.MaxDomain = maxDeg;
        if (c.PointCount > 0)
        {
            if (c.MinValue > c.GetMinValue()) c.MinValue = c.GetMinValue();
            if (c.MaxValue < c.GetMaxValue()) c.MaxValue = c.GetMaxValue();
        }
    }

    // ======================================================================
    // Lookups (called by the Airfoil every physics substep — keep it cheap)
    // ======================================================================

    /// <summary>Lift coefficient at the given AoA (radians).</summary>
    public float GetCl(float aoaRad)
    {
        if (ClCurve != null && ClCurve.PointCount > 1)
        {
            EnsureCurveRange(ClCurve, MinAoADeg, MaxAoADeg);
            float aoaDeg = ClampAoA(Mathf.RadToDeg(aoaRad));
            return ClCurve.Sample(aoaDeg);
        }
        return ClSlopePerRad * (aoaRad - Mathf.DegToRad(ZeroLiftAoADeg));
    }

    /// <summary>Drag coefficient at the given AoA (radians).</summary>
    public float GetCd(float aoaRad)
    {
        if (CdCurve != null && CdCurve.PointCount > 1)
        {
            EnsureCurveRange(CdCurve, MinAoADeg, MaxAoADeg);
            float aoaDeg = ClampAoA(Mathf.RadToDeg(aoaRad));
            return CdCurve.Sample(aoaDeg);
        }
        float cl = ClSlopePerRad * (aoaRad - Mathf.DegToRad(ZeroLiftAoADeg));
        return CdZero + InducedDragK * cl * cl;
    }

    private float ClampAoA(float deg) => Mathf.Clamp(deg, MinAoADeg, MaxAoADeg);

    // ======================================================================
    // Default curve data (classic cambered jet section)
    // ======================================================================

    /// <summary>
    /// Default Cl curve: linear (slope ≈ 5.7/rad, alpha0 ≈ −2°) up to the stall
    /// peak at ~15° (Cl ≈ 1.55), then the post-stall drop. Edit it in the
    /// inspector's graph.
    /// </summary>
    public static Curve MakeDefaultClCurve()
    {
        var c = new Curve();
        // Set the domain BEFORE AddPoint: the C# binding clamps points to the
        // domain (default 0..1), which would collapse the whole curve.
        c.MinDomain = -15f;
        c.MaxDomain = 25f;
        c.MinValue = -1.5f;
        c.MaxValue = 2f;
        // (AoA deg, Cl)
        AddPts(c,
            (-15f, -1.28f), (-10f, -0.80f), (-5f, -0.30f),
            (0f, 0.20f), (5f, 0.70f), (10f, 1.20f),
            (13f, 1.49f), (15f, 1.55f),
            (18f, 1.10f), (22f, 0.75f), (25f, 0.55f));
        return c;
    }

    /// <summary>
    /// Default Cd curve: parabolic (Cd ≈ 0.02 + 0.045·Cl²) up to the stall,
    /// then a stall drag spike. Edit it in the inspector's graph.
    /// </summary>
    public static Curve MakeDefaultCdCurve()
    {
        var c = new Curve();
        // Set the domain BEFORE AddPoint (same reason as the Cl curve above).
        c.MinDomain = -15f;
        c.MaxDomain = 25f;
        c.MinValue = 0f;
        c.MaxValue = 0.5f;
        // (AoA deg, Cd)
        AddPts(c,
            (-15f, 0.095f), (-10f, 0.048f), (-5f, 0.023f),
            (0f, 0.022f), (5f, 0.042f), (10f, 0.084f),
            (13f, 0.120f), (15f, 0.130f),
            (18f, 0.220f), (22f, 0.280f), (25f, 0.300f));
        return c;
    }

    private static void AddPts(Curve c, params (float x, float y)[] pts)
    {
        foreach (var (x, y) in pts)
            c.AddPoint(new Vector2(x, y));
    }
}
