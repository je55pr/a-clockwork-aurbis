using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Godot;

namespace EsoTest;

/// <summary>
/// Retargets existing native poses to compatible customization controls.
/// Native motion is transferred in the shared bind-world coordinate system.
/// The skin weights, inverse binds, and customization hierarchy are retained.
/// </summary>
internal sealed class EsoHumanoidWalkRetarget
{
    internal const string SkeletonId = "000020A2";
    internal const string AnimationId = "0004C319";
    internal const string IdleId = "0011990D";
    internal const int FrameRate = 60;

    internal sealed record Driver(string Name, int Parent, Transform3D InverseRest);
    internal sealed record Frame(float Time, Transform3D[] Deltas);
    private readonly record struct Binding(int Driver, int SecondDriver = -1, float Weight = 0f);

    internal sealed class Clip
    {
        private readonly Driver[] _drivers;
        private readonly IReadOnlyDictionary<string, int> _indices;
        private readonly Frame[] _frames;
        private readonly int _frameRate;
        internal float Duration { get; }

        internal Clip(Driver[] drivers, IReadOnlyDictionary<string, int> indices, Frame[] frames, float duration, int frameRate)
        {
            _drivers = drivers;
            _indices = indices;
            _frames = frames;
            _frameRate = frameRate;
            Duration = duration;
        }

        internal EsoHumanoidWalkRetarget Bind(Skeleton3D target) =>
            new(target, BuildBindings(target, _drivers, _indices), this);

        internal EsoHumanoidWalkRetarget BindSkirt(Skeleton3D target) =>
            new(target, BuildBindings(target, _drivers, _indices, skirt: true), this);

        internal (Frame First, Frame Second, float Weight) Sample(float seconds, bool loop = true)
        {
            float time = loop ? Mathf.PosMod(seconds, Duration) : Mathf.Clamp(seconds, 0f, Duration);
            int at = Math.Clamp((int)(time * _frameRate), 0, _frames.Length - 2);
            Frame first = _frames[at], second = _frames[at + 1];
            return (first, second, Mathf.Clamp((time - first.Time) / (second.Time - first.Time), 0f, 1f));
        }

        internal int FindDriver(string name) => _indices.TryGetValue(name, out int index) ? index
            : throw new InvalidDataException($"Missing native ESO animation joint {name}");

        internal Vector3 DriverRestOrigin(int index) => _drivers[index].InverseRest.AffineInverse().Origin;
        internal Transform3D DriverRest(int index) => _drivers[index].InverseRest.AffineInverse();

        internal bool HasSameDrivers(Clip other)
        {
            for (int i = 0; i < _drivers.Length; i++)
                if (_drivers[i] != other._drivers[i]) return false;
            return true;
        }
    }

    private readonly Skeleton3D _target;
    private readonly Transform3D[] _restWorld;
    private readonly Transform3D[] _posedWorld;
    private readonly Binding[] _bindings;
    private readonly Clip _clip;
    internal float Duration => _clip.Duration;

    private EsoHumanoidWalkRetarget(Skeleton3D target, Binding[] bindings, Clip clip)
    {
        _target = target;
        _bindings = bindings;
        _clip = clip;
        _restWorld = new Transform3D[target.GetBoneCount()];
        _posedWorld = new Transform3D[_restWorld.Length];
        for (int i = 0; i < _restWorld.Length; i++)
            _restWorld[i] = target.GetBoneGlobalRest(i);
    }

    internal static EsoHumanoidWalkRetarget Load(Skeleton3D target, string rigPath, string posePath) =>
        LoadClip(rigPath, posePath, AnimationId).Bind(target);

    internal static Clip LoadClip(string rigPath, string posePath, string animationId)
    {
        string nameExpected = animationId switch
        {
            AnimationId => "GEN_Walk",
            IdleId => "1H_Idle",
            _ => throw new ArgumentException("Unsupported native humanoid clip", nameof(animationId))
        };
        return LoadNativeClip(rigPath, posePath, animationId, nameExpected, FrameRate);
    }

