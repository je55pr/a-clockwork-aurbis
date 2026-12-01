using System;
using System.IO;
using Godot;

namespace EsoTest;

/// <summary>Checks actual installed ESO appearance slots and archived texture IDs.</summary>
public partial class EsoAppearanceMaterialsSmoke : Node
{
    public override void _Ready()
    {
        try
        {
            string install=System.Environment.GetEnvironmentVariable("ESO_ROOT") ??
                @"C:\ESO\The Elder Scrolls Online";
            string manifest=System.Environment.GetEnvironmentVariable("ESO_MNF") ??
                Path.Combine(install,"depot","eso.mnf");
            string decoder=ProjectSettings.GlobalizePath("res://.research/ooz.dll");
            using var textures=new EsoOriginalCreatureTextures(manifest,decoder);

            Check(textures,13286,0x0029A87F,0x0029A877,0x0029A879,0x0029A87B,0x0029A87D);
            Check(textures,13286,0x0029B2AF,0x0029A877,0x0029A879,0x0029A87B,0x0029A87D);
            Check(textures,7418,0x001086B5,0x001086A1,0x001086A3,0x001086A5,0x001086A7);
            Check(textures,7413,0x001086B1,0x001086A9,0x001086AB,0x001086AD,0x001086AF);
            Check(textures,7420,0x00108795,0x00108797,0x0010879D,0x001087A3,0x001087A9);
            Check(textures,7419,0x001086D9,0x001086CD,0x001086CF,0x001086D1,0x001086D3);
            Check(textures,7429,0x001086D9,0x00108BA3,0x00108BA5,0x00108BA7,0x00108BA9);
            Check(textures,6129,0x000DEE23,0x000D7067,0x000D7069,0x000D706B,0x000D706D);
            Check(textures,6129,0x000DEE5B,0x000D7045,0x000D7047,0x000D7049,0x000D704B);
            Check(textures,6129,0x000DEE9D,0x000D7039,0x000D703B,0x000D703D,0x000D703F);
            Check(textures,6129,0x000DEF07,0x000D6FF5,0x000D6FF7,0x000D6FF9,0x000D6FFB);
            Check(textures,6129,0x000DEDDB,0x000D7055,0x000D7057,0x000D7059,0x000D705B);
            Check(textures,6129,0x000DEDA5,0x000D705F,0x000D7061,0x000D7063,0x000D7065);
            Check(textures,6129,0x000DAEA9,0x000D7025,0x000D7027,0x000D7029,0x000D702B);
            foreach(uint mesh in new uint[]{0x000DEE23,0x000DEE5B,0x000DEE9D,0x000DEF07,
                0x000DEDDB,0x000DEDA5,0x000DAEA9})
            {
                if(textures.LoadAppearanceMaterial(6129,mesh)==null)
                    throw new InvalidDataException($"Original appearance 6129 mesh 0x{mesh:X8} failed to texture.");
            }
            foreach(uint mesh in new uint[]{0x001230D9,0x001230DB,0x001230DD,0x001230DF,
                0x001230E1,0x001230E5,0x001230E7,0x001238F9,0x00122F51})
            {
                Check(textures,8343,mesh,0x00123105,0x00123111,0x00123113,0x00123115);
                CheckTextures(textures.LoadAppearanceClothingDiagnostic(8343,mesh),1024,512);
            }
            if(textures.AppearanceMapping(8343,0x001230E3)!=null ||
               !textures.HasEmptyAppearanceBodySlot(8343,10) ||
               textures.HasEmptyAppearanceBodySlot(8343,31))
                throw new InvalidDataException("Original appearance 8343 body-slot visibility changed.");
            if(textures.AppearanceMapping(7413,0x001086D9)!=null)
                throw new InvalidDataException("Appearance lookup matched an unrelated mesh.");
            if(textures.AppearanceMapping(6129,0x000DEF03)!=null)
                throw new InvalidDataException("Appearance lookup substituted a different torso.");

            CheckTextures(textures.LoadAppearanceAlphaCutoutMaterial(13286,0x0029A87F),576,256);
            CheckTextures(textures.LoadAppearanceClothingDiagnostic(7418,0x001086B5),64,64);
            CheckTextures(textures.LoadAppearanceClothingDiagnostic(7413,0x001086B1),128,64);
            CheckTextures(textures.LoadAppearanceClothingDiagnostic(7420,0x00108795),192,128);
            var male = textures.LoadVulkhelBodyMaterials(6253, 0, null);
            var female = textures.LoadVulkhelBodyMaterials(6253, 1, null);
            CheckTextures(male?.Clothing,1024,512);
            CheckTextures(female?.Clothing,1024,512);
            if (male == null || female == null || male.Clothing.GetMeta("body_atlas_extension_tiles").AsInt32() != 4 ||
                female.Clothing.GetMeta("body_atlas_extension_tiles").AsInt32() != 4 ||
                male.BareSkin.GetShaderParameter("body_skin_diffuse").AsGodotObject() is not Texture2D maleSkin ||
                female.BareSkin.GetShaderParameter("body_skin_diffuse").AsGodotObject() is not Texture2D femaleSkin ||
                maleSkin.GetInstanceId() == femaleSkin.GetInstanceId())
                throw new InvalidDataException("Outfit 6253 lost original extension tiles or distinct body skin maps.");
            GD.Print("PASS original ESO appearance categories 88/80/294: 601 and 6129 body meshes, " +
                "601 hide slot, hair, Telvanni variants and both complete Vulkhel Guard 6253 atlases.");
            GetTree().Quit(0);
        }
        catch(Exception e)
        {
            GD.PushError("Original ESO appearance materials smoke failed: "+e);
            GetTree().Quit(1);
        }
    }

    private static void Check(EsoOriginalCreatureTextures textures,uint appearance,uint mesh,
        uint diffuse,uint normal,uint specular,uint tint)
    {
        var expected=new EsoOriginalCreatureTextures.Mapping(mesh,diffuse,normal,specular,tint,
            "source-verified");
        if(textures.AppearanceMapping(appearance,mesh)!=expected)
            throw new InvalidDataException(
                $"Original material link for appearance {appearance} and mesh 0x{mesh:X8} changed.");
    }

    private static void CheckTextures(ShaderMaterial? material,int width,int height)
    {
        if(material==null)throw new InvalidDataException("Original appearance textures failed to load.");
        foreach(string channel in new[]{ "original_diffuse","original_normal",
                "original_specular","original_tint_mask" })
        {
            if(material.GetShaderParameter(channel).AsGodotObject() is not Texture2D texture ||
               texture.GetWidth()!=width || texture.GetHeight()!=height)
                throw new InvalidDataException($"Original appearance channel {channel} size changed.");
        }
    }
}
