using System;
using System.Collections.Generic;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>Camera-space arms for the Vulkhel locomotion, strike, and casting previews.</summary>
public partial class FirstPersonArms : Node
{
    private const float AttackDuration = 0.64f;
    private static readonly Basis FaceCameraForward = new(Vector3.Up, Mathf.Pi);
    private static readonly Transform3D CrystalModelToView = new(FaceCameraForward, new Vector3(0f, -2.035f, -0.37f));
    private static readonly Transform3D WeaponModelToView = new(FaceCameraForward, new Vector3(0f, -2.035f, -0.48f));

    private readonly record struct Pose(Vector3 Wrist, Vector3 Direction, float Roll)
    {
        internal Pose Blend(Pose other, float weight) =>
            new(Wrist.Lerp(other.Wrist, weight), Direction.Lerp(other.Direction, weight).Normalized(),
                Mathf.Lerp(Roll, other.Roll, weight));
    }

    private sealed record Arm(Vector3 BindWrist, Vector3 BindPalm, Vector3 BindDirection, int WalkBone, Vector3 WalkRest,
        Vector3 WalkCenter, Pose Rest);
    private sealed record Joint(int Index, int Arm, int NativeDriver, int NativeParent, float ShoulderOffset,
        Vector3 Pivot, Vector3 Axis, float Curl);
    private sealed record Weapon(EsoFirstPersonWeapons.Preview Preview, MeshInstance3D? Mesh, int Driver, int Arm,
        Transform3D GripRest, Transform3D MeshFromGrip);

    private readonly Arm[] _arms = new Arm[2];
    private readonly Dictionary<string, Joint> _joints = new();
    private readonly Dictionary<int, Weapon> _weapons = new();
    private CharacterBody3D _player = null!;
    private Camera3D _camera = null!;
    private Vector3 _cameraRest;
    private Skeleton3D _skeleton = null!;
    private EsoHumanoidWalkRetarget.Clip _walk = null!;
    private EsoCrystalCast? _crystal;
    private MeshInstance3D? _charge;
    private Weapon? _activeWeapon;
    private bool _showWeapons = true;
    private float _nativeTime = float.PositiveInfinity;
    private float _walkSpeed, _clock, _stride, _movement, _attackTime = AttackDuration;
    public bool HasArms { get; private set; }
    public bool IsAttacking => _attackTime < AttackDuration;
    public bool CanCast => HasArms && _crystal != null;
    public bool IsCasting => _activeWeapon == null && _crystal != null && _nativeTime < _crystal.Motion.Duration;
    public int ActiveWeapon => _activeWeapon?.Preview.Definition.Key ?? 0;
    internal string WeaponControls => string.Join(" | ", _weapons.Values.Select(weapon =>
        $"{weapon.Preview.Definition.Key} {weapon.Preview.Definition.Name}"));
    private EsoFirstPersonMotion? ActiveMotion => _activeWeapon?.Preview.Motion ?? (IsCasting ? _crystal?.Motion : null);

    public override void _Ready()
    {
        _player = (CharacterBody3D)GetParent();
        _camera = _player.GetNode<Camera3D>("Head/Camera3D");
        _cameraRest = _camera.Position;
        _walkSpeed = (float)_player.Get("walk_speed");
        SetProcess(false);
    }

