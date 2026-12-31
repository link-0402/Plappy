using System.Collections;
using System.Numerics;

namespace Plappy.Sync;

internal readonly record struct LivePoseBone(string Name, int Partial, string Label);

internal static class LivePoseCatalog
{
    private static IList Partials(object skeleton) => (IList)skeleton.GetType().GetProperty("Partials")!.GetValue(skeleton)!;

    public static bool SamePose(object skeleton, int partial, nint pose)
    {
        var parts = Partials(skeleton);
        if ((uint)partial >= parts.Count || parts[partial] is not { } part)
            return false;
        var poses = (IList)part.GetType().GetProperty("Poses")!.GetValue(part)!;
        return pose != 0 && poses.Count != 0 && Equals(poses[0], pose);
    }

    public static IReadOnlyList<LivePoseBone> List(object skeleton)
    {
        var result = new List<LivePoseBone>();
        var parts = Partials(skeleton);
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i] is not { } part)
                continue;
            var poses = (IList)part.GetType().GetProperty("Poses")!.GetValue(part)!;
            if (poses.Count == 0 || Equals(poses[0], nint.Zero))
                continue;
            var bones = (IDictionary)part.GetType().GetProperty("Bones")!.GetValue(part)!;
            foreach (var bone in bones.Values)
            {
                if (bone == null)
                    continue;
                var type = bone.GetType();
                // Heels copies the parent transform over connected partial roots after applying stacks.
                if (type.GetField("IsPartialRoot")!.GetValue(bone) is true &&
                    type.GetField("IsSkeletonRoot")!.GetValue(bone) is false && type.GetField("Parent")!.GetValue(bone) != null)
                    continue;
                if (type.GetField("Name")!.GetValue(bone) is string { Length: > 0 } name)
                    result.Add(new(name, i, type.GetProperty("FriendlyName")?.GetValue(bone) as string ?? name));
            }
        }
        return result;
    }
}

/// <summary>Heels adds position and scale in model space and post-multiplies the rotation.</summary>
internal readonly record struct LivePoseDelta(Vector3 Position, Quaternion Rotation, Vector3 Scale)
{
    public static LivePoseDelta? Create(Vector3 position, Vector3 degrees, Vector3 scale, Vector3 initialScale)
    {
        var result = initialScale + scale;
        if (!float.IsFinite(position.LengthSquared()) || !float.IsFinite(degrees.LengthSquared()) ||
            !float.IsFinite(result.LengthSquared()) || !float.IsFinite(scale.LengthSquared()) ||
            scale.X != 0 && result.X <= 0 || scale.Y != 0 && result.Y <= 0 || scale.Z != 0 && result.Z <= 0)
            return null;
        var radians = degrees * (MathF.PI / 180);
        var turn = Quaternion.CreateFromYawPitchRoll(radians.Y, radians.X, radians.Z);
        return new LivePoseDelta(position, Quaternion.Normalize(turn), scale);
    }
}
