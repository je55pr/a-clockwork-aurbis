using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>Measures the authored collar/neck gaps through a full Godot walk cycle.</summary>
public partial class EsoTownClothesSeamSmoke : Node3D
{
    private static readonly string[] Anchors = { "T_1", "N", "H", "H_jaw3", "N_2" };

    // Bilateral samples around the lower head ring and the torso collar. Each
    // pair has the same authored skin weights and a 10–25 mm offset at rest.
    private static readonly (int Head, int Torso)[] Neckline =
    {
        (34, 292), (332, 1), (39, 291), (334, 4), (33, 293), (331, 0),
        (342, 5), (43, 289), (47, 9), (345, 9), (30, 366), (328, 369), (29, 367), (329, 367)
    };

    public override void _Ready()
    {
        try
        {
            Run();
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PushError($"ESO town clothes seam smoke failed: {error}");
            GetTree().Quit(1);
        }
    }

    private void Run()
    {
        string root = ProjectSettings.GlobalizePath("res://");
        string rigCache = Path.Combine(root, ".research", "npc-rigs");
        string geometryCache = Path.Combine(root, ".research", "npc-geometry");
        string install = System.Environment.GetEnvironmentVariable("ESO_ROOT") ?? @"C:\ESO\The Elder Scrolls Online";
        string manifest = System.Environment.GetEnvironmentVariable("ESO_MNF") ?? Path.Combine(install, "depot", "eso.mnf");
        var ids = Enumerable.Range(0, EsoHumanoidWardrobe.PartCount)
            .Select(i => EsoHumanoidWardrobe.Source(0, 0, i))
            .Concat(new[] { EsoHumanoidVisualLayer.HeadSourceId(0), 0x0029B2AFu });
        var rigs = new List<EsoSourceRig>();
        var meshes = new List<ArrayMesh>();
        using var archive = new EsoArchive(manifest);
        foreach (uint id in ids)
        {
            var record = archive.FindId(id).FirstOrDefault(r => archive.GetIdIndexFields(r.Ordinal).Flags == 0);
            string key = $"{id:X8}-a{record.ArchiveIndex}-o{record.Offset}-c{record.CompressedSize}-" +
                $"h{record.Hash:X8}-u{record.UncompressedSize}";
            var rig = EsoSourceRig.Read(Path.Combine(rigCache, key + "-rig.json"));
            rigs.Add(rig);
            meshes.Add(EsoHumanoidVisualLayer.LoadMesh(Path.Combine(geometryCache, key + "-v5.esm"), rig.MeshName, rig));
        }

        var body = SkinnedHumanoidAssembly.Build(rigs.Take(6).ToArray(), meshes.Take(6).ToArray());
        AddChild(body.Skeleton);
        var head = SkinnedHumanoidAssembly.Build(rigs.Skip(6).ToArray(), meshes.Skip(6).ToArray());
        AddChild(head.Skeleton);
        if (head.UniqueBones != 39 || head.SharedReferences != 17 || head.Instances[1].Skin.GetBindCount() != 12)
            throw new InvalidDataException("World head and hair no longer have their verified shared rig");
        var sync = new SkinnedAttachmentMotion(body.Skeleton, head.Skeleton, Anchors);
        var walk = EsoHumanoidWalkRetarget.Load(body.Skeleton, Path.Combine(rigCache, "original-humanoid601-walk-rig.json"),
            Path.Combine(rigCache, "original-humanoid601-walk-native.json"));
        void Pose(float time)
        {
            walk.Apply(time);
            sync.Apply();
        }

        CheckSeam(body.Instances[3], body.Skeleton, head.Instances[0], head.Skeleton, Pose, walk.Duration);
        body.Skeleton.ResetBonePoses();
        sync.Apply();
        for (int bone = 0; bone < head.Skeleton.GetBoneCount(); bone++)
            if (!head.Skeleton.GetBoneGlobalPose(bone).IsEqualApprox(head.Skeleton.GetBoneGlobalRest(bone)))
                throw new InvalidDataException($"Head pose did not return to its authored rest at bone {bone}");
    }

