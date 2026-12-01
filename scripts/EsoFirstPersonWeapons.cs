using Godot;

namespace EsoTest;

internal static class EsoFirstPersonWeapons
{
    internal enum Grip { BothHands, RightHand, BowDraw }
    internal sealed record Source(int Key, string Name, string GripBone, uint MeshId, string MeshName,
        uint Diffuse, Vector3 MeshGrip, float Scale, Vector3 Rotation, Grip HandPose, EsoFirstPersonMotion.Phase[] Phases)
    {
        internal float GripWeight(int arm, float seconds) => HandPose switch
        {
            Grip.BothHands => 0.92f,
            Grip.RightHand => arm == 1 ? 0.92f : 0f,
            Grip.BowDraw => arm == 0 ? 0.92f : 0.74f * Mathf.SmoothStep(0.20f, 0.73f, seconds) *
                (1f - Mathf.SmoothStep(Phases[0].PlaybackSeconds, Phases[0].PlaybackSeconds + 0.16f, seconds)),
            _ => 0f
        };
    }
    internal sealed record Preview(Source Definition, EsoFirstPersonMotion Motion, ArrayMesh? Mesh, Material? Material);

    // All four use the same player arms. Grip offsets attach the archived display meshes
    // to the weapon sockets in the sampled combat motions.
    internal static readonly Source[] Sources =
    {
        new(1, "Sword", "mshBn_weapon_R", 0x0017EEB9, "UNI_EXC_Glenmoril2hSword001", 0x0017EEE7,
            new Vector3(0f, 0.94f, 0f), 0.75f, Vector3.Zero, Grip.BothHands,
            [new("00094D77", "unnamed_clip_0", 0.29f), new("00094D71", "1P_2HS_AttackLight_R01Hit", 0.91f)]),
        new(2, "Staff", "mshBn_weapon_R", 0x0017EEC5, "UNI_EXC_GlenmorilStaff001", 0x0017EEF9,
            new Vector3(-0.027f, 1.48f, 0f), 0.78f, Vector3.Zero, Grip.RightHand,
            [new("000C750D", "1P_2HL_Sor_ThunderClapCast_Resto", 1.60f)]),
        new(3, "Hammer", "mshBn_weapon_R", 0x0029B8FD, "SYS_EXC_BoneHammer001", 0x0029BDD7,
            new Vector3(-0.053f, 0.06f, 0.04f), 1.08f, Vector3.Zero, Grip.BothHands,
            [new("00094DFB", "1P_2HS_AttackHeavy_R01Build", 0.64f),
                new("00094DFF", "unnamed_clip_0", 0.43f), new("00094E03", "1P_2HS_AttackHeavy_R01Hit", 1.00f)]),
        new(4, "Bow", "mshBn_weapon_L", 0x0017EEBD, "UNI_EXC_GlenmorilBow001", 0x0017EEF1,
            new Vector3(0.17f, 1.50f, 0f), 0.78f, new Vector3(Mathf.Pi / 2f, 0f, 0f), Grip.BowDraw,
            [new("00083D01", "1P_Bow_CM_R_AttackHeavy01Build", 1.27f),
                new("00083D09", "1P_Bow_CM_R_AttackHeavy01StrikeB", 0.95f)])
    };
}
