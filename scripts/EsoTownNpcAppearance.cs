using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace EsoTest;

/// <summary>Skinned presentation for the verified male town outfit and haircut.</summary>
internal sealed class EsoTownNpcAppearance
{
    private static readonly string[] NeckJoints = { "T_1", "N", "H", "H_jaw3", "N_2" };
    private readonly EsoSourceRig[] _rigs;
    private readonly ArrayMesh[] _meshes;
    private readonly EsoHumanoidWalkRetarget.Clip _idle, _walk;
    private readonly Material?[] _materials;
    internal int BodyPartCount => _rigs.Length - 2;

    internal EsoTownNpcAppearance(EsoSourceRig[] rigs, ArrayMesh[] meshes,
        EsoHumanoidWalkRetarget.Clip idle, EsoHumanoidWalkRetarget.Clip walk, Material?[] materials)
    {
        if (rigs.Length != 9 || meshes.Length != rigs.Length ||
            materials.Length != rigs.Length || !idle.HasSameDrivers(walk))
            throw new InvalidDataException("Incomplete original town outfit or incompatible movement clips");
        _rigs = rigs;
        _meshes = meshes;
        _idle = idle;
        _walk = walk;
        _materials = materials;
    }

    internal Actor Instantiate(IReadOnlyList<Color> colors)
    {
        var root = new Node3D();
        try
        {
            int bodyParts = BodyPartCount;
            var body = SkinnedHumanoidAssembly.Build(_rigs[..bodyParts], _meshes[..bodyParts]);
            root.AddChild(body.Skeleton);
            body.Skeleton.Name = "TownOutfit";
            var head = SkinnedHumanoidAssembly.Build(_rigs[bodyParts..], _meshes[bodyParts..]);
            root.AddChild(head.Skeleton);
            head.Skeleton.Name = "HeadAndHair";
            for (int part = 0; part < _rigs.Length; part++)
            {
                var mesh = part < bodyParts ? body.Instances[part] : head.Instances[part - bodyParts];
                mesh.MaterialOverride = _materials[part] ?? new StandardMaterial3D
                {
                    AlbedoColor = colors[part],
                    Roughness = 0.86f,
                    Metallic = 0.02f,
                    CullMode = BaseMaterial3D.CullModeEnum.Disabled
                };
                mesh.ExtraCullMargin = 0.6f;
            }
            return new Actor(root, body.Skeleton, head.Skeleton, _idle, _walk);
        }
        catch
        {
            root.Free();
            throw;
        }
    }

    internal sealed class Actor
    {
        private readonly EsoHumanoidWalkRetarget _idle, _walk;
        private readonly SkinnedAttachmentMotion _neck;
        private readonly Skeleton3D _head;
        private readonly int _headIndex;
        private readonly Transform3D _headInverseRest;
        private float _idleTime, _walkTime, _walkWeight;

        internal Node3D Root { get; }
        internal Node3D Face { get; } = new() { Name = "FaceDetails" };

        internal Actor(Node3D root, Skeleton3D body, Skeleton3D head,
            EsoHumanoidWalkRetarget.Clip idle, EsoHumanoidWalkRetarget.Clip walk)
        {
            Root = root;
            _idle = idle.Bind(body);
            _walk = walk.Bind(body);
            // Head_008 weights the back of the scalp to Helmet, a sibling of H.
            _neck = new SkinnedAttachmentMotion(body, head, NeckJoints, ("H", "Helmet"));
            _head = head;
            _headIndex = head.FindBone("H");
            _headInverseRest = head.GetBoneGlobalRest(_headIndex).AffineInverse();
            Root.AddChild(Face);
        }

        internal float Update(float delta, float walking)
        {
            _idleTime = Mathf.PosMod(_idleTime + delta, _idle.Duration);
            _walkWeight = Mathf.MoveToward(_walkWeight, walking, 5f * delta);
            if (_walkWeight > 0f)
                _walkTime = Mathf.PosMod(_walkTime + delta * _walkWeight, _walk.Duration);
            _idle.BlendWith(_walk, _idleTime, _walkTime, _walkWeight);
            _neck.Apply();
            Face.Transform = _head.GetBoneGlobalPose(_headIndex) * _headInverseRest;
            return _walkWeight;
        }
    }
}