    private static void CheckSeam(MeshInstance3D torso, Skeleton3D bodyRig, MeshInstance3D head,
        Skeleton3D headRig, Action<float> pose, float duration)
    {
        var torsoVertices = new SkinnedLandmarks(torso, bodyRig);
        var headVertices = new SkinnedLandmarks(head, headRig);
        var rest = new float[Neckline.Length];
        for (int i = 0; i < rest.Length; i++)
        {
            var (a, b) = Neckline[i];
            rest[i] = headVertices.Rest(a).DistanceTo(torsoVertices.Rest(b));
            if (rest[i] is < 0.009f or > 0.026f)
                throw new InvalidDataException($"Authored neckline sample {i} changed ({rest[i]:F5} m)");
        }

        float maximumGrowth = 0f;
        float headMovement = 0f;
        int headControl = headRig.FindBone("H");
        Vector3 headStart = headRig.GetBoneGlobalRest(headControl).Origin;
        int frames = Mathf.CeilToInt(duration * EsoHumanoidWalkRetarget.FrameRate);
        for (int frame = 0; frame < frames; frame++)
        {
            pose((float)frame / EsoHumanoidWalkRetarget.FrameRate);
            headMovement = MathF.Max(headMovement, headRig.GetBoneGlobalPose(headControl).Origin.DistanceTo(headStart));
            torsoVertices.RefreshPose();
            headVertices.RefreshPose();
            for (int i = 0; i < rest.Length; i++)
            {
                var (a, b) = Neckline[i];
                float gap = headVertices.Posed(a).DistanceTo(torsoVertices.Posed(b));
                if (!float.IsFinite(gap))
                    throw new InvalidDataException($"Non-finite skin pose at neckline sample {i}, frame {frame}");
                maximumGrowth = MathF.Max(maximumGrowth, gap - rest[i]);
            }
        }

        if (headMovement < 0.025f || maximumGrowth > 0.006f)
            throw new InvalidDataException($"Head movement {headMovement:F5} m, neck gap growth {maximumGrowth:F5} m");
        GD.Print($"PASS ESO town-clothes walk seam: {rest.Length} original neckline pairs across {frames} " +
            $"frames, max gap growth {maximumGrowth * 1000f:F3} mm, head motion {headMovement:F3} m");
    }

    private sealed class SkinnedLandmarks
    {
        private readonly Vector3[] _points;
        private readonly int[] _indices;
        private readonly float[] _weights;
        private readonly Skeleton3D _rig;
        private readonly Skin _skin;
        private readonly Transform3D[] _bindPoses;

        internal SkinnedLandmarks(MeshInstance3D mesh, Skeleton3D rig)
        {
            _rig = rig;
            _skin = mesh.Skin;
            _bindPoses = new Transform3D[_skin.GetBindCount()];
            var arrays = mesh.Mesh.SurfaceGetArrays(0);
            _points = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
            _indices = arrays[(int)Mesh.ArrayType.Bones].AsInt32Array();
            _weights = arrays[(int)Mesh.ArrayType.Weights].AsFloat32Array();
        }

        internal Vector3 Rest(int vertex) => _points[vertex];

        internal void RefreshPose()
        {
            for (int i = 0; i < _bindPoses.Length; i++)
                _bindPoses[i] = _rig.GetBoneGlobalPose(_skin.GetBindBone(i)) * _skin.GetBindPose(i);
        }

        internal Vector3 Posed(int vertex)
        {
            Vector3 position = Vector3.Zero;
            for (int influence = vertex * 4; influence < vertex * 4 + 4; influence++)
                position += (_bindPoses[_indices[influence]] * _points[vertex]) * _weights[influence];
            return position;
        }
    }
}
