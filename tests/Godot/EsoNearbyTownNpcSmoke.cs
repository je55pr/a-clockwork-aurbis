using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;

namespace EsoTest;

/// <summary>Checks the normal nearby NPC renderer at 60 fixed frames per second.</summary>
public partial class EsoNearbyTownNpcSmoke : Node3D
{
    private const float Ground = 2.25f;
    private readonly record struct Slot(Transform3D Transform, Color Color);
    private sealed record Batch(MultiMesh Mesh, int VisibleBefore, int PromotedSlots, Slot[]? Before);

    public override async void _Ready()
    {
        try
        {
            await Run();
            GetTree().Quit(0);
        }
        catch (Exception error)
        {
            GD.PushError($"Nearby ESO town NPC smoke failed: {error}");
            GetTree().Quit(1);
        }
    }

    private async Task Run()
    {
        string install = System.Environment.GetEnvironmentVariable("ESO_ROOT") ?? @"C:\ESO\The Elder Scrolls Online";
        string manifest = System.Environment.GetEnvironmentVariable("ESO_MNF") ?? Path.Combine(install, "depot", "eso.mnf");
        using var archive = new EsoArchive(manifest);
        using var decoder = OodleDecoder.FromEnvironment(ProjectSettings.GlobalizePath("res://.research/ooz.dll"))
            ?? throw new FileNotFoundException("Local ESO compression decoder unavailable");
        using var profiles = JsonDocument.Parse("""{"male":{"gender":"Male"},"female":{"gender":"Female"}}""");
        var male = profiles.RootElement.GetProperty("male");
        var ids = Enumerable.Range(0, 4000).Select(seed => $"test:nearby:{seed}")
            .Where(id => EsoHumanoidWardrobe.Choose(id, male) == 0 &&
                (PopulationSpawnPlanner.StableHash(id + ":hair-model") / 127) % 4 == 3)
            .Take(2).ToArray();
        if (ids.Length != 2)
            throw new InvalidOperationException("Could not choose two matching town-clothes fixtures");

        const string distantWoman = "test:nearby:woman";
        var start = new Vector3(3f, Ground, -4f);
        var placements = new[]
        {
            new PopulationSpawnPlanner.Placement(ids[0], "Near citizen", "Altmer", "Test", start, 0.35f, false),
            new PopulationSpawnPlanner.Placement(ids[1], "Far citizen", "Dunmer", "Test", new Vector3(50f, Ground, 40f), 1.25f, false),
            new PopulationSpawnPlanner.Placement(distantWoman, "Far woman", "Breton", "Test", new Vector3(-55f, Ground, 36f), 0.85f, false)
        };
        var people = new Dictionary<string, JsonElement>
        {
            [ids[0]] = male, [ids[1]] = male, [distantWoman] = profiles.RootElement.GetProperty("female")
        };
        var updates = new List<(string Id, Vector3 Position)>();
        int groundSamples = 0;
        var model = new EsoHumanoidVisualLayer { Position = new Vector3(7f, 0f, -3f) };
        model.Setup(archive, decoder, placements, people);
        model.ConfigureNearbyMotion((_, _) =>
        {
            groundSamples++;
            return Ground;
        }, (id, position) => updates.Add((id, position)));

        var remoteEye = new Vector3(-90f, 4f, -90f);
        var camera = new Camera3D { Position = remoteEye, Current = true };
        AddChild(camera);
        AddChild(model);
        await WaitUntil(() => model.HasOriginalBodies, "Static body setup did not complete");
        if (model.OriginalBodyCount != placements.Length || updates.Count != 0 || model.AnimatedNpcId != null)
            throw new InvalidOperationException("Distant residents should begin in the static mesh batches");

        bool canReadSlots = DisplayServer.GetName() != "headless";
        var batches = new Dictionary<string, Batch>();
        int originalOutfitParts = 0;
        foreach (var batch in model.GetChildren().OfType<MultiMeshInstance3D>())
        {
            string name = batch.Name.ToString();
            if (name.EndsWith("_Style13444", StringComparison.Ordinal))
            {
                VerifySourceMaterial(batch.MaterialOverride, !name.StartsWith("ESO_Hands_", StringComparison.Ordinal));
                originalOutfitParts++;
            }
            var mesh = batch.Multimesh;
            int visible = VisibleCount(mesh);
            var slots = canReadSlots ? ReadSlots(mesh, visible) : null;
            // Both male fixtures share each variant-zero batch. The headless
            // dummy renderer stores counts but supplies no slot transforms.
            int promoted = slots?.Count(slot => BelongsTo(slot, start)) ??
                (name.Contains("_Variant0", StringComparison.Ordinal) ? visible / 2 : 0);
            batches.Add(name, new Batch(mesh, visible, promoted, slots));
        }
        if (originalOutfitParts != 7)
            throw new InvalidOperationException("The supported civilian outfit must use all seven original material assignments");
        int actorSlots = batches.Values.Sum(batch => batch.PromotedSlots);
        if (actorSlots != 17)
            throw new InvalidOperationException($"Expected 9 body/head/hair and 8 face slots for the near resident, got {actorSlots}");

        camera.GlobalPosition = model.ToGlobal(start + new Vector3(0f, 1.6f, -3f));
        await WaitUntil(() => model.AnimatedNpcId == ids[0], "Nearby resident did not become animated");
        var actor = model.GetNode<Node3D>("AnimatedTownNpc");
        var body = actor.GetNode<Skeleton3D>("TownOutfit");
        var head = actor.GetNode<Skeleton3D>("HeadAndHair");
        VerifySkins(body, 7);
        VerifySkins(head, 2);
        foreach (var part in body.GetChildren().OfType<MeshInstance3D>())
            VerifySourceMaterial(part.MaterialOverride, !part.Name.ToString().StartsWith("Hands_", StringComparison.Ordinal));
        VerifyBatches(batches, start);

        int headIndex = head.FindBone("H");
        var idleStart = head.GetBoneGlobalPose(headIndex);
        bool idleMoved = false;
        for (int frame = 0; frame < 30; frame++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            idleMoved |= !head.GetBoneGlobalPose(headIndex).IsEqualApprox(idleStart);
            if (!actor.Position.IsEqualApprox(start))
                throw new InvalidOperationException("Idle motion translated the resident before the walk");
            CheckHover(updates, ids[0], actor.Position);
        }
        if (!idleMoved)
            throw new InvalidOperationException("The resident had no idle head motion");

        int left = body.FindBone("leg_5_L"), right = body.FindBone("leg_5_R");
        float travelled = 0f, strideMin = 0f, strideMax = 0f;
        for (int frame = 0; frame < 155; frame++)
        {
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
            travelled = MathF.Max(travelled, start.DistanceTo(actor.Position));
            if (!Mathf.IsEqualApprox(actor.Position.Y, Ground))
                throw new InvalidOperationException("The walking resident left the supplied ground height");
            CheckHover(updates, ids[0], actor.Position);
            if (travelled < 0.15f) continue;
            float stride = body.GetBoneGlobalPose(left).Origin.Z - body.GetBoneGlobalPose(right).Origin.Z;
            strideMin = MathF.Min(strideMin, stride);
            strideMax = MathF.Max(strideMax, stride);
        }
        if (groundSamples < 20 || travelled < 0.75f || strideMin > -0.10f || strideMax < 0.10f)
            throw new InvalidOperationException($"Walk did not alternate foot poses and follow the ground ({travelled:F3} m, stride {strideMin:F3} to {strideMax:F3} m)");
        VerifyBatches(batches, start);

        camera.GlobalPosition = remoteEye;
        await WaitUntil(() => model.AnimatedNpcId == null, "Distant resident did not return to static rendering");
        await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        if (model.GetNodeOrNull<Node3D>("AnimatedTownNpc") != null)
            throw new InvalidOperationException("The demoted resident kept its independent rig visible");
        CheckHover(updates, ids[0], start);
        if (updates.Any(update => update.Id != ids[0]))
            throw new InvalidOperationException("The moving resident changed another resident's hover position");
        VerifyBatches(batches, null);
        string checks = canReadSlots ? "counts, transforms and colours" : "counts";
        GD.Print($"PASS nearby ESO town NPC: skinned idle and {travelled:F2} m of level walk, " +
            $"hover follows, and all {actorSlots} static part/face slots restore ({checks})");
    }

