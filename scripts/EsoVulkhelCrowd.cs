using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>Continuously animates the preview residents on their original weighted meshes.</summary>
internal sealed partial class EsoVulkhelCrowd : Node3D
{
    internal enum Routine { Watch, Trade, Offer, Talk, Read, Write, Smith, Craft, Carry, Fish, Wait, Walk }
    internal sealed record NativeClip(Routine Routine, string Id, string Name);
    internal const int SampleRate = 30;
    internal static readonly NativeClip[] Clips =
    {
        new(Routine.Watch, "0000077B", "IdleGuard"),
        new(Routine.Trade, "000E2573", "Merchant02_Idle"),
        new(Routine.Offer, "000F468A", "Merchant02_Gesture002"),
        new(Routine.Talk, "000203E3", "Gesture003"),
        new(Routine.Read, "000DD5C9", "readletter_LookUp"),
        new(Routine.Write, "002DC429", "Fidget_WriteFlavor_TonedDown"),
        new(Routine.Smith, "000083A7", "HammerLoop"),
        new(Routine.Craft, "000408B3", "WorkingLeather01"),
        new(Routine.Carry, "0000072D", "CarryOnShoulderLoop"),
        new(Routine.Fish, "0001F733", "FishingReel"),
        new(Routine.Wait, "00000762", "StandFiddle"),
        new(Routine.Walk, EsoHumanoidWalkRetarget.AnimationId, "GEN_Walk")
    };

    internal sealed record Part(uint Source, int Slot, int Style, Material Material);
    internal sealed record Geometry(EsoSourceRig Rig, ArrayMesh Mesh);
    internal sealed record HeldSource(uint Id, string Name, uint Diffuse);
    internal static readonly HeldSource[] HeldSources =
    {
        new(0x00003A8D, "BRE_INC_Book_Open001", 0x00003B3A),
        new(0x00003906, "BRE_EXC_HammerSmll001", 0x00080AED),
        new(0x0000384C, "BRE_CON_CrateSmall001", 0x000814B1),
        new(0x00004ADA, "GEN_EXC_FishingRod001", 0x00004AF7)
    };
    internal sealed record HeldMesh(ArrayMesh Mesh, Material Material);
    internal sealed record Route(Vector3 Center, float Side, float[] Heights);
    internal sealed record Resident(string Id, int Variant, Transform3D Transform, float Facing, string Role,
        Routine Routine, IReadOnlyList<Part> Parts, Route? Route);

    // GR2 geometry is already in character bind space. A shared palette of world-space
    // deltas lets adjacent parts use exactly the same motion even if their embedded
    // rigs have different local rests. Preserve every source weight and influence index.
    private readonly record struct Driver(string Primary, string? Secondary = null, float Blend = 0f, bool Grounded = false);
    private sealed record SkinMesh(ArrayMesh Mesh, Skin Skin, string Name);
    private sealed record Holding(MeshInstance3D Mesh, Vector3 LeftRest, Vector3 RightRest,
        float LeftWeight, Vector3 Offset, Basis Orientation, bool RotateWithHand);
    private sealed record Actor(Resident Resident, Node3D Root, Skeleton3D Skeleton, float Phase, float Speed, Holding? Held);
    private sealed record BoundDriver(int Primary, int Secondary, float Blend, bool Grounded, Vector3 Pivot);
    private readonly List<Actor> _actors = new();
    private readonly Dictionary<Routine, EsoHumanoidWalkRetarget.Clip> _clips;
    private readonly List<BoundDriver> _drivers = new();
    private readonly Dictionary<uint, SkinMesh> _meshes = new();
    private readonly Dictionary<uint, HeldMesh> _heldMeshes;
    private readonly Dictionary<uint, Geometry> _sources;
    private readonly Action<string, Vector3>? _onMoved;
    private readonly int _rootDriver;
    private readonly int _leftHand, _rightHand;
    private double _elapsed;
    private long _lastFrame = -1;
    public int ResidentCount => _actors.Count;

