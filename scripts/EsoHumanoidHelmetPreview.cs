using System.IO;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>Displays the original helmet on its own authored bind skeleton.</summary>
internal sealed class EsoHumanoidHelmetPreview
{
    private readonly Skeleton3D _skeleton;
    private readonly SkinnedAttachmentMotion _motion;
    internal MeshInstance3D Instance { get; }

    private EsoHumanoidHelmetPreview(Skeleton3D skeleton, MeshInstance3D instance,
        SkinnedAttachmentMotion motion)
    {
        _skeleton = skeleton;
        Instance = instance;
        _motion = motion;
    }

    internal static EsoHumanoidHelmetPreview Attach(Skeleton3D body, EsoSourceRig source,
        ArrayMesh mesh, Material material)
    {
        foreach (var joint in source.Bones)
        {
            int bodyBone = body.FindBone(joint.Name);
            if (bodyBone < 0)
                throw new InvalidDataException($"Helmet joint {joint.Name} is missing from the body");
            int bodyParent = body.GetBoneParent(bodyBone);
            string? bodyParentName = bodyParent < 0 ? null : body.GetBoneName(bodyParent).ToString();
            string? helmetParentName = joint.Parent < 0 ? null : source.Bones[joint.Parent].Name;
            if (bodyParentName != helmetParentName)
                throw new InvalidDataException($"Helmet joint {joint.Name} has different authored ancestry");
        }

        var (skeleton, skin) = source.BuildSkeleton();
        try
        {
            skeleton.Name = "Original601HelmetSkeleton";
            var instance = new MeshInstance3D
            {
                Name = "Original601_" + source.MeshName,
                Mesh = mesh,
                Skin = skin,
                Skeleton = new NodePath(".."),
                MaterialOverride = material
            };
            skeleton.AddChild(instance);
            body.AddChild(skeleton);

            var joints = source.Bones.Select(joint => joint.Name).ToArray();
            var motion = new SkinnedAttachmentMotion(body, skeleton, joints);
            return new EsoHumanoidHelmetPreview(skeleton, instance, motion);
        }
        catch
        {
            skeleton.Free();
            throw;
        }
    }

    internal void Apply() => _motion.Apply();

    internal void Reset() => _skeleton.ResetBonePoses();
}
