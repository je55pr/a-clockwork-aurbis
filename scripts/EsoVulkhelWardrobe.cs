using System.Collections.Generic;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>Complete local depot appearances used by the Vulkhel Guard preview.</summary>
internal static class EsoVulkhelWardrobe
{
    internal sealed record Outfit(uint Appearance, int Kit, uint[] Male, uint[] Female,
        EsoOriginalCreatureTextures.ClothingPalette? Dyes = null, bool IncludeMaleInCrowd = true)
    {
        internal uint[] Parts(int variant) => variant == 0 ? Male : Female;
    }

    // Feet, lower legs, upper legs, torso, upper arms, forearms, hands, then optional helmet and shoulders.
    // Slot pairs are from depot category 88. Dyes, where present, are preview palettes.
    internal static readonly Outfit[] Outfits =
    {
        new(6117, 0,
            new uint[] { 0xDEE3F, 0xDEE7B, 0xDEEC1, 0xDEF23, 0xDEDF7, 0xDAC73, 0xDAEA9 },
            new uint[] { 0xDEE41, 0xDEE7D, 0xDEEC3, 0xDEF25, 0xDEDF9, 0xD5F07, 0xD5FB3 },
            Palette("#766754", "#6C776D", "#9F845E"), IncludeMaleInCrowd: false),
        new(7089, 0,
            new uint[] { 0xFDCEF, 0xFDCF3, 0xFDCF5, 0xFDCF1, 0xFDCE5, 0xFDCE1, 0xDAEA9 },
            new uint[] { 0xFDCED, 0xFDCE9, 0xFDCEB, 0xFDCE7, 0xFDCE3, 0xFDCDF, 0xD5FB3 },
            Palette("#645A71", "#887253", "#9C8959")),
        new(13444, 0,
            new uint[] { 0x29DCA7, 0x29DCA3, 0x29DC9F, 0x29DC93, 0x29DC97, 0x29DC9B, 0x287D93 },
            new uint[] { 0x29DCA5, 0x29DCA1, 0x29DC9D, 0x29DC91, 0x29DC95, 0x29DC99, 0xD5FB3 },
            Palette("#455773", "#735F45", "#735E45")),
        new(6052, 1,
            new uint[] { 0xE5265, 0xE5261, 0xE525D, 0xE5255, 0xDAD57, 0xE5259, 0xDAEA9, 0, 0xE52BD },
            new uint[] { 0xE5263, 0xE525F, 0xE525B, 0xE5253, 0xD5F4B, 0xE5257, 0xD5FB3, 0, 0xE52BF },
            Palette("#626F55", "#897868", "#9D885E")),
        new(6156, 1,
            new uint[] { 0xDEE3F, 0xDEE7F, 0xDEEC5, 0xDEF31, 0xDEDFB, 0xDAC73, 0xDAEA9 },
            new uint[] { 0xDEE41, 0xDEE81, 0xDEEC7, 0xDEF33, 0xDEDFD, 0xD5F07, 0xD5FB3 },
            Palette("#80614D", "#676C63", "#A08A70"), IncludeMaleInCrowd: false),
        new(6253, 2,
            new uint[] { 0xF63B6, 0xF63B4, 0xF63B5, 0xF63B3, 0xF63B2, 0xF63B1, 0xDAEA9, 0xF5F86, 0xF5F94 },
            new uint[] { 0xF5FA7, 0xF5FA5, 0xF5FA6, 0xF5FA4, 0xF5FA3, 0xF5FA2, 0xD5FB3, 0xF628E, 0xF71AC }),
        new(6333, 2,
            new uint[] { 0xF6FA5, 0xF6FA7, 0xF6FA9, 0xF6FAB, 0xF6FA2, 0xF6FA0, 0xDAEA9, 0xF6FEB, 0xF701C },
            new uint[] { 0xF6FA6, 0xF6FA8, 0xF6FAA, 0xF6FAC, 0xF4AEF, 0xF6FA1, 0xD5FB3, 0xF6FEC, 0xF701D }),
        new(13466, 3,
            new uint[] { 0x29BFDF, 0x29BFDB, 0x29BFD7, 0x29BFCB, 0x29BFCF, 0x29BFD3, 0x287D93, 0, 0x29BFE1 },
            new uint[] { 0x29BFDD, 0x29BFD9, 0x29BFD5, 0x29BFC9, 0x29BFCD, 0x29BFD1, 0xD5FB3, 0, 0x29BFE3 },
            Palette("#8C6A3F", "#B29B7D", "#997450")),
        new(13447, 3,
            new uint[] { 0x29DCA7, 0x29DCA3, 0x29DC9F, 0x29DC93, 0x29DC97, 0x29DC9B, 0x287D93 },
            new uint[] { 0x29DCA5, 0x29DCA1, 0x29DC9D, 0x29DC91, 0x29DC95, 0x29DC99, 0xD5FB3 },
            Palette("#64705D", "#795248", "#9A7C59"))
    };

    internal static IEnumerable<uint> Sources => Outfits.SelectMany(outfit => outfit.Male.Concat(outfit.Female))
        .Where(id => id != 0).Distinct();

    internal static string? Prefix(uint id)
    {
        string[] parts = { "Feet_", "LegsLower_", "LegsUpper_", "Torso_", "ArmsUpper_", "ArmsLower_", "Hands_" };
        foreach (var outfit in Outfits)
        for (int variant = 0; variant < 2; variant++)
        {
            int slot = System.Array.IndexOf(outfit.Parts(variant), id);
            if (slot >= 0) return slot < parts.Length ? parts[slot] : "";
        }
        return null;
    }

    private static EsoOriginalCreatureTextures.ClothingPalette Palette(string primary, string secondary, string accent) =>
        new(new Color(primary), new Color(secondary), new Color(accent));
}