    internal EsoVulkhelCrowd(Dictionary<Routine, EsoHumanoidWalkRetarget.Clip> clips,
        Dictionary<uint, Geometry> sources, Dictionary<uint, HeldMesh> heldMeshes, Action<string, Vector3>? onMoved)
    {
        Name = "AnimatedVulkhelResidents";
        _clips = clips;
        _sources = sources;
        _heldMeshes = heldMeshes;
        _onMoved = onMoved;
        var reference = clips[Routine.Walk];
        _rootDriver = reference.FindDriver("mshCtrl_body");
        var indices = new Dictionary<Driver, int>();
        foreach (var (id, source) in sources)
        {
            var skin = new Skin();
            foreach (var name in source.Rig.BindingNames)
            {
                Driver driver = MapBone(name, source.Rig);
                if (!indices.TryGetValue(driver, out int index))
                {
                    index = _drivers.Count;
                    indices.Add(driver, index);
                    int primary = reference.FindDriver(driver.Primary);
                    int secondary = driver.Secondary == null ? -1 : reference.FindDriver(driver.Secondary);
                    var pivot = reference.DriverRestOrigin(primary);
                    if (secondary >= 0) pivot = pivot.Lerp(reference.DriverRestOrigin(secondary), driver.Blend);
                    var bound = new BoundDriver(primary, secondary, driver.Blend, driver.Grounded, pivot);
                    _drivers.Add(bound);
                }
                skin.AddBind(index, Transform3D.Identity);
            }
            _meshes.Add(id, new SkinMesh(source.Mesh, skin, source.Rig.MeshName));
        }
        _leftHand = indices[new Driver("mshBn_hand_L")];
        _rightHand = indices[new Driver("mshBn_hand_R")];
    }

    internal void AddResident(Resident resident)
    {
        var root = new Node3D { Name = $"Resident{_actors.Count + 1:D2}", Transform = resident.Transform };
        root.SetMeta("resident_id", resident.Id);
        root.SetMeta("body_variant", resident.Variant);
        root.SetMeta("role", resident.Role);
        root.SetMeta("native_clip", Clips.First(clip => clip.Routine == resident.Routine).Name);
        var skeleton = new Skeleton3D { Name = "SourceMotion" };
        for (int i = 0; i < _drivers.Count; i++) skeleton.AddBone($"Motion{i}");
        root.AddChild(skeleton);
        foreach (var part in resident.Parts)
        {
            var source = _meshes[part.Source];
            var instance = new MeshInstance3D
            {
                Name = source.Name,
                Mesh = source.Mesh,
                Skin = source.Skin,
                Skeleton = new NodePath(".."),
                MaterialOverride = part.Material,
                ExtraCullMargin = 0.7f
            };
            instance.SetMeta("wardrobe_slot", part.Slot);
            instance.SetMeta("outfit", part.Style);
            instance.SetMeta("source_mesh", (long)part.Source);
            skeleton.AddChild(instance);
        }
        int phaseSeed = PopulationSpawnPlanner.StableHash(resident.Id + ":animation") >> 8;
        var actor = new Actor(resident, root, skeleton, phaseSeed % 997 / 997f, 0.91f + phaseSeed % 19 * 0.01f,
            AddHeldItem(resident, root));
        AddChild(root);
        _actors.Add(actor);
        ApplyPose(actor, 0f);
    }

    internal (Geometry Geometry, Material Material)[] PlayerArmParts()
    {
        var outfit = _actors.FirstOrDefault(actor =>
            actor.Resident.Parts.Any(part => part.Slot == 5 && part.Source == 0xFDCE1))?.Resident.Parts;
        return outfit?.Where(part => part.Slot is 4 or 5 or 10).OrderBy(part => part.Slot)
            .Select(part => (_sources[part.Source], part.Material)).ToArray() ?? [];
    }

    internal EsoHumanoidWalkRetarget.Clip WalkClip => _clips[Routine.Walk];
    internal EsoCrystalCast? CrystalCast { get; init; }
    internal IReadOnlyList<EsoFirstPersonWeapons.Preview> PlayerWeapons { get; init; } = Array.Empty<EsoFirstPersonWeapons.Preview>();

