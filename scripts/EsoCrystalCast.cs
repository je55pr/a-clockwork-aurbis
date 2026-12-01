using Godot;

namespace EsoTest;

/// <summary>Locally sampled first-person Sorcerer conjure clips used by the Crystal Fragments preview.</summary>
internal sealed class EsoCrystalCast
{
    internal const uint ProjectileId = 0x00092E2D;
    internal const uint ProjectileDiffuse = 0x0002A1F5;
    internal const float ReleaseAt = 1.65f;
    private static readonly Vector3 ShardOrigin = new(0.05f, -0.15f, -1.18f);
    private static readonly Basis ShardAngle = Basis.FromEuler(new Vector3(-0.55f, 0.56f, 0.40f));

    internal static readonly EsoFirstPersonMotion.Phase[] Phases =
    {
        new("00084EE9", "1P_SOR_CastConjure01Start", 0.40f),
        new("00084EE7", "1P_SOR_CastConjure01Gather", 0.55f),
        new("00084EE1", "1P_SOR_CastConjure01Cast", 0.80f),
        new("00084EE5", "1P_SOR_CastConjure01End", 0.70f)
    };

    private readonly ArrayMesh? _projectile;
    private readonly Material? _material;
    internal EsoFirstPersonMotion Motion { get; }

    internal EsoCrystalCast(EsoHumanoidWalkRetarget.Clip[] clips, ArrayMesh? projectile, Material? material)
    {
        Motion = new EsoFirstPersonMotion(Phases, clips);
        _projectile = projectile;
        _material = material;
    }

    internal MeshInstance3D? CreateShard(string name)
    {
        if (_projectile == null || _material == null) return null;
        return new MeshInstance3D
        {
            Name = name, Mesh = _projectile, MaterialOverride = _material,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off
        };
    }

    internal static Transform3D ShardPose(float scale, float spin = 0f) =>
        new((new Basis(Vector3.Up, spin) * ShardAngle).Scaled(Vector3.One * scale), ShardOrigin);

    internal void LaunchShard(Camera3D camera, Node parent)
    {
        var shard = CreateShard("CrystalFragmentsPreviewShard");
        if (shard == null) return;
        parent.AddChild(shard);
        shard.GlobalTransform = camera.GlobalTransform * ShardPose(0.49f);
        var tween = shard.CreateTween();
        tween.TweenProperty(shard, "global_position", shard.GlobalPosition - camera.GlobalBasis.Z * 12f, 0.52f);
        tween.TweenCallback(Callable.From(shard.QueueFree));
    }
}
