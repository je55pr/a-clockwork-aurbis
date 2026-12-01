using System;
using Godot;

namespace EsoTest;

/// <summary>
/// Switches one existing garment to a separate pose while retaining its
/// original mesh, skin resource, binding indices and inverse binds.
/// </summary>
internal sealed class EsoHumanoidRobePreview
{
    private readonly Skeleton3D _body;
    private readonly MeshInstance3D _garment;
    private readonly NodePath _bodySkeletonPath;
    internal Skeleton3D Skeleton { get; }

    internal EsoHumanoidRobePreview(Skeleton3D body, MeshInstance3D garment)
    {
        if (garment.GetParent() != body || garment.Skin == null ||
            garment.GetNodeOrNull<Skeleton3D>(garment.Skeleton) != body)
            throw new ArgumentException("The garment must already be skinned to the body", nameof(garment));

        _body = body;
        _garment = garment;
        _bodySkeletonPath = garment.Skeleton;
        Skeleton = new Skeleton3D { Name = "Original601RobeSkeleton" };
        for (int i = 0; i < body.GetBoneCount(); i++)
        {
            Skeleton.AddBone(body.GetBoneName(i));
            int parent = body.GetBoneParent(i);
            if (parent >= 0)
                Skeleton.SetBoneParent(i, parent);
            Skeleton.SetBoneRest(i, body.GetBoneRest(i));
        }
        Skeleton.ResetBonePoses();

        // Godot owns attached children. The preview owns this node while
        // detached in rest mode, so release it when the body leaves the scene.
        body.TreeExiting += FreeDetachedSkeleton;
    }

    internal void Show()
    {
        if (Skeleton.GetParent() != null)
            return;

        _body.AddChild(Skeleton);
        _garment.Skeleton = _garment.GetPathTo(Skeleton);
    }

    internal void Hide()
    {
        if (Skeleton.GetParent() == null)
            return;

        _garment.Skeleton = _bodySkeletonPath;
        _body.RemoveChild(Skeleton);
        Skeleton.ResetBonePoses();
    }

    private void FreeDetachedSkeleton()
    {
        if (GodotObject.IsInstanceValid(Skeleton) && Skeleton.GetParent() == null)
            Skeleton.Free();
    }
}