    private Holding? AddHeldItem(Resident resident, Node3D root)
    {
        var (id, size, left, offset, angles, follow) = resident.Routine switch
        {
            Routine.Read => (0x00003A8Du, 0.55f, 0.5f, new Vector3(0,0.012f,0.045f), new Vector3(0.40f,0,0), false),
            Routine.Write => (0x00003A8Du, 0.47f, 0.72f, new Vector3(0,0.025f,0.018f), new Vector3(0.22f,0,0), false),
            Routine.Smith => (0x00003906u, 0.48f, 0f, new Vector3(0.008f,0.008f,0.015f), new Vector3(-0.9f,0,0), true),
            Routine.Carry => (0x0000384Cu, 0.5f, 0.45f, new Vector3(0,0.045f,-0.005f), Vector3.Zero, false),
            Routine.Fish => (0x00004ADAu, 0.69f, 0f, new Vector3(0,0.012f,0.061f), new Vector3(-0.26f,Mathf.Pi,0), false),
            _ => (0u, 0f, 0f, Vector3.Zero, Vector3.Zero, false)
        };
        if (!_heldMeshes.TryGetValue(id, out var prop)) return null;
        var rig = _sources[resident.Parts.First(part => part.Slot == 10).Source].Rig;
        Vector3 Palm(string side) => rig.Bones.First(bone => bone.Name == "arm_6_" + side)
            .InverseWorld.AffineInverse().Origin + new Vector3(0,-0.018f,0.022f);
        var item = new MeshInstance3D { Name = "HeldItem", Mesh = prop.Mesh, MaterialOverride = prop.Material };
        root.AddChild(item);
        return new Holding(item, Palm("L"), Palm("R"), left, offset, Basis.FromEuler(angles).Scaled(Vector3.One * size), follow);
    }

    public override void _Process(double delta)
    {
        _elapsed += delta;
        long frame = (long)(_elapsed * SampleRate);
        if (frame == _lastFrame) return;
        _lastFrame = frame;
        float time = (float)_elapsed;
        foreach (var actor in _actors) ApplyPose(actor, time);
    }

    private void ApplyPose(Actor actor, float elapsed)
    {
        var resident = actor.Resident;
        var clip = _clips[resident.Routine];
        float clock = Mathf.PosMod(elapsed * actor.Speed + actor.Phase * clip.Duration, clip.Duration);
        var sample = clip.Sample(clock);
        var first = clip.Sample(0f).First;
        bool walking = resident.Route != null;
        // Some original gestures end in a different pose. Fade the end of a
        // gesture back to its first frame to keep the loop continuous.
        float wrap = walking ? 0f : Mathf.SmoothStep(clip.Duration - 0.28f, clip.Duration, clock);
        Vector3 drift = sample.First.Deltas[_rootDriver].Origin.Lerp(sample.Second.Deltas[_rootDriver].Origin, sample.Weight)
            - first.Deltas[_rootDriver].Origin;
        drift.Y = 0f;
        float breath = 0.004f * Mathf.Sin(elapsed * 1.85f + actor.Phase * Mathf.Tau);

        Transform3D At(int index)
        {
            var motion = sample.First.Deltas[index].InterpolateWith(sample.Second.Deltas[index], sample.Weight);
            if (wrap > 0f) motion = motion.InterpolateWith(first.Deltas[index], wrap);
            motion.Origin -= drift * (1f - wrap);
            return motion;
        }

        for (int i = 0; i < _drivers.Count; i++)
        {
            var driver = _drivers[i];
            var motion = Transform3D.Identity;
            if (walking || !driver.Grounded)
            {
                motion = At(driver.Primary);
                if (driver.Secondary >= 0) motion = motion.InterpolateWith(At(driver.Secondary), driver.Blend);
                float strength = walking ? 0.78f : 0.84f;
                var rotation = Quaternion.Identity.Slerp(motion.Basis.GetRotationQuaternion(), strength);
                var centered = driver.Pivot.Lerp(motion * driver.Pivot, strength) - rotation * driver.Pivot;
                motion = new Transform3D(new Basis(rotation), centered);
                if (!walking) motion.Origin.Y += breath;
            }
            actor.Skeleton.SetBonePosePosition(i, motion.Origin);
            actor.Skeleton.SetBonePoseRotation(i, motion.Basis.GetRotationQuaternion());
        }
        if (actor.Held is { } held)
        {
            var left = actor.Skeleton.GetBonePose(_leftHand);
            var right = actor.Skeleton.GetBonePose(_rightHand);
            var grip = (right * held.RightRest).Lerp(left * held.LeftRest, held.LeftWeight);
            var orientation = held.RotateWithHand ? right.Basis * held.Orientation : held.Orientation;
            held.Mesh.Transform = new Transform3D(orientation, grip + held.Offset);
        }
        if (resident.Route is { } route)
        {
            float angle = Mathf.PosMod((elapsed * actor.Speed * 1.25f + actor.Phase * 2f) / 1.7f, Mathf.Tau);
            var offset = new Vector3(-route.Side * Mathf.Cos(angle), 0f, Mathf.Sin(angle)) * 1.7f;
            var point = route.Center + offset.Rotated(Vector3.Up, resident.Facing);
            float sampleIndex = angle * (route.Heights.Length - 1) / Mathf.Tau;
            int at = Math.Min((int)sampleIndex, route.Heights.Length - 2);
            point.Y = Mathf.Lerp(route.Heights[at], route.Heights[at + 1], sampleIndex - at);
            actor.Root.Position = point;
            actor.Root.Rotation = new Vector3(0f, resident.Facing + route.Side * angle, 0f);
            _onMoved?.Invoke(resident.Id, point);
        }
    }

