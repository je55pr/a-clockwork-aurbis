using Godot;

namespace EsoTest;

/// <summary>
/// Original humanoid with an in-place walk on level ground. The caller owns movement
/// and facing (+Z) and supplies the character's ground speed.
/// </summary>
public partial class HumanoidNpc : Node3D
{
    private const float AnkleHeight = 0.115f;
    private const float LegLength = 0.44f;
    private const float RestHipHeight = AnkleHeight + 2f * LegLength;
    private const float StanceFraction = 0.60f;
    public const float MaxWalkSpeed = 2f;

    private static ArrayMesh? _sharedBody;
    private Skeleton3D _skeleton = null!;
    private int _hips, _spine, _chest, _neck, _head;
    private Arm _leftArm, _rightArm;
    private Leg _leftLeg, _rightLeg;
    private float _targetSpeed, _speed, _stridePhase, _breathingPhase;

    private readonly record struct Arm(int Upper, int Lower, int Hand);
    private readonly record struct Leg(int Upper, int Lower, int Foot);

    public Color AccentColor { get; init; } = new("#377a8c");

    public void SetPlanarSpeed(float metersPerSecond)
    {
        _targetSpeed = float.IsFinite(metersPerSecond)
            ? Mathf.Clamp(metersPerSecond, 0f, MaxWalkSpeed)
            : 0f;
    }

    public override void _Ready()
    {
        _skeleton = new Skeleton3D { Name = "Skeleton" };
        AddChild(_skeleton);
        _hips = AddBone("Hips", -1, new Vector3(0f, RestHipHeight, 0f));
        _spine = AddBone("Spine", _hips, new Vector3(0f, 0.14f, 0f));
        _chest = AddBone("Chest", _spine, new Vector3(0f, 0.24f, 0f));
        _neck = AddBone("Neck", _chest, new Vector3(0f, 0.16f, 0f));
        _head = AddBone("Head", _neck, new Vector3(0f, 0.105f, 0f));
        _leftArm = BuildArm("Left", 1f);
        _rightArm = BuildArm("Right", -1f);
        _leftLeg = BuildLeg("Left", 1f);
        _rightLeg = BuildLeg("Right", -1f);
        _skeleton.ResetBonePoses();

        var body = new MeshInstance3D
        {
            Name = "Body",
            Mesh = _sharedBody ??= BuildBody(),
            Skin = _skeleton.CreateSkinFromRestTransforms(),
            Skeleton = new NodePath("../Skeleton"),
            // The rest mesh AABB excludes extremities at full stride.
            ExtraCullMargin = 0.45f
        };
        body.SetSurfaceOverrideMaterial(1, new StandardMaterial3D
        {
            AlbedoColor = AccentColor, Metallic = 0.25f, Roughness = 0.48f
        });
        AddChild(body);
        UpdatePose(0f);
    }

    public override void _Process(double delta)
    {
        if (IsVisibleInTree())
            UpdatePose((float)delta);
    }

    private Arm BuildArm(string side, float sign)
    {
        int upper = AddBone(side + "UpperArm", _chest, new Vector3(sign * 0.257f, 0.08f, 0f));
        int lower = AddBone(side + "LowerArm", upper, new Vector3(sign * 0.027f, -0.28f, 0f));
        int hand = AddBone(side + "Hand", lower, new Vector3(0f, -0.24f, 0f));
        return new Arm(upper, lower, hand);
    }

    private Leg BuildLeg(string side, float sign)
    {
        int upper = AddBone(side + "UpperLeg", _hips, new Vector3(sign * 0.128f, 0f, 0f));
        int lower = AddBone(side + "LowerLeg", upper, Vector3.Down * LegLength);
        int foot = AddBone(side + "Foot", lower, Vector3.Down * LegLength);
        return new Leg(upper, lower, foot);
    }

    private int AddBone(string name, int parent, Vector3 offset)
    {
        int bone = _skeleton.GetBoneCount();
        _skeleton.AddBone(name);
        if (parent >= 0)
            _skeleton.SetBoneParent(bone, parent);
        _skeleton.SetBoneRest(bone, new Transform3D(Basis.Identity, offset));
        return bone;
    }