    internal void Equip(EsoVulkhelCrowd crowd)
    {
        if (HasArms || !IsInsideTree()) return;
        var parts = crowd.PlayerArmParts();
        if (parts.Length != 3)
        {
            GD.PushWarning("First-person arms preview could not find the paired sleeve and hand assets.");
            return;
        }

        try
        {
            var (upper, sleeves, hands) = (parts[0], parts[1], parts[2]);
            _walk = crowd.WalkClip;
            _crystal = crowd.CrystalCast;
            static Vector3 Rest(EsoSourceRig rig, string name) => rig.Bones.First(bone => bone.Name == name)
                .InverseWorld.AffineInverse().Origin;
            for (int index = 0; index < _arms.Length; index++)
            {
                string side = index == 0 ? "_L" : "_R";
                float sign = index == 0 ? -1f : 1f;
                var wrist = Rest(hands.Geometry.Rig, "arm_5" + side);
                var palm = Rest(hands.Geometry.Rig, "arm_6" + side) + new Vector3(sign * 0.012f, -0.018f, 0.006f);
                var forearm = Rest(sleeves.Geometry.Rig, "arm_4" + side);
                var direction = FaceCameraForward * (wrist - forearm).Normalized();
                int walkBone = _walk.FindDriver("mshBn_hand" + side);
                var walkRest = _walk.DriverRestOrigin(walkBone);
                var center = Vector3.Zero;
                for (int sample = 0; sample < 32; sample++)
                    center += WalkWrist(sample * _walk.Duration / 32f, walkBone, walkRest) / 32f;
                _arms[index] = new Arm(wrist, palm, direction, walkBone, walkRest, center,
                    new Pose(new Vector3(0.38f * sign, -0.48f - 0.015f * index, -0.71f),
                        new Vector3(-0.18f * sign, 0.36f - 0.06f * index, -0.91f).Normalized(), 0.14f * sign));
            }

            // The foreground camera uses its own depth buffer so nearby scenery cannot slice the wrists.
            var layer = new CanvasLayer { Layer = 0 };
            var container = new SubViewportContainer { Stretch = true, MouseFilter = Control.MouseFilterEnum.Ignore };
            container.SetAnchorsAndOffsetsPreset(Control.LayoutPreset.FullRect);
            var viewport = new SubViewport
            {
                OwnWorld3D = true, TransparentBg = true, GuiDisableInput = true,
                RenderTargetUpdateMode = SubViewport.UpdateMode.Always
            };
            viewport.AddChild(new Camera3D { Fov = _camera.Fov, Near = 0.04f, Far = 4f, Current = true });
            viewport.AddChild(new WorldEnvironment
            {
                Environment = new Godot.Environment
                {
                    AmbientLightSource = Godot.Environment.AmbientSource.Color,
                    AmbientLightColor = new Color(0.94f, 0.97f, 1f), AmbientLightEnergy = 0.66f
                }
            });
            viewport.AddChild(new DirectionalLight3D
            {
                RotationDegrees = new Vector3(-48f, -24f, 0f), LightEnergy = 1.08f
            });
            _skeleton = new Skeleton3D { Name = "ViewmodelRig" };
            var bindings = parts.SelectMany(part => part.Geometry.Rig.BindingNames).Distinct().ToArray();
            Dictionary<string, int>? castDrivers = null;
            if (_crystal != null || crowd.PlayerWeapons.Count != 0)
            {
                try { castDrivers = bindings.ToDictionary(binding => binding, binding => EsoFirstPersonMotion.FindArmDriver(_walk, binding)); }
                catch (Exception error)
                {
                    _crystal = null;
                    GD.PushWarning($"First-person combat retarget unavailable: {error.Message}");
                }
            }
            foreach (string binding in bindings)
            {
                int arm = binding.EndsWith("_L", StringComparison.Ordinal) ? 0 : 1;
                int index = _skeleton.AddBone(binding);
                var rest = Transform3D.Identity;
                float curl = 0f;
                bool finger = binding.StartsWith("fng_", StringComparison.Ordinal);
                if (finger)
                {
                    rest = hands.Geometry.Rig.Bones.First(bone => bone.Name == binding).InverseWorld.AffineInverse();
                    if (binding[4] is >= '1' and <= '4')
                        curl = (0.14f + (binding[4] - '0') * 0.075f) * (arm == 0 ? -1f : 1f);
                }
                int driver = castDrivers?[binding] ?? -1;
                int parent = finger ? castDrivers?["arm_5" + binding[^2..]] ?? -1 : -1;
                // Upper sleeves are open at the shoulder. Keep their near ends below the
                // frame of the Godot camera while retaining the source motion at the elbow.
                float shoulderOffset = binding[..^2] switch
                {
                    "arm_0" => 0.42f,
                    "arm_1" => 0.34f,
                    "arm_2" => 0.12f,
                    _ => 0f
                };
                _joints.Add(binding, new Joint(index, arm, driver, parent, shoulderOffset, rest.Origin,
                    rest.Basis.Y.Normalized(), curl));
            }
            AddArmMesh("UpperSleeves", upper.Geometry, upper.Material);
            AddArmMesh("Forearms", sleeves.Geometry, sleeves.Material);
            AddArmMesh("Hands", hands.Geometry, hands.Material);
            viewport.AddChild(_skeleton);
            _charge = _crystal?.CreateShard("GatheredCrystal");
            if (_charge != null)
            {
                _charge.Visible = false;
                viewport.AddChild(_charge);
            }
            if (castDrivers != null)
                foreach (var preview in crowd.PlayerWeapons)
                {
                    var source = preview.Definition;
                    var gripBasis = Basis.FromEuler(source.Rotation).Scaled(Vector3.One * source.Scale);
                    var meshFromGrip = new Transform3D(gripBasis, -(gripBasis * source.MeshGrip));
                    int driver = _walk.FindDriver(source.GripBone);
                    int weaponArm = source.GripBone.EndsWith("_L", StringComparison.Ordinal) ? 0 : 1;
                    MeshInstance3D? mesh = null;
                    if (preview.Mesh != null)
                    {
                        mesh = new MeshInstance3D
                        {
                            Name = "Preview" + source.Name, Mesh = preview.Mesh, MaterialOverride = preview.Material,
                            Visible = false
                        };
                        viewport.AddChild(mesh);
                    }
                    _weapons.Add(source.Key, new Weapon(preview, mesh, driver, weaponArm, _walk.DriverRest(driver), meshFromGrip));
                }
            container.AddChild(viewport);
            layer.AddChild(container);
            AddChild(layer);
            HasArms = true;
            ApplyPose();
            SetProcess(true);
            GD.Print("FIRST PERSON ARMS: idle, GEN_Walk wrist motion, and unarmed strike ready.");
            if (CanCast) GD.Print("FIRST PERSON CAST: Crystal Fragments preview using native 1P_SOR_CastConjure01.");
            if (_weapons.Count != 0) GD.Print($"FIRST PERSON WEAPONS: {WeaponControls}.");
        }
        catch (Exception error)
        {
            GD.PushWarning($"First-person arms preview unavailable: {error.Message}");
        }
    }

