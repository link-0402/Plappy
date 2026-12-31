using System.Collections;

namespace Plappy.Sync;

/// <summary>One drag owns the last stack it appended to each bone. The entries before it belong to LivePose.</summary>
internal sealed class LivePoseStacks
{
    private sealed class Bone(IList stacks)
    {
        public readonly IList Stacks = stacks;
        public readonly object[] Before = stacks.Cast<object>().ToArray();
        public object? Added;

        public bool Matches(IList current)
        {
            if (!ReferenceEquals(current, Stacks) || current.Count != Before.Length + (Added == null ? 0 : 1))
                return false;
            for (var i = 0; i < Before.Length; i++)
                if (!Equals(current[i], Before[i]))
                    return false;
            return Added == null || Equals(current[Before.Length], Added);
        }
    }

    private readonly Dictionary<string, Bone> bones = [];
    public bool Changed => bones.Values.Any(bone => bone.Added != null);

    public bool Matches(Func<string, IList> stacks) => bones.All(pair => pair.Value.Matches(stacks(pair.Key)));

    /// <summary>Replace this drag's contribution from its starting pose. An empty set takes it off.</summary>
    public bool Replace(IReadOnlyDictionary<string, object> values, Func<string, IList> stacks)
    {
        foreach (var name in values.Keys)
            if (!bones.ContainsKey(name))
                bones.Add(name, new Bone(stacks(name)));
        // Check the whole limb before writing to any joint. LivePose can replace a pose or edit its stacks in place.
        if (!Matches(stacks))
            return false;
        foreach (var (name, bone) in bones)
        {
            values.TryGetValue(name, out var next);
            if (Equals(next, bone.Added))
                continue;
            if (next == null)
                bone.Stacks.RemoveAt(bone.Before.Length);
            else if (bone.Added == null)
                bone.Stacks.Add(next);
            else
                bone.Stacks[bone.Before.Length] = next;
            bone.Added = next;
        }
        return true;
    }
}