    private static Driver MapBone(string name, EsoSourceRig rig)
    {
        if (name.StartsWith("H_", StringComparison.Ordinal) || name.StartsWith("A_H", StringComparison.Ordinal) ||
            name is "H" or "Helmet" or "N_2") return new Driver("mshBn_head");
        if (name is "N" or "N_0" or "A_N") return new Driver("mshBn_neck");
        if (name.StartsWith("T_", StringComparison.Ordinal) && name.Length == 3)
        {
            int ring = name[2] - '0';
            if (ring is >= 1 and <= 7)
            {
                return ring switch
                {
                    1 => new Driver("mshBn_spine02", "mshBn_neck", 0.67f),
                    2 => new Driver("mshBn_spine02", "mshBn_neck", 0.30f),
                    _ => new Driver("mshBn_spine01", "mshBn_spine02", (7 - ring) / 4f)
                };
            }
        }
        if (name is "T_PELVIS" or "defBn_pelvis") return new Driver("mshBn_pelvis", Grounded: true);
        if (name is "defBn_spine01") return new Driver("mshBn_spine01");
        if (name is "defBn_spine02" || name.StartsWith("Pec_", StringComparison.Ordinal)) return new Driver("mshBn_spine02");
        if (name.EndsWith("_L", StringComparison.Ordinal) || name.EndsWith("_R", StringComparison.Ordinal))
        {
            string side = name[^2..];
            string prefix = name[..^2];
            string? limb = prefix switch
            {
                "arm_0" or "arm_0_armor" or "armor" or "defBn_clavicle" => "clavicle",
                "arm_1" or "defBn_upperArm" => "upperArm",
                "arm_2" => "upperArmTwst",
                "arm_3" => "forearm",
                "arm_4" => "forearmTwst",
                "arm_5" or "arm_6" or "HandProportions" => "hand",
                "leg_1" or "defBn_thigh" => "thigh",
                "leg_3" => "shin",
                "leg_4" or "leg_5" => "foot",
                "leg_6" => "toe",
                _ => null
            };
            if (prefix == "leg_2") return new Driver("mshBn_thigh" + side, "mshBn_shin" + side, 0.58f, Grounded: true);
            if (limb != null) return new Driver("mshBn_" + limb + side,
                Grounded: prefix.StartsWith("leg_", StringComparison.Ordinal) || prefix == "defBn_thigh");
            if (prefix.StartsWith("fng_", StringComparison.Ordinal)) return new Driver("mshBn_hand" + side);
        }
        if (name is "CustomizationSkeleton" or "defCtrl_body") return new Driver("mshCtrl_body", Grounded: true);
        var bone = rig.Bones.FirstOrDefault(bone => bone.Name == name) ??
            throw new InvalidDataException($"Unknown world-delta skin binding {rig.MeshName}:{name}");
        return bone is { Parent: >= 0 } ? MapBone(rig.Bones[bone.Parent].Name, rig) : new Driver("mshCtrl_body", Grounded: true);
    }

    internal static Routine Activity(string role, int variant)
    {
        return role.ToLowerInvariant() switch
        {
            "guard" or "soldier" or "mercenary" or "recruit" => Routine.Watch,
            "merchant" or "provisioner" or "reagent supplier" or "clothier" or "storekeeper" =>
                variant % 2 == 0 ? Routine.Trade : Routine.Offer,
            "librarian" or "archivist" or "scholar" or "adult apprentice" => Routine.Read,
            "copyist" or "clerk" or "harbour clerk" or "market clerk" or "assessor" or "steward" or "quartermaster" => Routine.Write,
            "blacksmith" or "forge worker" or "armourer" or "weaponsmith" => Routine.Smith,
            "leatherworker" or "sailmaker" or "shipwright" or "cooper" or "enchanter" or "herbalist" => Routine.Craft,
            "porter" or "warehouse hand" or "dockworker" or "deckhand" or "teamster" => Routine.Carry,
            "fisher" => Routine.Fish,
            "envoy" or "recruiter" or "guild instructor" or "foreman" or "boatswain" or "healer" or "visitor" or "training" => Routine.Talk,
            _ => Routine.Wait
        };
    }
}
