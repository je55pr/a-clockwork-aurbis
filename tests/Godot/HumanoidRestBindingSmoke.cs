using System;
using System.IO;
using System.Text.Json;
using Godot;

namespace EsoTest;

public partial class HumanoidRestBindingSmoke : Node3D
{
    public override void _Ready()
    {
        try
        {
            CheckBinding();
            GD.Print("PASS humanoid attachment keeps its inverse bind while posed and rejects a different rest");
            GetTree().Quit(0);
        }
        catch (Exception ex)
        {
            GD.PushError($"Humanoid rest binding smoke failed: {ex}");
            GetTree().Quit(1);
        }
    }

    private void CheckBinding()
    {
        var parentRest = new Transform3D(new Basis(Vector3.Up, 0.4f), new Vector3(1f, 2f, 3f));
        var attachmentRest = new Transform3D(new Basis(Vector3.Right, -0.3f), new Vector3(0.25f, 0.5f, 0.75f));
        var inverseBind = (parentRest * attachmentRest).AffineInverse();
        var attachment = ReadSyntheticRig(parentRest.AffineInverse(), inverseBind);

        var skeleton = new Skeleton3D();
        AddChild(skeleton);
        skeleton.AddBone("Parent");
        skeleton.AddBone("Attachment");
        skeleton.SetBoneParent(1, 0);
        skeleton.SetBoneRest(0, parentRest);
        skeleton.SetBoneRest(1, attachmentRest);
        skeleton.ResetBonePoses();
        using var atRest = attachment.BindToMergedSourceRest(skeleton);

        skeleton.SetBonePoseRotation(0, new Quaternion(Vector3.Forward, 0.7f));
        skeleton.SetBonePosePosition(0, new Vector3(-2f, 1f, 4f));
        if (skeleton.GetBoneGlobalPose(1).IsEqualApprox(skeleton.GetBoneGlobalRest(1)))
            throw new InvalidOperationException("Test pose did not move the attachment bone");

        using var inMotion = attachment.BindToMergedSourceRest(skeleton);
        if (atRest.GetBindCount() != 1 || inMotion.GetBindCount() != 1 ||
            atRest.GetBindBone(0) != 1 || inMotion.GetBindBone(0) != 1 ||
            !atRest.GetBindPose(0).IsEqualApprox(inverseBind) ||
            !inMotion.GetBindPose(0).IsEqualApprox(inverseBind))
            throw new InvalidOperationException("Binding changed with the parent pose");

        skeleton.SetBoneRest(1, new Transform3D(attachmentRest.Basis, attachmentRest.Origin + Vector3.Up));
        try
        {
            using var wrongRest = attachment.BindToMergedSourceRest(skeleton);
        }
        catch (InvalidDataException)
        {
            return;
        }
        throw new InvalidOperationException("An incompatible attachment rest was accepted");
    }

    private static EsoSourceRig ReadSyntheticRig(Transform3D parentInverse, Transform3D attachmentInverse)
    {
        var vertex = new { Indices = new[] { 0, 0, 0, 0 }, Weights = new[] { 1f, 0f, 0f, 0f } };
        var fixture = new
        {
            RigMeshes = new[]
            {
                new { Name = "TestAttachment", BindingNames = new[] { "Attachment" }, Vertices = new[] { vertex, vertex, vertex } }
            },
            RigSkeletons = new[]
            {
                new
                {
                    Bones = new[]
                    {
                        new { Name = "Parent", Parent = -1, InverseWorld = Matrix(parentInverse) },
                        new { Name = "Attachment", Parent = 0, InverseWorld = Matrix(attachmentInverse) }
                    }
                }
            }
        };

        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(fixture));
            return EsoSourceRig.Read(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static float[] Matrix(Transform3D t) => new[]
    {
        t.Basis.X.X, t.Basis.X.Y, t.Basis.X.Z, 0f,
        t.Basis.Y.X, t.Basis.Y.Y, t.Basis.Y.Z, 0f,
        t.Basis.Z.X, t.Basis.Z.Y, t.Basis.Z.Z, 0f,
        t.Origin.X, t.Origin.Y, t.Origin.Z, 1f
    };
}
