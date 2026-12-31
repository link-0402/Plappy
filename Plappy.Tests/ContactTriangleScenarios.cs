using System.Numerics;
using Ape.Posing;
using Plappy.Sync;
using static Plappy.Tests.Support;

namespace Plappy.Tests;

internal static class ContactTriangleScenarios
{
    public static void Run()
    {
        var rest = new[] { Matrix4x4.Identity, Matrix4x4.CreateTranslation(.07f, .02f, 0), Matrix4x4.Identity };
        Vector3[] vertices = [new(0, .18f, 0), new(1, 0, 0), new(1, .1f, 0), new(0, 0, .01f),
            new(.18f, 0, 0), new(0, .1f, .01f), Vector3.Zero, new(.1f, 0, .01f)];
        var skin = new ContactSkin(["body", "bend", "hand"], rest, vertices, [.. vertices.Select(_ => Vector3.UnitZ)], 2,
            [1, 0, 0, 0, 0, 0, 2, 0, 0, 1, 2, 0, 0, 0, 2, 0],
            [255, 0, 255, 0, 255, 0, 255, 0, 127, 128, 255, 0, 0, 0, 255, 0],
            [3, 7, 5, 6, 1, 2, 6, 4, 0], [false, false, false]);
        var subject = new ContactBody(17, skin, rest, Matrix4x4.Identity, new HashSet<string> { "hand" });
        var surface = SurfaceBuilder.Build(subject);
        Same(1, surface.TriangleCount, "the reaching hand and a stretched face were dropped");
        var hit = surface.Raycast(new(.054f, .09f, 1), -Vector3.UnitZ, 2)!.Value;
        var triangle = ContactTriangle.Bind(subject, surface, hit, b => rest[b])!;
        Check(triangle.DependsOn(new HashSet<string> { "body" }), "a secondary weight on one corner makes the surface depend on that bone");
        Check(!triangle.DependsOn(subject.Exclude!), "influences on other triangles do not affect the picked spot");
        var start = triangle.At(rest, subject.World)!.Value;
        Near(0, Vector3.Distance(start.Point, hit.Point), .00001f, "the compact hit maps back to the clicked barycentric point");

        var turn = Matrix4x4.CreateRotationZ(1.3f) * Matrix4x4.CreateTranslation(-2, .5f, 3);
        var rolled = triangle.At(rest, turn)!.Value;
        Near(0, Vector3.Distance(rolled.Tangent, Vector3.TransformNormal(start.Tangent, turn)), .00001f, "a turn about the normal carries the hand's roll");

        var moved = (Matrix4x4[])rest.Clone();
        moved[1] *= Matrix4x4.CreateTranslation(0, 0, .09f);
        var bent = triangle.At(moved, turn)!.Value;
        var q = new Vector3(.18f, 0, .09f * 128 / 255);
        var r = new Vector3(0, .18f, .09f);
        var expected = Vector3.Transform(q * .3f + r * .5f, turn);
        Near(0, Vector3.Distance(bent.Point, expected), .00001f, "each corner follows its own skin weights");
        Near(1, Vector3.Dot(bent.Normal, Vector3.TransformNormal(Vector3.Normalize(Vector3.Cross(q, r)), turn)), .00001f,
            "the outward patch direction tilts with the deformed triangle");
        Near(0, Vector3.Dot(bent.Normal, bent.Tangent), .00001f, "the carried tangent stays in the contact plane");
        Check(triangle.At(moved, Matrix4x4.CreateScale(0)) == null, "collapsed triangle releases the contact frame");
        moved[1] = default;
        Check(triangle.At(moved, turn) == null, "missing main bone releases the contact frame");
    }
}