    private void UpdatePose(float delta)
    {
        _speed = Mathf.MoveToward(_speed, _targetSpeed, 5f * delta);
        _breathingPhase = (_breathingPhase + delta * 0.32f) % 1f;
        float walk = Mathf.SmoothStep(0f, 1.35f, _speed);
        float cadence = 0.72f + 0.32f * _speed;
        if (_speed > 0f)
            _stridePhase = (_stridePhase + cadence * delta) % 1f;

        // At a steady speed the stance ankle travels back as fast as the actor
        // moves forward. The swing ankle arcs back to the front of the stride.
        float halfTravel = _speed * StanceFraction / (2f * cadence);
        float lift = 0.11f * walk;
        Vector2 leftFoot = FootTarget(_stridePhase, halfTravel, lift);
        Vector2 rightFoot = FootTarget((_stridePhase + 0.5f) % 1f, halfTravel, lift);
        float swing = Mathf.Cos(Mathf.Tau * _stridePhase) * walk;
        float breath = Mathf.Sin(Mathf.Tau * _breathingPhase);
        float reach = 2f * LegLength - 0.008f;
        // Reserve reach for the small swing overshoot before lift-off and landing.
        float travelLimit = 1.04f * halfTravel;
        float hipLimit = AnkleHeight + Mathf.Sqrt(reach * reach - travelLimit * travelLimit);
        float hipHeight = Mathf.Min(hipLimit, RestHipHeight - 0.018f - 0.021f * walk +
            0.006f * (1f - walk) * breath + 0.011f * walk * Mathf.Cos(2f * Mathf.Tau * _stridePhase));
        _skeleton.SetBonePosePosition(_hips, new Vector3(0f, hipHeight, 0f));
        PoseLeg(_leftLeg, leftFoot - new Vector2(hipHeight, 0f));
        PoseLeg(_rightLeg, rightFoot - new Vector2(hipHeight, 0f));

        _skeleton.SetBonePoseRotation(_spine, Quaternion.FromEuler(new Vector3(0.085f * walk, 0f, 0f)));
        _skeleton.SetBonePoseRotation(_chest, Quaternion.FromEuler(new Vector3(
            -0.01f * breath, 0.10f * swing, 0.02f * swing)));
        _skeleton.SetBonePoseRotation(_head, Quaternion.FromEuler(new Vector3(
            -0.07f * walk, -0.05f * swing, 0f)));
        PoseArm(_leftArm, 1f, swing);
        PoseArm(_rightArm, -1f, -swing);
    }

    private static Vector2 FootTarget(float phase, float halfTravel, float lift)
    {
        // Vector components are height (Y) and forward displacement (Z).
        if (phase < StanceFraction)
            return new Vector2(AnkleHeight, Mathf.Lerp(halfTravel, -halfTravel, phase / StanceFraction));

        float swing = (phase - StanceFraction) / (1f - StanceFraction);
        float arc = Mathf.Sin(Mathf.Pi * swing);
        // Match the stance velocity at both ends of the swing. This avoids a
        // brief slide where the sole is nearly touching the ground.
        float stride = 2f * halfTravel;
        float edgeVelocity = -stride * (1f - StanceFraction) / StanceFraction;
        float tangentBlend = swing * (1f - swing) * (1f - 2f * swing);
        float forward = Mathf.Lerp(-halfTravel, halfTravel, Mathf.SmoothStep(0f, 1f, swing))
            + edgeVelocity * tangentBlend;
        return new Vector2(AnkleHeight + lift * arc * arc,
            forward);
    }

    private void PoseLeg(Leg leg, Vector2 ankle)
    {
        // Solve the equal-length thigh and shin in the sagittal plane, with
        // the knee pointing forward. Counter-rotate the ankle to keep the sole level.
        Vector2 direction = ankle.Normalized();
        float halfDistance = ankle.Length() * 0.5f;
        float bend = Mathf.Sqrt(Mathf.Max(0f, LegLength * LegLength - halfDistance * halfDistance));
        Vector2 knee = ankle * 0.5f + new Vector2(direction.Y, -direction.X) * bend;
        Vector2 shin = ankle - knee;
        float thighPitch = Mathf.Atan2(-knee.Y, -knee.X);
        float shinPitch = Mathf.Atan2(-shin.Y, -shin.X);
        _skeleton.SetBonePoseRotation(leg.Upper, new Quaternion(Vector3.Right, thighPitch));
        _skeleton.SetBonePoseRotation(leg.Lower, new Quaternion(Vector3.Right, shinPitch - thighPitch));
        _skeleton.SetBonePoseRotation(leg.Foot, new Quaternion(Vector3.Right, -shinPitch));
    }

    private void PoseArm(Arm arm, float side, float swing)
    {
        _skeleton.SetBonePoseRotation(arm.Upper,
            Quaternion.FromEuler(new Vector3(0.05f + 0.42f * swing, 0f, 0.08f * side)));
        _skeleton.SetBonePoseRotation(arm.Lower,
            new Quaternion(Vector3.Right, -0.21f + 0.14f * swing));
    }