    private void AddArmMesh(string name, EsoVulkhelCrowd.Geometry source, Material material)
    {
        // The source weights and shared bindings keep the sleeve and hand seams aligned.
        var skin = new Skin();
        foreach (string binding in source.Rig.BindingNames)
            skin.AddBind(_joints[binding].Index, Transform3D.Identity);
        _skeleton.AddChild(new MeshInstance3D
        {
            Name = name, Mesh = source.Mesh, Skin = skin, Skeleton = new NodePath(".."),
            MaterialOverride = material, ExtraCullMargin = 2f
        });
    }

    public bool TryAttack()
    {
        if (!HasArms || IsAttacking || ActiveMotion != null) return false;
        _attackTime = 0f;
        return true;
    }

    public bool TryCast()
    {
        if (!CanCast || IsAttacking || ActiveMotion != null) return false;
        _nativeTime = 0f;
        return true;
    }

    public bool TryWeaponAnimation(int key)
    {
        if (IsAttacking || ActiveMotion != null || !_weapons.TryGetValue(key, out var weapon)) return false;
        _activeWeapon = weapon;
        _nativeTime = 0f;
        return true;
    }

    public void TogglePreviewWeapons()
    {
        _showWeapons = !_showWeapons;
    }

    public override void _Process(double delta)
    {
        float step = (float)delta;
        _clock = Mathf.PosMod(_clock + step, Mathf.Tau / 1.75f);
        var velocity = _player.GetRealVelocity();
        float speed = _player.IsOnFloor() ? new Vector2(velocity.X, velocity.Z).Length() / _walkSpeed : 0f;
        _movement = Mathf.Lerp(_movement, Mathf.Clamp(speed, 0f, 1.5f), 1f - Mathf.Exp(-11f * step));
        _stride = Mathf.PosMod(_stride + step * speed, _walk.Duration);
        _attackTime = Mathf.Min(_attackTime + step, AttackDuration);
        if (ActiveMotion is { } motion)
        {
            float previous = _nativeTime;
            _nativeTime = Mathf.Min(_nativeTime + step, motion.Duration);
            if (_activeWeapon == null && previous < EsoCrystalCast.ReleaseAt && _nativeTime >= EsoCrystalCast.ReleaseAt)
                _crystal?.LaunchShard(_camera, GetTree().CurrentScene ?? _player.GetParent());
            if (_activeWeapon is { } weapon && _nativeTime >= motion.Duration)
            {
                if (weapon.Mesh != null) weapon.Mesh.Visible = false;
                _activeWeapon = null;
                _nativeTime = float.PositiveInfinity;
            }
        }
        if (_charge != null)
        {
            _charge.Visible = IsCasting && _nativeTime is > 0.45f and < EsoCrystalCast.ReleaseAt;
            if (_charge.Visible)
                _charge.Transform = EsoCrystalCast.ShardPose(
                    Mathf.Lerp(0.06f, 0.49f, Mathf.SmoothStep(0.45f, 1.37f, _nativeTime)),
                    (_nativeTime - EsoCrystalCast.ReleaseAt) * 1.6f);
        }
        ApplyPose();
    }

    private Vector3 WalkWrist(float time, int bone, Vector3 rest)
    {
        var (first, second, weight) = _walk.Sample(time);
        return (first.Deltas[bone] * rest).Lerp(second.Deltas[bone] * rest, weight);
    }