    internal static Clip LoadNativeClip(string rigPath, string posePath, string animationId, string nameExpected,
        int frameRate, float minimumDuration = 0.5f)
    {
        using var rig = ReadDocument(rigPath);
        var skeletons = rig.RootElement.GetProperty("RigSkeletons");
        if (skeletons.GetArrayLength() != 1 || skeletons[0].GetProperty("Name").GetString() != "GrannyRootBone")
            throw new InvalidDataException("Expected the native ESO animation skeleton");

        var sourceBones = skeletons[0].GetProperty("Bones");
        if (sourceBones.GetArrayLength() != 202)
            throw new InvalidDataException("Native ESO animation skeleton has an unexpected bone count");
        var drivers = new Driver[sourceBones.GetArrayLength()];
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < drivers.Length; i++)
        {
            var bone = sourceBones[i];
            string name = bone.GetProperty("Name").GetString() ?? "";
            int parent = bone.GetProperty("Parent").GetInt32();
            if (name.Length == 0 || parent < -1 || parent >= i || !indices.TryAdd(name, i))
                throw new InvalidDataException("Invalid native animation hierarchy");
            drivers[i] = new Driver(name, parent, EsoSourceRig.ReadMatrix(bone.GetProperty("InverseWorld")));
        }

        using var pose = ReadDocument(posePath);
        var root = pose.RootElement;
        if (root.GetProperty("SkeletonId").GetString() != SkeletonId ||
            root.GetProperty("SkeletonName").GetString() != "GrannyRootBone" ||
            root.GetProperty("AnimationId").GetString() != animationId ||
            root.GetProperty("AnimationName").GetString() != nameExpected ||
            root.GetProperty("FrameRate").GetInt32() != frameRate)
            throw new InvalidDataException($"The pose cache does not contain native {nameExpected} samples");
        var poseBones = root.GetProperty("Bones");
        if (poseBones.GetArrayLength() != drivers.Length)
            throw new InvalidDataException("Native walk skeleton is incomplete");
        for (int i = 0; i < drivers.Length; i++)
            if (poseBones[i].GetProperty("Name").GetString() != drivers[i].Name ||
                poseBones[i].GetProperty("Parent").GetInt32() != drivers[i].Parent)
                throw new InvalidDataException("Native walk skeleton differs from the bind skeleton");