    private ArrayMesh BuildBody()
    {
        using var baseSurface = new SurfaceTool();
        using var accents = new SurfaceTool();
        baseSurface.Begin(Mesh.PrimitiveType.Triangles);
        accents.Begin(Mesh.PrimitiveType.Triangles);
        baseSurface.SetMaterial(new StandardMaterial3D
        {
            VertexColorUseAsAlbedo = true, Metallic = 0.15f, Roughness = 0.63f
        });

        var casing = new Color("#a7adb0");
        var joints = new Color("#354049");
        var visor = new Color("#16292f");
        var eyes = new Color("#7ee5d9");

        Box(baseSurface, _hips, new(0.35f, 0.19f, 0.22f), new(0f, 0.018f, 0f), casing);
        Box(baseSurface, _spine, new(0.29f, 0.22f, 0.20f), new(0f, 0.07f, 0f), joints);
        Box(baseSurface, _chest, new(0.45f, 0.25f, 0.26f), Vector3.Zero, casing);
        Box(accents, _chest, new(0.37f, 0.15f, 0.055f), new(0f, 0.018f, 0.14f), Colors.White);
        Box(baseSurface, _chest, new(0.23f, 0.043f, 0.055f), new(0f, -0.078f, 0.138f), joints);
        Ball(baseSurface, _neck, 0.066f, new(0f, 0.045f, 0f), joints);
        Box(baseSurface, _head, new(0.244f, 0.224f, 0.22f), new(0f, 0.055f, 0f), casing);
        Box(accents, _head, new(0.257f, 0.056f, 0.227f), new(0f, 0.146f, 0f), Colors.White);
        Box(baseSurface, _head, new(0.206f, 0.077f, 0.043f), new(0f, 0.083f, 0.111f), visor);
        foreach (float side in new[] { 1f, -1f })
            Box(baseSurface, _head, new(0.042f, 0.019f, 0.012f), new(side * 0.053f, 0.09f, 0.137f), eyes);

        foreach (Arm arm in new[] { _leftArm, _rightArm })
        {
            Ball(baseSurface, arm.Upper, 0.092f, Vector3.Zero, joints);
            Box(accents, arm.Upper, new(0.158f, 0.104f, 0.178f), new(0f, -0.04f, 0f), Colors.White);
            Box(baseSurface, arm.Upper, new(0.113f, 0.19f, 0.123f), new(0f, -0.15f, 0f), casing);
            Ball(baseSurface, arm.Lower, 0.062f, Vector3.Zero, joints);
            Box(baseSurface, arm.Lower, new(0.112f, 0.187f, 0.141f), new(0f, -0.127f, 0f), casing);
            Box(baseSurface, arm.Hand, new(0.095f, 0.115f, 0.092f), new(0f, -0.044f, 0.004f), joints);
        }

        foreach (Leg leg in new[] { _leftLeg, _rightLeg })
        {
            Ball(baseSurface, leg.Upper, 0.091f, Vector3.Zero, joints);
            Box(baseSurface, leg.Upper, new(0.164f, 0.355f, 0.173f), new(0f, -0.217f, 0f), casing);
            Ball(baseSurface, leg.Lower, 0.075f, Vector3.Zero, joints);
            Box(accents, leg.Lower, new(0.111f, 0.115f, 0.042f), new(0f, -0.026f, 0.069f), Colors.White);
            Box(baseSurface, leg.Lower, new(0.135f, 0.295f, 0.154f), new(0f, -0.221f, 0f), casing);
            Ball(baseSurface, leg.Foot, 0.065f, Vector3.Zero, joints);
            Box(baseSurface, leg.Foot, new(0.165f, 0.12f, 0.293f), new(0f, -0.055f, 0.057f), joints);
            Box(baseSurface, leg.Foot, new(0.14f, 0.06f, 0.178f), new(0f, -0.001f, 0.079f), casing);
        }

        var mesh = baseSurface.Commit();
        accents.Commit(mesh);
        return mesh;
    }

    private void Box(SurfaceTool surface, int bone, Vector3 size, Vector3 center, Color color)
    {
        using var mesh = new BoxMesh { Size = size };
        AddPiece(surface, mesh, bone, center, color);
    }

    private void Ball(SurfaceTool surface, int bone, float radius, Vector3 center, Color color)
    {
        using var mesh = new SphereMesh { Radius = radius, Height = 2f * radius, RadialSegments = 10, Rings = 5 };
        AddPiece(surface, mesh, bone, center, color);
    }

    private void AddPiece(SurfaceTool surface, PrimitiveMesh mesh, int bone, Vector3 center, Color color)
    {
        var rest = _skeleton.GetBoneGlobalRest(bone);
        using var arrays = mesh.GetMeshArrays();
        var vertices = arrays[(int)Mesh.ArrayType.Vertex].AsVector3Array();
        var normals = arrays[(int)Mesh.ArrayType.Normal].AsVector3Array();
        var indices = arrays[(int)Mesh.ArrayType.Index].AsInt32Array();
        // The fixture has rigid plates and joint covers, each weighted to its owner.
        surface.SetBones([bone, 0, 0, 0]);
        surface.SetWeights([1f, 0f, 0f, 0f]);
        surface.SetColor(color);
        foreach (int index in indices)
        {
            surface.SetNormal(rest.Basis * normals[index]);
            surface.AddVertex(rest * (vertices[index] + center));
        }
    }
}
