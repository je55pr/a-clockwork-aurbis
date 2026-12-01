using Godot;

namespace EsoTest;

public partial class HumanoidNpcLab : Node3D
{
    private const float WalkSpeed = 1.3f;
    private const float RouteRadius = 1.3f;
    private static readonly Vector3 IdlePosition = new(-2.0f, 0f, 0.1f);
    private static readonly Vector3 RouteCenter = new(1.45f, 0f, -0.35f);

    private HumanoidNpc _walker = null!;
    private float _walkAngle;

    public override void _Ready()
    {
        GetNode<Camera3D>("Camera").LookAt(new Vector3(0.1f, 0.85f, 0f));
        AddMarker(IdlePosition, 0.63f);
        AddMarker(RouteCenter, RouteRadius);
        AddCaption("Idle", IdlePosition + new Vector3(0f, 0.11f, 0.95f));
        AddCaption($"Walk · {WalkSpeed:0.0} m/s", RouteCenter + new Vector3(0f, 0.11f, 1.80f));

        AddChild(new HumanoidNpc
        {
            Name = "IdleNpc",
            Position = IdlePosition,
            Rotation = new Vector3(0f, 0.24f, 0f),
            AccentColor = new Color("#d89758")
        });
        _walker = new HumanoidNpc
        {
            Name = "WalkingNpc",
            AccentColor = new Color("#5ab6a9")
        };
        PlaceWalker();
        AddChild(_walker);
        _walker.SetPlanarSpeed(WalkSpeed);
    }

    public override void _Process(double delta)
    {
        // A circle keeps the speed and heading continuous through the turn.
        _walkAngle = Mathf.PosMod(_walkAngle + (float)delta * WalkSpeed / RouteRadius, Mathf.Tau);
        PlaceWalker();
    }

    private void PlaceWalker()
    {
        float cosine = Mathf.Cos(_walkAngle);
        float sine = Mathf.Sin(_walkAngle);
        _walker.Position = RouteCenter + new Vector3(cosine, 0f, sine) * RouteRadius;
        _walker.Rotation = new Vector3(0f, Mathf.Atan2(-sine, cosine), 0f);
    }

    private void AddMarker(Vector3 center, float radius)
    {
        AddChild(new MeshInstance3D
        {
            Position = center,
            CastShadow = GeometryInstance3D.ShadowCastingSetting.Off,
            Mesh = new TorusMesh
            {
                InnerRadius = radius - 0.017f,
                OuterRadius = radius + 0.017f,
                Rings = 64,
                RingSegments = 8,
                Material = new StandardMaterial3D { AlbedoColor = new Color("#4b6b79") }
            }
        });
    }

    private void AddCaption(string text, Vector3 position)
    {
        AddChild(new Label3D
        {
            Text = text,
            Position = position,
            Billboard = BaseMaterial3D.BillboardModeEnum.Enabled,
            FontSize = 42,
            PixelSize = 0.004f,
            Modulate = new Color("#c9dae0"),
            OutlineModulate = new Color("#1a2631")
        });
    }
}