    private void ApplyPose()
    {
        var native = ActiveMotion?.Sample(_nativeTime);
        var modelToView = _activeWeapon == null ? CrystalModelToView : WeaponModelToView;
        if (_activeWeapon is { Mesh: { } mesh } weapon && native is { } weaponPose)
        {
            mesh.Visible = _showWeapons && weaponPose.Blend >= 0.80f;
            var grip = weaponPose.Delta(weapon.Driver) * weapon.GripRest;
            // Keep the authored weapon rotation while seating the display prop in the actual preview hand.
            var hand = _arms[weapon.Arm];
            grip.Origin = weaponPose.Delta(hand.WalkBone) * hand.BindPalm;
            mesh.Transform = modelToView * grip * weapon.MeshFromGrip;
        }
        float phase = _stride / _walk.Duration * Mathf.Tau;
        _camera.Position = _cameraRest + new Vector3(Mathf.Sin(phase) * 0.008f,
            -Mathf.Cos(phase * 2f) * 0.010f, 0f) * _movement;
        for (int i = 0; i < _arms.Length; i++)
        {
            var arm = _arms[i];
            var swing = FaceCameraForward * (WalkWrist(_stride, arm.WalkBone, arm.WalkRest) - arm.WalkCenter);
            var pose = arm.Rest with
            {
                Wrist = arm.Rest.Wrist + new Vector3(0f, Mathf.Sin(_clock * 1.75f + i * 0.5f) * 0.005f, 0f) +
                    swing * new Vector3(0.32f, 0.36f, 0.34f) * _movement
            };
            if (i == 1 && IsAttacking) pose = Strike(pose, _attackTime);
            var turn = new Basis(new Quaternion(arm.BindDirection, pose.Direction));
            var basis = new Basis(pose.Direction, pose.Roll) * turn * FaceCameraForward;
            var armPose = new Transform3D(basis, pose.Wrist - basis * arm.BindWrist);
            float relax = i == 1 && IsAttacking
                ? 1f - Mathf.SmoothStep(0.08f, 0.23f, _attackTime) * (1f - Mathf.SmoothStep(0.40f, AttackDuration, _attackTime))
                : 1f;
            float grip = _activeWeapon?.Preview.Definition.GripWeight(i, _nativeTime) ?? 0f;
            foreach (var joint in _joints.Values)
            {
                if (joint.Arm != i) continue;
                var finalPose = armPose;
                if (joint.Curl != 0f)
                {
                    var curl = new Basis(joint.Axis, joint.Curl * relax);
                    finalPose *= new Transform3D(curl, joint.Pivot - curl * joint.Pivot);
                }
                if (native is { } sample)
                {
                    var motion = sample.Delta(joint.NativeDriver);
                    // These customization fingers have one control each, so rotate about their
                    // own knuckle while leaving its position attached to the native palm.
                    if (joint.NativeParent >= 0)
                    {
                        var palm = sample.Delta(joint.NativeParent);
                        if (grip > 0f && joint.Curl != 0f)
                        {
                            float curl = Mathf.Sign(joint.Curl) * (0.79f + Mathf.Abs(joint.Curl) * 0.68f);
                            var closed = palm.Basis * new Basis(joint.Axis, curl);
                            motion.Basis = motion.Basis.Slerp(closed, grip);
                        }
                        motion.Origin = palm * joint.Pivot - motion.Basis * joint.Pivot;
                    }
                    var projected = modelToView * motion;
                    projected.Origin.Y -= joint.ShoulderOffset;
                    finalPose = finalPose.InterpolateWith(projected, sample.Blend);
                }
                _skeleton.SetBonePoseRotation(joint.Index, finalPose.Basis.GetRotationQuaternion());
                _skeleton.SetBonePosePosition(joint.Index, finalPose.Origin);
            }
        }
    }

    private static Pose Strike(Pose rest, float t)
    {
        var windup = new Pose(new Vector3(0.55f, -0.28f, -0.52f), new Vector3(-0.20f, 0.47f, -0.86f).Normalized(), -0.45f);
        var contact = new Pose(new Vector3(0.08f, -0.17f, -1.02f), new Vector3(-0.27f, 0.40f, -0.88f).Normalized(), -0.94f);
        var follow = new Pose(new Vector3(-0.25f, -0.31f, -0.81f), new Vector3(-0.64f, 0.42f, -0.68f).Normalized(), -1.12f);
        if (t < 0.16f) return rest.Blend(windup, Mathf.SmoothStep(0f, 0.16f, t));
        if (t < 0.29f) return windup.Blend(contact, Mathf.SmoothStep(0.16f, 0.29f, t));
        if (t < 0.40f) return contact.Blend(follow, Mathf.SmoothStep(0.29f, 0.40f, t));
        return follow.Blend(rest, Mathf.SmoothStep(0.40f, AttackDuration, t));
    }
}
