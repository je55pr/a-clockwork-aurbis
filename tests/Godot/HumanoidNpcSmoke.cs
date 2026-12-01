using System;
using Godot;

namespace EsoTest;

/// <summary>Exercises the original NPC rig in Godot without external assets.</summary>
public partial class HumanoidNpcSmoke : Node3D
{
    private const float PlantedTolerance = 0.01f;
    private const float StepThreshold = 0.06f;
    private const float HandSwingThreshold = 0.025f;

    private readonly record struct Feet(Vector3 Left, Vector3 Right);

    public override async void _Ready()
    {
        try
        {
            var walker = new HumanoidNpc { Name = "Walker", AccentColor = Colors.Coral };
            var observer = new HumanoidNpc
            {
                Name = "Observer", Position = new Vector3(2f, 0f, 0f), AccentColor = Colors.Teal
            };
            AddChild(walker);
            AddChild(observer);
            walker.SetPlanarSpeed(0f);
            observer.SetPlanarSpeed(0f);

            var walkRig = walker.GetNode<Skeleton3D>("Skeleton");
            var idleRig = observer.GetNode<Skeleton3D>("Skeleton");
            VerifyBodyBinding(walker, walkRig);
            VerifyBodyBinding(observer, idleRig);
            foreach (string name in new[] { "Hips", "LeftUpperLeg", "RightUpperLeg",
                         "LeftLowerLeg", "RightLowerLeg", "RightHand" })
                RequireBone(walkRig, name);
            int leftFoot = RequireBone(walkRig, "LeftFoot");
            int rightFoot = RequireBone(walkRig, "RightFoot");
            int leftHand = RequireBone(walkRig, "LeftHand");
            int idleLeftFoot = RequireBone(idleRig, "LeftFoot");
            int idleRightFoot = RequireBone(idleRig, "RightFoot");

            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            Feet walkRest = ReadFeet(walkRig, leftFoot, rightFoot);
            Feet idleRest = ReadFeet(idleRig, idleLeftFoot, idleRightFoot);
            Vector3 handRest = walkRig.GetBoneGlobalPose(leftHand).Origin;
            for (int frame = 0; frame < 60; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                CheckPlanted(ReadFeet(walkRig, leftFoot, rightFoot), walkRest, "Idle");
            }

            walker.SetPlanarSpeed(1.6f);
            float leftStep = 0f;
            float rightStep = 0f;
            float handSwing = 0f;
            bool leftLeads = false;
            bool rightLeads = false;
            float leftGround = walkRig.GetBoneGlobalRest(leftFoot).Origin.Y;
            float rightGround = walkRig.GetBoneGlobalRest(rightFoot).Origin.Y;
            Feet lastWorldPose = default;
            int stanceFrames = 0;
            for (int frame = 0; frame < 150; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                // Translate at the same speed as the gait, using the actual process delta.
                walker.Position += Vector3.Back * (1.6f * (float)walker.GetProcessDeltaTime());
                Feet pose = ReadFeet(walkRig, leftFoot, rightFoot);
                Feet worldPose = new(walker.ToGlobal(pose.Left), walker.ToGlobal(pose.Right));
                if (frame > 30)
                {
                    stanceFrames += CheckStance(lastWorldPose.Left, worldPose.Left, leftGround);
                    stanceFrames += CheckStance(lastWorldPose.Right, worldPose.Right, rightGround);
                }
                lastWorldPose = worldPose;
                float leftStride = pose.Left.Z - walkRest.Left.Z;
                float rightStride = pose.Right.Z - walkRest.Right.Z;
                leftStep = MathF.Max(leftStep, MathF.Abs(leftStride));
                rightStep = MathF.Max(rightStep, MathF.Abs(rightStride));
                handSwing = MathF.Max(handSwing,
                    MathF.Abs(walkRig.GetBoneGlobalPose(leftHand).Origin.Z - handRest.Z));
                leftLeads |= leftStride > StepThreshold && rightStride < -StepThreshold;
                rightLeads |= rightStride > StepThreshold && leftStride < -StepThreshold;
                if (pose.Left.Y < leftGround - PlantedTolerance ||
                    pose.Right.Y < rightGround - PlantedTolerance)
                    throw new InvalidOperationException($"Walk drove an ankle below its rest height at frame {frame}");
                CheckPlanted(ReadFeet(idleRig, idleLeftFoot, idleRightFoot), idleRest,
                    "Second NPC while first NPC walks");
            }
            if (!leftLeads || !rightLeads || handSwing < HandSwingThreshold)
                throw new InvalidOperationException($"Walk did not alternate steps and swing the hand " +
                    $"(left {leftStep:F3} m, right {rightStep:F3} m, hand {handSwing:F3} m)");
            if (stanceFrames < 100)
                throw new InvalidOperationException("Walk did not spend enough time in ground contact");

            walker.SetPlanarSpeed(0f);
            for (int frame = 0; frame < 30; frame++)
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            for (int frame = 0; frame < 45; frame++)
            {
                await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
                CheckPlanted(ReadFeet(walkRig, leftFoot, rightFoot), walkRest, "Idle after walking");
            }

            GD.Print($"PASS original humanoid NPC skin, idle, independent walk, and stop " +
                $"({leftStep:F3}/{rightStep:F3} m steps, {stanceFrames} planted samples)");
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PushError($"Original humanoid NPC smoke failed: {error}");
            GetTree().Quit(1);
        }
    }

