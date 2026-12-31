using System.Numerics;
using Ape.Posing;

namespace Plappy.Sync;

/// <summary>Three original mesh vertices, their hit weights and the APE patch normal in the triangle's own frame.</summary>
internal sealed class ContactTriangle
{
    private readonly record struct Weight(int Bone, string Name, Matrix4x4 FromRest, float Share);

    private sealed record Corner(Vector3 Rest, Weight[] Weights, int Main)
    {
        public static Corner Bind(ContactSkin skin, int vertex, Func<int, Matrix4x4> reference)
        {
            var weights = new List<Weight>();
            var rest = skin.Positions[vertex];
            for (var k = vertex * skin.Slots; k < (vertex + 1) * skin.Slots; k++)
            {
                if (skin.SkinWeights[k] == 0)
                    continue;
                var bone = skin.SkinBones[k];
                var back = Matrix4x4.Invert(reference(bone), out var inverse) ? inverse : Matrix4x4.Identity;
                weights.Add(new(bone, skin.Bones[bone], back, skin.SkinWeights[k] / 255f));
            }
            return new(rest, [.. weights], skin.Main[vertex]);
        }

        public bool DependsOn(IReadOnlySet<string> bones)
        {
            foreach (ref readonly var weight in Weights.AsSpan())
                if (bones.Contains(weight.Name))
                    return true;
            return false;
        }

        public Vector3 At(Matrix4x4[] pose, Matrix4x4 world)
        {
            if (Main < 0)
                return Vector3.Transform(Rest, world);
            if (pose[Main].M44 == 0)
                return new(float.NaN);
            var joint = default(Matrix4x4);
            foreach (var weight in Weights)
            {
                // Like SurfaceBuilder, a missing secondary influence leaves its share at rest.
                ref readonly var bone = ref pose[weight.Bone];
                joint += (bone.M44 == 0 ? world : weight.FromRest * bone * world) * weight.Share;
            }
            return Vector3.Transform(Rest, joint);
        }
    }

    private readonly Corner a, b, c;
    private readonly Vector3 bary, patch;

    private ContactTriangle(Corner a, Corner b, Corner c, Vector3 bary, Vector3 patch) =>
        (this.a, this.b, this.c, this.bary, this.patch) = (a, b, c, bary, patch);

    public bool DependsOn(IReadOnlySet<string> bones) => a.DependsOn(bones) || b.DependsOn(bones) || c.DependsOn(bones);

    public static ContactTriangle? Bind(ContactBody subject, BodySurface surface, SurfacePoint spot, Func<int, Matrix4x4> reference)
    {
        var source = SourceTriangle(subject, surface, spot.Triangle);
        if (source < 0)
            return null;
        var p = surface.Corner(spot.Triangle, 0);
        var q = surface.Corner(spot.Triangle, 1);
        var r = surface.Corner(spot.Triangle, 2);
        if (!Basis(p, q, r, out var along, out var across, out var face))
            return null;
        SkinMath.Closest(spot.Point, p, q, r, out var bary);
        var normal = surface.PatchNormal(spot, ContactSurface.PatchRadius);
        var patch = new Vector3(Vector3.Dot(normal, along), Vector3.Dot(normal, across), Vector3.Dot(normal, face));
        Corner BindCorner(int corner) => Corner.Bind(subject.Skin, subject.Skin.Triangles[source * 3 + corner], reference);
        var anchor = new ContactTriangle(BindCorner(0), BindCorner(1), BindCorner(2), bary, patch);
        // Keep this mapping checked against the actual APE build before retaining an anchor.
        bool Same(Corner bound, Vector3 expected) => Vector3.DistanceSquared(bound.At(subject.Pose, subject.World), expected) <= 1e-8f;
        return Same(anchor.a, p) && Same(anchor.b, q) && Same(anchor.c, r) ? anchor : null;
    }

    // SurfaceBuilder numbers vertices as first encountered on triangles whose main bones are present and included.
    // Long edges can drop triangles after this numbering, so the picked triangle index itself isn't a source index.
    private static int SourceTriangle(ContactBody subject, BodySurface surface, int triangle)
    {
        var skin = subject.Skin;
        var included = new bool[skin.Bones.Length];
        for (var i = 0; i < included.Length; i++)
            included[i] = subject.Pose[i].M44 != 0 && subject.Exclude?.Contains(skin.Bones[i]) != true;
        bool Includes(int v) => skin.Main[v] < 0 || included[skin.Main[v]];
        var map = new int[skin.Positions.Length];
        Array.Fill(map, -1);
        var next = 0;
        var x = surface.CornerVertex(triangle, 0);
        var y = surface.CornerVertex(triangle, 1);
        var z = surface.CornerVertex(triangle, 2);
        for (var i = 0; i < skin.Triangles.Length; i += 3)
        {
            var a = skin.Triangles[i];
            var b = skin.Triangles[i + 1];
            var c = skin.Triangles[i + 2];
            if (!Includes(a) || !Includes(b) || !Includes(c))
                continue;
            for (var k = i; k < i + 3; k++)
            {
                ref var index = ref map[skin.Triangles[k]];
                if (index < 0)
                    index = next++;
            }
            if (map[a] == x && map[b] == y && map[c] == z)
                return i / 3;
        }
        return -1;
    }

    private static bool Basis(Vector3 p, Vector3 q, Vector3 r, out Vector3 along, out Vector3 across, out Vector3 face)
    {
        along = q - p;
        face = Vector3.Cross(along, r - p);
        across = default;
        if (!(along.LengthSquared() is > 1e-14f and < float.PositiveInfinity) ||
            !(face.LengthSquared() is > 1e-24f and < float.PositiveInfinity))
            return false;
        along = Vector3.Normalize(along);
        face = Vector3.Normalize(face);
        across = Vector3.Cross(face, along);
        return true;
    }

    public ContactFrame? At(Matrix4x4[] pose, Matrix4x4 world)
    {
        var p = a.At(pose, world);
        var q = b.At(pose, world);
        var r = c.At(pose, world);
        if (!Basis(p, q, r, out var along, out var across, out var face))
            return null;
        var normal = Vector3.Normalize(along * patch.X + across * patch.Y + face * patch.Z);
        var axis = MathF.Abs(patch.X) < 0.8f ? along : across;
        var tangent = Vector3.Normalize(axis - Vector3.Dot(axis, normal) * normal);
        var point = p * bary.X + q * bary.Y + r * bary.Z;
        return float.IsFinite(point.LengthSquared()) && float.IsFinite(tangent.LengthSquared()) ? new ContactFrame(point, normal, tangent) : null;
    }
}
