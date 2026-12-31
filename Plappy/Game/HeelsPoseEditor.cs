using System.Collections;
using System.Numerics;
using System.Reflection;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.SubKinds;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using Plappy.Sync;

namespace Plappy.Game;

/// <summary>Edits the local player's live stacks. The public SetPose gate replaces the whole character, including playback and minions.</summary>
internal sealed partial class HeelsPoseEditor(IDalamudPluginInterface pi, IObjectTable objects, IPluginLog log)
{
    private sealed class Unavailable(string message) : Exception(message);

    private sealed record Scope(Binding Api, nint Actor, ulong Id, nint Draw, object Skeleton, object Capability, object Pose,
        (ushort, ushort) Timelines, bool Global);
    private sealed record Gesture(Scope Scope, LivePoseStacks Stacks);

    private readonly ICallGateSubscriber<(int, int)> version = pi.GetIpcSubscriber<(int, int)>("LivePose.ApiVersion");
    private readonly IDalamudPluginInterface plugin = pi;
    private readonly IObjectTable players = objects;
    private readonly IPluginLog pluginLog = log;
    private Binding? binding;
    private Gesture? moving, undo;
    private long nextLook;
    private string? unavailable;
    private bool warned;
    private ContactActor? Remote { get; init; }
    private IPlayerCharacter? Player => LivePoseSkeleton.Player(players, Remote);
    private string? CombatProblem => players.LocalPlayer?.StatusFlags.HasFlag(StatusFlags.InCombat) == true
        ? "Finish combat to adjust your LivePose." : Remote != null && Player?.StatusFlags.HasFlag(StatusFlags.InCombat) == true
        ? "Waiting for your partner to finish combat." : null;

    /// <summary>A separate transient layer for this participant. Only the local editor can modify authored stacks.</summary>
    public HeelsPoseEditor For(ContactActor actor) => new(plugin, players, pluginLog) { Remote = actor };

    public string? Problem
    {
        get
        {
            if (CombatProblem is { } combat)
                return combat;
            if (Environment.TickCount64 >= nextLook)
            {
                nextLook = Environment.TickCount64 + 500;
                unavailable = Try(() =>
                {
                    var scope = Current();
                    if (undo?.Scope != scope)
                        undo = null;
                });
                if (unavailable != null)
                    undo = null;
            }
            return unavailable;
        }
    }

    public bool CanUndo => moving == null && undo != null;

    public string? Begin() => Try(() =>
    {
        if (moving != null)
            throw new Unavailable("Release the current handle first.");
        if (CombatProblem is { } combat)
            throw new Unavailable(combat);
        var scope = Current();
        if (undo?.Scope != scope)
            undo = null;
        moving = new Gesture(scope, new LivePoseStacks());
    });

    public string? Apply(IReadOnlyDictionary<string, Quaternion> rotations) => Try(() =>
    {
        var gesture = moving ?? throw new Unavailable("Pick up the handle again.");
        if (CombatProblem is { } combat)
            throw new Unavailable(combat);
        Match(gesture);
        var values = new Dictionary<string, object>(rotations.Count);
        foreach (var (bone, rotation) in rotations)
        {
            var length = rotation.LengthSquared();
            if (!float.IsFinite(length) || length < .000001f)
                throw new Unavailable("The limb has no usable rotation in this pose.");
            values.Add(bone, gesture.Scope.Api.Stack(Quaternion.Normalize(rotation)));
        }
        Replace(gesture, values);
    });

    public string? End()
    {
        var done = moving;
        moving = null;
        if (done == null || !done.Stacks.Changed)
            return null;
        return Try(() =>
        {
            Match(done);
            if (!done.Stacks.Matches(name => done.Scope.Api.Stacks(done.Scope.Pose, name)))
                throw Lost("This limb was edited in LivePose. Pick up the handle again.");
            undo = done;
            done.Scope.Api.Announce(done.Scope);
        });
    }

    public string? Undo() => Try(() =>
    {
        var gesture = undo ?? throw new Unavailable("There is no drag to undo.");
        if (moving != null)
            throw new Unavailable("Release the current handle first.");
        Match(gesture);
        Replace(gesture, new Dictionary<string, object>());
        undo = null;
        gesture.Scope.Api.Announce(gesture.Scope);
    });

    private void Match(Gesture gesture)
    {
        if (gesture.Scope != Current())
            throw Lost("The character or animation changed. Pick up the handle again.");
    }