    private static void VerifyBodyBinding(HumanoidNpc npc, Skeleton3D skeleton)
    {
        var body = npc.GetNode<MeshInstance3D>("Body");
        if (body.Mesh == null || body.Skin == null || body.Skin.GetBindCount() == 0 ||
            body.GetNodeOrNull<Skeleton3D>(body.Skeleton) != skeleton)
            throw new InvalidOperationException($"{npc.Name}'s body is missing its skinned skeleton binding");

        for (int surface = 0; surface < body.Mesh.GetSurfaceCount(); surface++)
        {
            using var arrays = body.Mesh.SurfaceGetArrays(surface);
            if (arrays[(int)Mesh.ArrayType.Bones].AsInt32Array().Length != 0 &&
                arrays[(int)Mesh.ArrayType.Weights].AsFloat32Array().Length != 0)
                return;
        }

        throw new InvalidOperationException($"{npc.Name}'s body has no weighted surface");
    }

    private static int RequireBone(Skeleton3D skeleton, string name)
    {
        int index = skeleton.FindBone(name);
        if (index < 0)
            throw new InvalidOperationException($"Humanoid skeleton is missing bone {name}");
        return index;
    }

    private static Feet ReadFeet(Skeleton3D rig, int left, int right) =>
        new(rig.GetBoneGlobalPose(left).Origin, rig.GetBoneGlobalPose(right).Origin);

    private static float PlanarDistance(Vector3 a, Vector3 b) =>
        new Vector2(a.X - b.X, a.Z - b.Z).Length();

    private static void CheckPlanted(Feet pose, Feet rest, string status)
    {
        if (PlanarDistance(pose.Left, rest.Left) > PlantedTolerance ||
            PlanarDistance(pose.Right, rest.Right) > PlantedTolerance)
            throw new InvalidOperationException($"{status} did not keep both feet planted");
    }

    private static int CheckStance(Vector3 previous, Vector3 current, float ground)
    {
        const float heightTolerance = 0.0001f;
        if (MathF.Abs(previous.Y - ground) > heightTolerance ||
            MathF.Abs(current.Y - ground) > heightTolerance)
            return 0;
        float slide = PlanarDistance(previous, current);
        if (slide > 0.003f)
            throw new InvalidOperationException($"The stance foot slid {slide:F4} m along the ground at steady speed");
        return 1;
    }
}
