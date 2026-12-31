using System.Collections;
using Plappy.Sync;
using static Plappy.Tests.Support;

namespace Plappy.Tests;

internal static class LivePoseStackScenarios
{
    public static void Ownership()
    {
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