    private async Task WaitUntil(Func<bool> ready, string error)
    {
        ulong timeout = Time.GetTicksMsec() + 30_000;
        while (!ready())
        {
            if (Time.GetTicksMsec() >= timeout) throw new InvalidOperationException(error);
            await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
    }

    private static void VerifySourceMaterial(Material material, bool shouldDye)
    {
        if (material is not ShaderMaterial shader ||
            new[] { "original_diffuse", "original_normal", "original_specular", "original_tint_mask" }
                .Any(channel => shader.GetShaderParameter(channel).AsGodotObject() is not Texture2D))
            throw new InvalidOperationException("Diplomat clothing lost its source textures");
        if (shader.GetShaderParameter("use_source_palette").AsBool() != shouldDye)
            throw new InvalidOperationException("The original costume palette must apply to the six dyed garments");
        if (shouldDye && !shader.GetShaderParameter("source_primary_tint").AsColor().IsEqualApprox(new Color("#455773")))
            throw new InvalidOperationException("Diplomat primary dye changed from its source assignment");
    }

    private static void VerifySkins(Skeleton3D rig, int expectedParts)
    {
        var parts = rig.GetChildren().OfType<MeshInstance3D>().ToArray();
        if (parts.Length != expectedParts || parts.Any(part => part.Skin == null ||
                part.Skin.GetBindCount() == 0 || part.GetNodeOrNull<Skeleton3D>(part.Skeleton) != rig))
            throw new InvalidOperationException($"{rig.Name} does not contain its {expectedParts} skinned parts");
    }

    private static void CheckHover(List<(string Id, Vector3 Position)> updates, string id, Vector3 actorPosition)
    {
        if (updates.Count == 0 || updates[^1].Id != id || !updates[^1].Position.IsEqualApprox(actorPosition))
            throw new InvalidOperationException("Hover callback did not follow the resident's current position");
    }

    private static int VisibleCount(MultiMesh mesh) =>
        mesh.VisibleInstanceCount < 0 ? mesh.InstanceCount : mesh.VisibleInstanceCount;

    private static Slot[] ReadSlots(MultiMesh mesh, int count) => Enumerable.Range(0, count)
        .Select(i => new Slot(mesh.GetInstanceTransform(i), mesh.GetInstanceColor(i))).ToArray();

    private static bool BelongsTo(Slot slot, Vector3 actorPosition) =>
        new Vector2(slot.Transform.Origin.X - actorPosition.X, slot.Transform.Origin.Z - actorPosition.Z).Length() < 0.25f;

    private static void VerifyBatches(Dictionary<string, Batch> batches, Vector3? promoted)
    {
        foreach (var (name, batch) in batches)
        {
            int actualCount = VisibleCount(batch.Mesh);
            int expectedCount = batch.VisibleBefore - (promoted.HasValue ? batch.PromotedSlots : 0);
            if (expectedCount != actualCount)
                throw new InvalidOperationException($"{name} has {actualCount}/{expectedCount} expected visible slots");
            if (batch.Before == null) continue;
            var expected = batch.Before.Where(slot => !promoted.HasValue || !BelongsTo(slot, promoted.Value)).ToList();
            foreach (var slot in ReadSlots(batch.Mesh, actualCount))
            {
                int match = expected.FindIndex(candidate => candidate.Transform.IsEqualApprox(slot.Transform) &&
                    candidate.Color.IsEqualApprox(slot.Color));
                if (match < 0)
                    throw new InvalidOperationException($"{name} changed a visible slot's transform or colour");
                expected.RemoveAt(match);
            }
        }
    }
}