        float duration = root.GetProperty("DurationSeconds").GetSingle();
        var frameData = root.GetProperty("Frames");
        if (!float.IsFinite(duration) || duration < minimumDuration || duration > 12f ||
            frameData.GetArrayLength() < Math.Max(2, (int)(frameRate * minimumDuration) + 1) ||
            frameData.GetArrayLength() > 12 * frameRate + 2)
            throw new InvalidDataException("Native humanoid clip timing is invalid");
        var frames = ReadFrames(frameData, drivers, duration);
        return new Clip(drivers, indices, frames, duration, frameRate);
    }

    private static JsonDocument ReadDocument(string path)
    {
        if (new FileInfo(path).Length is < 100 or > 28_000_000)
            throw new InvalidDataException("Unexpected native walk cache size");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static Frame[] ReadFrames(JsonElement frameData, Driver[] drivers, float duration)
    {
        var frames = new Frame[frameData.GetArrayLength()];
        var poses = new Transform3D[drivers.Length];
        float last = -1f;
        int frameIndex = 0;
        foreach (var frame in frameData.EnumerateArray())
        {
            float time = frame.GetProperty("Time").GetSingle();
            var locals = frame.GetProperty("Bones");
            var positions = frame.GetProperty("WorldPositions");
            if (!float.IsFinite(time) || time < 0f || time <= last || time > duration + 0.0001f ||
                locals.GetArrayLength() != drivers.Length || positions.GetArrayLength() != drivers.Length)
                throw new InvalidDataException("Invalid native walk frame");
            var deltas = new Transform3D[drivers.Length];
            for (int i = 0; i < drivers.Length; i++)
            {
                var local = ReadLocal(locals[i]);
                var driver = drivers[i];
                poses[i] = driver.Parent < 0 ? local : poses[driver.Parent] * local;
                if (poses[i].Origin.DistanceTo(ReadPosition(positions[i])) > 0.003f)
                    throw new InvalidDataException($"Godot and Granny disagree on the position of {driver.Name}");
                var delta = poses[i] * driver.InverseRest;
                deltas[i] = new Transform3D(delta.Basis.Orthonormalized(), delta.Origin);
            }
            frames[frameIndex++] = new Frame(time, deltas);
            last = time;
        }
        if (Mathf.Abs(frames[0].Time) > 0.0002f || Mathf.Abs(last - duration) > 0.0002f)
            throw new InvalidDataException("Native walk does not cover a complete cycle");
        return frames;
    }

    private static Transform3D ReadLocal(JsonElement element)
    {
        var orientation = element.GetProperty("Orientation");
        var shear = element.GetProperty("ScaleShear");
        if (orientation.GetArrayLength() != 4 || shear.GetArrayLength() != 9)
            throw new InvalidDataException("Unexpected native joint transform");
        var rotation = new Quaternion(orientation[0].GetSingle(), orientation[1].GetSingle(),
            orientation[2].GetSingle(), orientation[3].GetSingle());
        if (!rotation.IsFinite() || !rotation.IsNormalized())
            throw new InvalidDataException("Invalid native joint rotation");
        for (int i = 0; i < 9; i++)
        {
            float value = shear[i].GetSingle();
            if (!float.IsFinite(value) || Mathf.Abs(value - (i % 4 == 0 ? 1f : 0f)) > 0.0005f)
                throw new InvalidDataException("Native walk contains unsupported shear");
        }
        return new Transform3D(new Basis(rotation), ReadPosition(element.GetProperty("Position")));
    }

    private static Vector3 ReadPosition(JsonElement position)
    {
        if (position.GetArrayLength() != 3)
            throw new InvalidDataException("Unexpected native joint position");
        var value = new Vector3(position[0].GetSingle(), position[1].GetSingle(), position[2].GetSingle());
        if (!value.IsFinite())
            throw new InvalidDataException("Invalid native joint position");
        return value;
    }

    private static Binding[] BuildBindings(Skeleton3D target, Driver[] drivers,
        IReadOnlyDictionary<string, int> indices, bool skirt = false)
    {
        var map = new Binding[target.GetBoneCount()];
        Array.Fill(map, new Binding(-1));
        int Target(string name)
        {
            int index = target.FindBone(name);
            return index >= 0 || skirt ? index : throw new InvalidDataException($"Missing customization joint {name}");
        }
        int Source(string name) => indices.TryGetValue(name, out int index)
            ? index : throw new InvalidDataException($"Missing animation joint {name}");
        void Map(string bone, string driver)
        {
            int index = Target(bone);
            if (index >= 0)
                map[index] = new Binding(Source(driver));
        }
        void BlendTorso(string bone, string lower, string upper)
        {
            int targetIndex = Target(bone);
            if (targetIndex < 0) return;
            int lowerIndex = Source(lower);
            int upperIndex = Source(upper);
            float start = drivers[lowerIndex].InverseRest.AffineInverse().Origin.Y;
            float end = drivers[upperIndex].InverseRest.AffineInverse().Origin.Y;
            if (end <= start)
                throw new InvalidDataException("Unexpected native torso rest heights");
            float y = target.GetBoneGlobalRest(targetIndex).Origin.Y;
            map[targetIndex] = new Binding(lowerIndex, upperIndex, Mathf.Clamp((y - start) / (end - start), 0f, 1f));
        }

        Map("defCtrl_body", "mshCtrl_body");
        Map("defBn_pelvis", "mshBn_pelvis");
        Map("defBn_spine01", "mshBn_spine01");
        Map("defBn_spine02", "mshBn_spine02");
        Map("T_PELVIS", "mshBn_pelvis");
        foreach (string bone in new[] { "T_7", "T_6", "T_5", "T_4", "T_3" })
            BlendTorso(bone, "mshBn_spine01", "mshBn_spine02");
        foreach (string bone in new[] { "T_2", "T_1" })
            BlendTorso(bone, "mshBn_spine02", "mshBn_neck");
        Map("N_0", "mshBn_neck");
        Map("N", "mshBn_neck");
        Map("H", "mshBn_head");
        foreach (string side in new[] { "_L", "_R" })
        {
            void Limb(string bone, string driver) => Map(bone + side, "mshBn_" + driver + side);
            Limb("defBn_clavicle", "clavicle");
            Limb("defBn_upperArm", "upperArm");
            Limb("defBn_thigh", "thigh");
            Map("Pec" + side, "mshBn_spine02");
            Limb("arm_0", "clavicle");
            Limb("arm_1", "upperArm");
            Limb("arm_2", "upperArmTwst");
            Limb("arm_3", "upperArm");
            Limb("arm_4", "forearmTwst");
            Limb("arm_5", "hand");
            Limb("HandProportions", "hand");
            Limb("leg_1", "thigh");
            Limb("leg_2", "thigh");
            Limb("leg_3", "shin");
            Limb("leg_4", "foot");
            Limb("leg_5", "foot");
            Limb("leg_6", "toe");
            if (skirt)
            {
                int upperCloth = target.FindBone("leg_2" + side);
                int lowerCloth = target.FindBone("leg_3" + side);
                if (upperCloth < 0 || lowerCloth < 0)
                    throw new InvalidDataException($"Missing robe deformation joints on side {side}");
                int robe = Source("mshBn_robe" + side);
                // Retain the measured thigh and shin motion while giving the
                // full-length skirt part of its native robe-control travel.
                map[upperCloth] = new Binding(Source("mshBn_thigh" + side), robe, 0.20f);
                map[lowerCloth] = new Binding(Source("mshBn_shin" + side), robe, 0.20f);
            }
        }
        return map;
    }

    internal void Apply(float seconds) => ApplySample(_clip.Sample(seconds), default, 0f);

    internal void BlendWith(EsoHumanoidWalkRetarget other, float seconds, float otherSeconds, float weight)
    {
        if (weight <= 0f) { Apply(seconds); return; }
        if (weight >= 1f) { other.Apply(otherSeconds); return; }
        ApplySample(_clip.Sample(seconds), other._clip.Sample(otherSeconds), weight);
    }

    private void ApplySample((Frame First, Frame Second, float Weight) sample,
        (Frame First, Frame Second, float Weight) other, float weight)
    {
        Transform3D Delta(int driver)
        {
            var value = sample.First.Deltas[driver].InterpolateWith(sample.Second.Deltas[driver], sample.Weight);
            if (weight > 0f)
                value = value.InterpolateWith(other.First.Deltas[driver]
                    .InterpolateWith(other.Second.Deltas[driver], other.Weight), weight);
            return value;
        }

        // The deformation rings are siblings in the customization rig. Each
        // driven ring gets its own global transform before conversion back to
        // Godot's local bone pose. Unmapped details keep their authored rest.
        for (int i = 0; i < _bindings.Length; i++)
        {
            int parent = _target.GetBoneParent(i);
            Transform3D parentWorld = parent < 0 ? Transform3D.Identity : _posedWorld[parent];
            Binding binding = _bindings[i];
            var local = _target.GetBoneRest(i);
            if (binding.Driver >= 0)
            {
                Transform3D delta = Delta(binding.Driver);
                if (binding.SecondDriver >= 0)
                    delta = delta.InterpolateWith(Delta(binding.SecondDriver), binding.Weight);
                local = parentWorld.AffineInverse() * delta * _restWorld[i];
            }
            _target.SetBonePose(i, local);
            _posedWorld[i] = parentWorld * _target.GetBonePose(i);
        }
    }
}
