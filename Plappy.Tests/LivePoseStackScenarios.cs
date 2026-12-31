using System.Collections;
using System.Numerics;
using Plappy.Sync;
using static Plappy.Tests.Support;

namespace Plappy.Tests;

internal static class LivePoseStackScenarios
{
    private sealed class Joint(string name, bool connected = false)
    {
        public string Name = name;
        public bool IsPartialRoot = connected;
        public bool IsSkeletonRoot = false;
        public object? Parent = connected ? new() : null;
        public string FriendlyName => "Local " + Name;
    }

    private static void DirectEdits()
    {
        var skeleton = new
        {
            Partials = new[]
            {
                new { Poses = new nint[] { 10 }, Bones = new Dictionary<int, Joint> { [0] = new("jaw") } },
                new { Poses = new nint[] { 20 }, Bones = new Dictionary<int, Joint> { [0] = new("head", true), [1] = new("jaw") } },
                new { Poses = Array.Empty<nint>(), Bones = new Dictionary<int, Joint> { [0] = new("missing") } },
            },
        };
        Check(LivePoseCatalog.List(skeleton).SequenceEqual([new LivePoseBone("jaw", 0, "Local jaw"), new("jaw", 1, "Local jaw")]),
            "duplicate names retain their own partial, skipping connected roots and unloaded skeletons");
        Check(LivePoseCatalog.SamePose(skeleton, 1, 20) && !LivePoseCatalog.SamePose(skeleton, 1, 10) &&
            !LivePoseCatalog.SamePose(skeleton, 3, 20), "a stale or missing partial cannot receive the edit");
        var delta = LivePoseDelta.Create(Vector3.UnitX, new(0, 0, 90), -Vector3.UnitY / 2, Vector3.One);
        Check(delta is { } d && d.Position == Vector3.UnitX && d.Scale == -Vector3.UnitY / 2 &&
            Vector3.Distance(Vector3.Transform(Vector3.UnitX, d.Rotation), Vector3.UnitY) < .00001f,
            "a direct bone edit combines additive offsets with a local rotation in degrees");
        Check(LivePoseDelta.Create(default, default, -Vector3.UnitZ, Vector3.One) == null &&
            LivePoseDelta.Create(default, new(float.NaN), default, Vector3.One) == null &&
            LivePoseDelta.Create(new(float.PositiveInfinity), default, default, Vector3.One) == null,
            "invalid edits cannot collapse a bone or poison the pose");
    }

    public static void Ownership()
    {
        DirectEdits();
        var arm = new List<int> { 2, 4 };
        var wrist = new List<int>();
        IList Stacks(string name) => name == "arm" ? arm : wrist;
        var drag = new LivePoseStacks();
        Dictionary<string, object> first = new() { ["arm"] = 6, ["wrist"] = 8 };
        Dictionary<string, object> later = new() { ["arm"] = 12 };
        Check(drag.Replace(first, Stacks) && drag.Changed, "a drag adds across the limb");
        Check(drag.Replace(later, Stacks) && arm.SequenceEqual([2, 4, 12]) && wrist.Count == 0,
            "moving replaces the last turn and can return a joint to its starting pose");
        Check(drag.Replace(first, Stacks), "a joint can move again in the same gesture");
        wrist[0] = 9;
        Check(!drag.Replace(later, Stacks) && arm.SequenceEqual([2, 4, 6]) && wrist[0] == 9,
            "a competing edit at the last joint leaves the whole limb as found");
        wrist[0] = 8;
        arm[1] = 3;
        Check(!drag.Replace(new Dictionary<string, object>(), Stacks), "undo sees a change to an earlier stack");
        arm[1] = 4;
        Check(drag.Replace(new Dictionary<string, object>(), Stacks) && !drag.Changed && arm.SequenceEqual([2, 4]) && wrist.Count == 0,
            "undo removes this gesture alone");
    }
}
