using Godot;
using VehicularCombat.Shared.Components;

namespace VehicularCombat;

/// <summary>
/// One-shot diagnostic for the <see cref="AirfoilPolar"/> Curve handling. Loads
/// the on-disk test curve, prints its points + samples, then exercises the three
/// ways of building a Curve in C# (AddPoint with no domain, AddPoint with a
/// widened domain, and direct _Data assignment) to confirm which survives the
/// GodotSharp AddPoint domain-clamp. Also prints the default AirfoilPolar polar
/// across a range of AoA. Quits when done.
///
/// Run:  godot res://src/scenes/curve_test.tscn
/// </summary>
public partial class CurveTest : Node
{
    public override void _Ready()
    {
        // 1. The curve saved to disk (.tres) — what the editor's graph editor wrote.
        Curve fileCurve = GD.Load<Curve>("res://data/test_curve.tres");
        GD.Print("[CURVETEST] file curve:");
        if (fileCurve != null)
        {
            GD.Print($"[CURVETEST]   pointCount={fileCurve.PointCount}");
            for (int i = 0; i < fileCurve.PointCount; i++)
                GD.Print($"[CURVETEST]   pt{i} = {fileCurve.GetPointPosition(i)}");
            foreach (float x in new[] { -15f, -5f, 0f, 5f, 10f, 15f, 20f })
                GD.Print($"[CURVETEST]   Sample({x}) = {fileCurve.Sample(x):F4}");
        }
        else
        {
            GD.Print("[CURVETEST]   FAILED TO LOAD");
        }

        // 2. C# AddPoint with NO domain set (default 0..1) — points should clamp.
        Curve noDomain = new Curve();
        noDomain.AddPoint(new Vector2(-15f, -1.28f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        noDomain.AddPoint(new Vector2(0f, 0.2f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        noDomain.AddPoint(new Vector2(15f, 1.55f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        GD.Print("[CURVETEST] c# AddPoint (no domain set):");
        for (int i = 0; i < noDomain.PointCount; i++)
            GD.Print($"[CURVETEST]   pt{i} = {noDomain.GetPointPosition(i)}");

        // 3. C# AddPoint with the domain widened FIRST (the fix).
        Curve withDomain = new Curve();
        withDomain.MinDomain = -15f;
        withDomain.MaxDomain = 25f;
        withDomain.MinValue = -2f;
        withDomain.MaxValue = 2f;
        withDomain.AddPoint(new Vector2(-15f, -1.28f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        withDomain.AddPoint(new Vector2(0f, 0.2f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        withDomain.AddPoint(new Vector2(15f, 1.55f), 0f, 0f, Curve.TangentMode.Free, Curve.TangentMode.Free);
        GD.Print($"[CURVETEST] c# AddPoint (domain -15..25): minDom={withDomain.MinDomain} maxDom={withDomain.MaxDomain}");
        for (int i = 0; i < withDomain.PointCount; i++)
            GD.Print($"[CURVETEST]   pt{i} = {withDomain.GetPointPosition(i)}");
        foreach (float x in new[] { -15f, 0f, 15f })
            GD.Print($"[CURVETEST]   Sample({x}) = {withDomain.Sample(x):F4}");

        // 4. C# direct _Data assignment (bypasses AddPoint entirely).
        Curve direct = new Curve();
        Godot.Collections.Array data = new Godot.Collections.Array();
        AddPt(-15f, -1.28f);
        AddPt(0f, 0.2f);
        AddPt(15f, 1.55f);
        direct._Data = data;
        direct.PointCount = 3;
        GD.Print($"[CURVETEST] c# _Data direct: minDom={direct.MinDomain} maxDom={direct.MaxDomain} count={direct.PointCount}");
        for (int i = 0; i < direct.PointCount; i++)
            GD.Print($"[CURVETEST]   pt{i} = {direct.GetPointPosition(i)}");
        foreach (float x in new[] { -15f, 0f, 15f })
            GD.Print($"[CURVETEST]   Sample({x}) = {direct.Sample(x):F4}");

        // 5. The default AirfoilPolar (what a fresh airfoil ships with).
        var polar = new AirfoilPolar();
        GD.Print($"[CURVETEST] AirfoilPolar default: clPts={polar.ClCurve.PointCount} cdPts={polar.CdCurve.PointCount}");
        foreach (float deg in new[] { -10f, 0f, 5f, 10f, 15f, 20f })
        {
            float aoaRad = Mathf.DegToRad(deg);
            GD.Print($"[CURVETEST]   AoA {deg,5:F0}°  Cl={polar.GetCl(aoaRad):F4}  Cd={polar.GetCd(aoaRad):F4}");
        }

        GetTree().Quit();

        void AddPt(float x, float y)
        {
            data.Add(new Vector2(x, y));
            data.Add(0f);
            data.Add(0f);
            data.Add(0);
            data.Add(0);
        }
    }
}