    private void Replace(Gesture gesture, Dictionary<string, object> values)
    {
        if (!gesture.Stacks.Replace(values, name => gesture.Scope.Api.Stacks(gesture.Scope.Pose, name)))
            throw Lost("This limb was edited in LivePose. Pick up the handle again.");
    }

    private Unavailable Lost(string message)
    {
        moving = undo = null;
        return new Unavailable(message);
    }

    private unsafe Scope Current(bool editingTimeline = true, bool attachIfMissing = false)
    {
        if (Remote != null && editingTimeline)
            throw new Unavailable("Pose edits are available on your own character.");
        if (Player is not { } player)
            throw new Unavailable(Remote == null ? "Sign in on a character to use LivePose." : "Waiting for your partner to appear.");
        if (!version.HasFunction)
        {
            binding = null;
            throw new Unavailable("Enable LivePose in Simple Heels to pose your character.");
        }
        if (version.InvokeFunc().Item1 != 1)
            throw new Unavailable("This version of Heels LivePose is unsupported.");
        var character = (Character*)player.Address;
        var draw = (nint)character->DrawObject;
        if (draw == 0)
            throw new Unavailable("Waiting for your character to be drawn.");
        var manager = binding?.Manager();
        if (manager == null)
        {
            binding = null;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies().Where(a => a.GetName().Name == "LivePose"))
            {
                var candidate = new Binding(assembly);
                if (candidate.Manager() is not { } service)
                    continue;
                if (binding != null)
                {
                    binding = null;
                    throw new Unavailable("More than one LivePose module is active.");
                }
                (binding, manager) = (candidate, service);
            }
            if (binding == null)
                throw new Unavailable("Waiting for Heels LivePose.");
        }
        var cap = binding!.Capability(manager!, player.Address);
        if (cap == null && Remote != null && attachIfMissing)
        {
            binding.Attach(player);
            cap = binding.Capability(manager!, player.Address);
        }
        if (cap == null || binding.Ready.GetValue(cap) is not true || binding.Skeleton.GetValue(cap) is not { } skeleton)
            throw new Unavailable("Heels LivePose is waiting for your character.");
        var global = (bool)binding.Cursed.GetValue(cap)!;
        var timelines = (character->Timeline.TimelineSequencer.GetSlotTimeline(0u), character->Timeline.TimelineSequencer.GetSlotTimeline(1u));
        if (editingTimeline && !global && (timelines == default || timelines != ((ushort, ushort))binding.Timelines.GetValue(cap)!))
            throw new Unavailable("Waiting for LivePose to read this animation.");
        return new Scope(binding, player.Address, player.GameObjectId, draw, skeleton, cap, binding.Pose.GetValue(cap)!, global ? default : timelines, global);
    }

    private string? Try(Action action)
    {
        try { action(); return null; }
        catch (Unavailable ex) { return ex.Message; }
        catch (Exception ex)
        {
            if (!warned)
                pluginLog.Warning(ex, "Heels LivePose could not edit the local pose.");
            warned = true;
            return "Plappy could not access this version of Heels LivePose.";
        }
    }

    // Bind once to the installed module. All writes are on the framework thread, between LivePose's skeleton updates.
    private sealed class Binding
    {
        private readonly MethodInfo manager, heels, capability, getBone, update, publish;
        private readonly ConstructorInfo entityId, boneId, makeStack;
        private readonly PropertyInfo stacks;
        private readonly Type list, transform;
        private readonly FieldInfo rotation;
        private readonly object characterSlot, propagation, disabled;
        public readonly PropertyInfo Ready, Skeleton, Pose, Timelines, Cursed;

        public Binding(Assembly assembly)
        {
            Type TypeOf(string name) => assembly.GetType("LivePose." + name, throwOnError: true)!;
            var lookup = TypeOf("LivePose").GetMethod("TryGetService", BindingFlags.Static | BindingFlags.Public)!;
            var entities = TypeOf("Entities.EntityManager");
            var id = TypeOf("Entities.Core.EntityId");
            entityId = id.GetConstructor([typeof(string)])!;
            var cap = TypeOf("Capabilities.Posing.SkeletonPosingCapability");
            manager = lookup.MakeGenericMethod(entities);
            capability = entities.GetMethod("TryGetCapabilityFromEntity")!.MakeGenericMethod(cap);
            Ready = cap.GetProperty("IsReady")!;
            Skeleton = cap.GetProperty("CharacterSkeleton")!;
            Cursed = cap.GetProperty("CursedMode")!;
            Timelines = cap.GetProperty("ActiveBodyTimelines")!;
            Pose = cap.GetProperty("PoseInfo")!;
            update = cap.GetMethod("UpdatePoseCache", [typeof(bool)])!;
            var heelsService = TypeOf("IPC.HeelsService");
            heels = lookup.MakeGenericMethod(heelsService);
            publish = heelsService.GetMethod("SetPlayerPoseTag", Type.EmptyTypes)!;
            var poseId = TypeOf("Game.Posing.BonePoseInfoId");
            var slot = TypeOf("Game.Posing.PoseInfoSlot");
            characterSlot = Enum.Parse(slot, "Character");
            boneId = poseId.GetConstructor([typeof(string), typeof(int), slot])!;
            getBone = Pose.PropertyType.GetMethod("GetPoseInfo", [poseId])!;
            stacks = getBone.ReturnType.GetProperty("Stacks")!;
            var entry = TypeOf("Game.Posing.BonePoseTransformInfo");
            list = typeof(List<>).MakeGenericType(entry);
            var components = TypeOf("Core.TransformComponents");
            propagation = Enum.Parse(components, "Position, Rotation");
            var ik = TypeOf("Game.Posing.BoneIKInfo");
            disabled = ik.GetField("Disabled")!.GetValue(null)!;
            transform = TypeOf("Core.Transform");
            rotation = transform.GetField("Rotation")!;
            makeStack = entry.GetConstructor([components, ik, transform])!;
            if (rotation.FieldType != typeof(Quaternion) || makeStack == null || update == null || publish == null
                || ik.GetField("Enabled")!.GetValue(disabled) is not false)
                throw new NotSupportedException("Unrecognized LivePose stack.");
        }

        private static object? Service(MethodInfo lookup)
        {
            object?[] args = [null];
            return lookup.Invoke(null, args) is true ? args[0] : null;
        }

        public object? Manager() => Service(manager);
        public object? FindService(Type type) => Service(manager.GetGenericMethodDefinition().MakeGenericMethod(type));

        public void Attach(IPlayerCharacter player)
        {
            // The registration part of Heels' IPC SetPose. Attachment builds the actor's capabilities; Heels detaches
            // them when the character is destroyed. Its timeline, authored poses and playback stay under Heels' control.
            var assembly = manager.DeclaringType!.Assembly;
            var posed = assembly.GetType("LivePose.FakePoseService", true)!;
            var actors = assembly.GetType("LivePose.Entities.EntityActorManager", true)!;
            var fake = FindService(posed) ?? throw new Unavailable("Waiting for the Heels pose service.");
            var entities = FindService(actors) ?? throw new Unavailable("Waiting for the Heels actor service.");
            var attach = actors.GetMethod("AttachActor", [typeof(IGameObject)])!;
            var set = posed.GetMethod("SetPosed", [typeof(IGameObject), typeof(bool)])!;
            var wasPosed = (bool)posed.GetMethod("IsPosed", [typeof(IGameObject)])!.Invoke(fake, [player])!;
            try
            {
                if (!wasPosed)
                    set.Invoke(fake, [player, true]);
                attach.Invoke(entities, [player]);
            }
            finally
            {
                if (!wasPosed)
                    set.Invoke(fake, [player, false]);
            }
        }

        public object? Capability(object service, nint address)
        {
            object?[] args = [entityId.Invoke([$"actor_{address}"]), null, false, false];
            return capability.Invoke(service, args) is true ? args[1] : null;
        }

        public IList Stacks(object pose, string bone)
        {
            var id = boneId.Invoke([bone, 0, characterSlot]);
            var info = getBone.Invoke(pose, [id]);
            var found = stacks.GetValue(info);
            if (found?.GetType() != list)
                throw new NotSupportedException("Unrecognized LivePose stack collection.");
            return (IList)found;
        }

        public object Stack(Quaternion turn)
        {
            // LivePose positions and scales are additive deltas, with zero for both.
            var value = Activator.CreateInstance(transform)!;
            rotation.SetValue(value, turn);
            return makeStack.Invoke([propagation, disabled, value]);
        }

        public void Announce(Scope scope)
        {
            if (!scope.Global)
                update.Invoke(scope.Capability, [true]);
            else if (Service(heels) is { } service)
                publish.Invoke(service, null);
        }
    }
}
