using System.Numerics;
using Ape.Posing;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using Plappy.Sync;

namespace Plappy.Game;

/// <summary>Addresses are compared only. All native objects are looked up again on the current frame.</summary>
internal readonly record struct LivePoseIdentity(ushort Index, ulong ObjectId, nint Actor, nint Draw, nint Render, nint Pose, nint Rig, uint Resource, int Count);

internal readonly record struct LivePosePoint(LivePoseIdentity Identity, Vector3 Position, Matrix4x4 World);

/// <summary>Reads the local player's drawn body skeleton for a LivePose drag. Framework thread only.</summary>
internal sealed unsafe class LivePoseSkeleton(IObjectTable objects)
{
    private LivePoseIdentity cached;
    private string? selected;
    private int index;

    public LivePosePoint? Read(string bone)
    {
        var pose = Find(out var identity, out var world);
        if (pose == null)
            return null;
        if (cached != identity || selected != bone)
        {
            (cached, selected, index) = (identity, bone, -1);
            for (var i = 0; i < identity.Count; i++)
                if (pose->Skeleton->Bones[i].Name.String == bone)
                {
                    index = i;
                    break;
                }
        }
        if (index < 0)
            return null;
        var model = Models(pose, identity.Count);
        if (model == null)
            return null;
        var translation = model[index].Translation;
        var at = Vector3.Transform(new Vector3(translation.X, translation.Y, translation.Z), world);
        return float.IsFinite(at.LengthSquared()) ? new LivePosePoint(identity, at, world) : null;
    }

    public LivePoseLimb? Capture(string bone, LivePoseIdentity expected)
    {
        var pose = Find(out var identity, out _);
        if (pose == null || identity != expected)
            return null;
        var model = Models(pose, identity.Count);
        if (model == null)
            return null;
        var rig = pose->Skeleton;
        var bones = new RigBone[identity.Count];
        var start = new MotionTransform[bones.Length];
        for (var i = 0; i < bones.Length; i++)
        {
            bones[i] = new RigBone(rig->Bones[i].Name.String ?? string.Empty, rig->ParentIndices[i], Transform(rig->ReferencePose[i]));
            start[i] = Transform(model[i]);
        }
        return LivePoseLimb.Create(new PoseRig("Local player", [.. bones]), start, bone);
    }

    private hkaPose* Find(out LivePoseIdentity identity, out Matrix4x4 world)
    {
        identity = default;
        world = default;
        var local = objects.LocalPlayer;
        if (local == null || local.Address == 0)
            return null;
        var character = (Character*)local.Address;
        var drawn = character->GameObject.DrawObject == null ? null : character->GetCharacterBase();
        if (drawn == null || drawn->GetModelType() != CharacterBase.ModelType.Human)
            return null;
        var render = drawn->Skeleton;
        if (render == null || render->PartialSkeletonCount is < 1 or > 64 || render->PartialSkeletons == null)
            return null;
        var body = &render->PartialSkeletons[0];
        var pose = body->GetHavokPose(0);
        var rig = pose == null ? null : pose->Skeleton;
        if (rig == null || rig->Bones.Data == null || rig->Bones.Length is < 1 or > 4096 ||
            rig->ParentIndices.Data == null || rig->ParentIndices.Length != rig->Bones.Length ||
            rig->ReferencePose.Data == null || rig->ReferencePose.Length != rig->Bones.Length)
            return null;
        var root = new MotionTransform(render->Transform.Position, render->Transform.Rotation, render->Transform.Scale);
        if (!LivePoseLimb.Valid(root) || Math.Min(Math.Abs(root.Scale.X), Math.Min(Math.Abs(root.Scale.Y), Math.Abs(root.Scale.Z))) < 1e-6f)
            return null;
        world = Matrix4x4.CreateScale(root.Scale) * Matrix4x4.CreateFromQuaternion(Quaternion.Normalize(root.Rotation)) * Matrix4x4.CreateTranslation(root.Position);
        var handle = body->SkeletonResourceHandle;
        identity = new LivePoseIdentity(character->GameObject.ObjectIndex, local.GameObjectId, (nint)character, (nint)drawn, (nint)render, (nint)pose,
            (nint)rig, handle == null ? 0 : handle->Id, rig->Bones.Length);
        return pose;
    }

    private static hkQsTransformf* Models(hkaPose* pose, int count)
    {
        var synced = pose->GetSyncedPoseModelSpace();
        return synced != null && synced->Length == count ? synced->Data : null;
    }

    private static MotionTransform Transform(in hkQsTransformf bone) => new(
        new Vector3(bone.Translation.X, bone.Translation.Y, bone.Translation.Z),
        new Quaternion(bone.Rotation.X, bone.Rotation.Y, bone.Rotation.Z, bone.Rotation.W),
        new Vector3(bone.Scale.X, bone.Scale.Y, bone.Scale.Z));
}
