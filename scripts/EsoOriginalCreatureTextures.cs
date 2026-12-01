using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Godot;

namespace EsoTest;

/// <summary>
/// Source-only DDS loader for experimental ESO creature and hair materials.
/// Creature diagnostics can use local mapping evidence. Wearables can resolve
/// their exact appearance-to-material linkage from original depot tables.
/// The genuine bytes are read on demand from the installed game archives.
/// Only ID/evidence metadata is committed; source DDS images stay local.
/// </summary>
internal sealed class EsoOriginalCreatureTextures : IDisposable
{
    internal sealed record Mapping(uint MeshId,uint Diffuse,uint Normal,uint Specular,uint Tint,string Evidence);
    internal readonly record struct ClothingPalette(Color Primary,Color Secondary,Color Accent);
    private readonly EsoArchive _archive;
    private readonly OodleDecoder _oodle;
    private EsoAppearanceMaterials? _appearanceMaterials;
    private readonly Dictionary<uint,Texture2D?> _diffuse=new();
    private readonly Dictionary<uint,Texture2D?> _normal=new();
    private readonly Dictionary<uint,Texture2D?> _specular=new();
    private readonly Dictionary<uint,Texture2D?> _tint=new();
    internal int LoadedTintCount=>_tint.Count;
    private Shader? _diagnosticSpecularShader;
    private Shader? _diagnosticHairCutoutShader;
    private Shader? _diagnosticClothingTintShader;
    private Shader? _vulkhelHeadShader;
    private Shader? _vulkhelBodyShader;
    private readonly Dictionary<int, ShaderMaterial> _vulkhelBareSkin = new();
    private readonly Dictionary<(uint Id, bool PackedNormal), Image?> _vulkhelBodyTiles = new();
    internal int LoadedSpecularCount=>_specular.Count;
    private readonly Dictionary<uint,Mapping> _mappings=new();
    internal int MappingCount=>_mappings.Count;
    internal int LoadedDiffuseCount=>_diffuse.Count;
    internal int LoadedNormalCount=>_normal.Count;

    internal EsoOriginalCreatureTextures(string manifest,string oodleDll,
        string? mappings=null,string? localOverrides=null)
    {
        _archive=new EsoArchive(manifest);
        _oodle=OodleDecoder.FromEnvironment(oodleDll)
            ??throw new FileNotFoundException("Local original ESO Oodle decoder unavailable");
        if(mappings!=null)
            ReadMappings(mappings,false);
        if(localOverrides!=null &&
           (mappings==null||!Path.GetFullPath(mappings).Equals(
               Path.GetFullPath(localOverrides),StringComparison.OrdinalIgnoreCase)))
            ReadMappings(localOverrides,true);
    }

    private void ReadMappings(string mappings,bool allowLocalOverrides)
    {
        if(!File.Exists(mappings))return;
        var seenInThisFile=new HashSet<uint>();
        foreach(string line in File.ReadLines(mappings))
        {
            string text=line.Trim();
            if(text.Length==0||text.StartsWith('#'))continue;
            var fields=text.Split('\t');
            if(fields.Length is not (4 or 5 or 6) ||
               !uint.TryParse(fields[0],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint mesh)||
               !uint.TryParse(fields[1],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint diffuse)||
               !uint.TryParse(fields[2],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out uint normal)||
               (diffuse==0&&normal==0))
                throw new InvalidDataException("Bad original ESO texture-candidate fields: "+text);
            uint specular=0;
            if(fields.Length>=5 &&
               !uint.TryParse(fields[3],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out specular))
                throw new InvalidDataException("Bad original ESO specular texture candidate: "+text);
            uint tint=0;
            if(fields.Length==6 &&
               !uint.TryParse(fields[4],NumberStyles.HexNumber,CultureInfo.InvariantCulture,out tint))
                throw new InvalidDataException("Bad original ESO tint-mask texture candidate: "+text);
            string evidence=fields[^1];
            if(evidence is not ("uv-provisional" or "source-verified" or
                 "archive-neighbor-provisional" or "archive-triplet-provisional" or
                 "archive-triplet-authoring-provisional"))
                throw new InvalidDataException("Unknown texture candidate evidence classification");
            if(!seenInThisFile.Add(mesh) ||
               (_mappings.Count>=5000 && !_mappings.ContainsKey(mesh)))
                throw new InvalidDataException("Duplicate or excessive original material mapping");
            var entry=new Mapping(mesh,diffuse,normal,specular,tint,evidence);
            if(allowLocalOverrides)
                _mappings[mesh]=entry;
            else if(!_mappings.TryAdd(mesh,entry))
                throw new InvalidDataException("Duplicate original source material row");
        }
    }

    internal Mapping? SourceMapping(uint meshId)=>
        _mappings.TryGetValue(meshId,out var source)?source:null;

    internal Texture2D? LoadOriginalDiffuse(uint id) => GetTexture(id, _diffuse, false);

    internal Mapping? AppearanceMapping(uint appearanceId,uint meshId)
    {
        var source=AppearanceMaterials().Find(appearanceId,meshId);
        if(!source.HasValue)return null;
        var channels=source.Value;
        return new Mapping(meshId,channels.Diffuse,channels.Normal,channels.Specular,
            channels.Tint,"source-verified");
    }

    internal bool HasEmptyAppearanceBodySlot(uint appearanceId,uint part) =>
        AppearanceMaterials().HasEmptyBodySlot(appearanceId,part);

    private EsoAppearanceMaterials AppearanceMaterials() =>
        _appearanceMaterials??=new EsoAppearanceMaterials(_archive,_oodle);

    // Diagnostic Godot approximation: the authentic ESO DDS RGB specular
    // is sampled as varying dielectric reflectivity. This is NOT ESO's
    // original ZOS standard shader, glossiness, or lighting equations.
    private const string SourceSpecularShader = """
        shader_type spatial;
        render_mode cull_disabled, depth_draw_opaque;
        uniform sampler2D original_diffuse : source_color, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_normal : hint_normal, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_specular : source_color, filter_linear_mipmap, repeat_enable;
        uniform bool has_original_normal = false;
        void fragment()
        {
            ALBEDO = texture(original_diffuse, UV).rgb;
            ROUGHNESS = 0.78;
            if (has_original_normal)
            {
                NORMAL_MAP = texture(original_normal, UV).rgb;
                NORMAL_MAP_DEPTH = 1.0;
            }
            vec3 source_specular = texture(original_specular, UV).rgb;
            SPECULAR = clamp(dot(source_specular,
                vec3(0.2126, 0.7152, 0.0722)), 0.04, 1.0);
        }
        """;

    // ESO source hair uses a diffuse alpha cutout plus a packed AG normal.
    // This is a Godot diagnostic approximation: ESO's real tint-mask,
    // anisotropy and lighting are not reproduced or invented.
    private const string SourceHairCutoutShader = """
        shader_type spatial;
        render_mode cull_disabled, depth_draw_opaque;
        uniform sampler2D original_diffuse : source_color, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_normal : hint_normal, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_specular : source_color, filter_linear_mipmap, repeat_enable;
        // Source data only. No invented dye, tint weighting or skin shader.
        uniform sampler2D original_tint_mask : filter_linear_mipmap, repeat_enable;
        uniform bool has_original_tint = false;
        uniform int tint_debug_view = 0;
        uniform bool use_preview_hair_tint = false;
        uniform vec4 preview_hair_tint : source_color = vec4(1.0);
        void fragment()
        {
            vec4 d=texture(original_diffuse,UV);
            ALBEDO=d.rgb;
            ALPHA=d.a;
            ALPHA_SCISSOR_THRESHOLD=0.42;
            NORMAL_MAP=texture(original_normal,UV).rgb;
            NORMAL_MAP_DEPTH=1.0;
            ROUGHNESS=0.8;
            vec3 s=texture(original_specular,UV).rgb;
            SPECULAR=clamp(dot(s,vec3(0.2126,0.7152,0.0722)),0.04,1.0);
            if (use_preview_hair_tint)
            {
                float detail=dot(d.rgb,vec3(0.2126,0.7152,0.0722));
                ALBEDO=mix(vec3(0.11),preview_hair_tint.rgb,0.91)*(0.32+1.36*detail);
                NORMAL_MAP_DEPTH=0.55;
                ROUGHNESS=0.9;
                SPECULAR=min(SPECULAR,0.15);
            }
            // Diagnostic mode: display the ACTUAL source tint mask's red
            // channel as grayscale. Do not modify the source cutout alpha.
            if (has_original_tint && tint_debug_view == 1)
            {
                ALBEDO = vec3(texture(original_tint_mask, UV).r);
                SPECULAR = 0.04;
            }
        }
        """;

    /// <summary>
    /// Source-only hair-material candidate. Requires real original diffuse,
    /// AG packed normal, specular and, when declared, strict BGRA tint-mask
    /// images with matching dimensions. Tinting remains diagnostic only.
    /// This does not certify ESO's runtime image assignment/tint.
    /// </summary>
    internal ShaderMaterial? LoadAlphaCutoutMaterial(uint meshId) =>
        CreateAlphaCutoutMaterial(SourceMapping(meshId));

    internal ShaderMaterial? LoadAppearanceAlphaCutoutMaterial(uint appearanceId,uint meshId) =>
        CreateAlphaCutoutMaterial(AppearanceMapping(appearanceId,meshId));

    internal static ShaderMaterial TintVulkhelHair(ShaderMaterial original, Color shade)
    {
        var material = (ShaderMaterial)original.Duplicate();
        material.SetShaderParameter("use_preview_hair_tint", true);
        material.SetShaderParameter("preview_hair_tint", shade);
        return material;
    }

    internal ShaderMaterial? LoadVulkhelHeadMaterial(bool female)
    {
        // The two original face atlases are the variant materials in appearance 8551.
        // Head_008 UVs address the face region of a 1024x512 character atlas.
        var diffuse = GetTexture(female ? 0x0012A86Du : 0x00129B79u,_diffuse,false);
        var normal = GetTexture(female ? 0x0012A873u : 0x00129B7Bu,_normal,true);
        var eyes = GetTexture(0x0010784B, _diffuse, false);
        if (diffuse == null || diffuse.GetSize() != new Vector2(256,256)) return null;
        _vulkhelHeadShader ??= new Shader { Code = """
            shader_type spatial;
            render_mode cull_disabled, depth_draw_opaque;
            uniform sampler2D face_diffuse : source_color, filter_linear_mipmap, repeat_disable;
            uniform sampler2D face_normal : hint_normal, filter_linear_mipmap, repeat_disable;
            uniform sampler2D eye_atlas : source_color, filter_linear_mipmap, repeat_disable;
            uniform bool use_face_normal = false;
            uniform bool use_native_iris = false;
            void fragment() {
                vec2 atlas_uv = (UV - vec2(0.4375, 0.0)) * vec2(4.0, 2.0);
                ALBEDO = texture(face_diffuse, atlas_uv).rgb * vec3(0.94, 0.84, 0.72);
                if (use_face_normal) {
                    NORMAL_MAP = texture(face_normal, atlas_uv).rgb;
                    NORMAL_MAP_DEPTH = 0.40;
                }
                ROUGHNESS = 0.92;
                SPECULAR = 0.12;
                if (use_native_iris && UV.y > 0.442 && UV.x > 0.624) {
                    // Register the original iris from the full skin atlas to both Head_008 eye islands.
                    vec2 iris_center = vec2(UV.x > 0.656 ? 0.6706 : 0.6416, 0.4652);
                    vec2 iris_delta = UV - iris_center;
                    float iris_radius = length(iris_delta * vec2(2.0, 1.0));
                    float iris_coverage = 1.0 - smoothstep(0.0095, 0.0135, iris_radius);
                    vec3 iris = texture(eye_atlas, vec2(0.5605, 0.0621) + iris_delta * 1.33).rgb;
                    ALBEDO = mix(ALBEDO, iris, iris_coverage);
                    NORMAL_MAP_DEPTH = 0.20;
                }
            }
            """ };
        var material = new ShaderMaterial { Shader = _vulkhelHeadShader };
        material.SetShaderParameter("face_diffuse", diffuse);
        if (normal != null && normal.GetSize() == diffuse.GetSize())
        {
            material.SetShaderParameter("face_normal", normal);
            material.SetShaderParameter("use_face_normal", true);
        }
        if (eyes != null && eyes.GetSize() == new Vector2(1024,512))
        {
            material.SetShaderParameter("eye_atlas", eyes);
            material.SetShaderParameter("use_native_iris", true);
        }
        return material;
    }

    private ShaderMaterial? CreateAlphaCutoutMaterial(Mapping? mapping)
    {
        if(mapping==null||mapping.Diffuse==0||mapping.Normal==0||
           mapping.Specular==0)
            return null;
        Texture2D? diffuse=GetTexture(mapping.Diffuse,_diffuse,false);
        Texture2D? normal=GetTexture(mapping.Normal,_normal,true);
        Texture2D? specular=GetTexture(mapping.Specular,_specular,false);
        Texture2D? tint=mapping.Tint!=0?GetTexture(mapping.Tint,_tint,false):null;
        if(diffuse==null||normal==null||specular==null ||
           (mapping.Tint!=0&&tint==null) ||
           diffuse.GetWidth()!=normal.GetWidth()||
           diffuse.GetHeight()!=normal.GetHeight()||
           diffuse.GetWidth()!=specular.GetWidth()||
           diffuse.GetHeight()!=specular.GetHeight()||
           (tint!=null&&(diffuse.GetWidth()!=tint.GetWidth()||
                          diffuse.GetHeight()!=tint.GetHeight())))
            return null;
        _diagnosticHairCutoutShader??=new Shader{Code=SourceHairCutoutShader};
        var material=new ShaderMaterial{Shader=_diagnosticHairCutoutShader};
        material.SetShaderParameter("original_diffuse",diffuse);
        material.SetShaderParameter("original_normal",normal);
        material.SetShaderParameter("original_specular",specular);
        material.SetShaderParameter("has_original_tint",tint!=null);
        material.SetShaderParameter("tint_debug_view",0);
        if(tint!=null)material.SetShaderParameter("original_tint_mask",tint);
        return material;
    }

    // Original source clothing data, not a reproduction of ESO's final
    // character shader. Apply the archived tint mask and, where verified,
    // the artist's default palette with Godot's linear material shading.
    private const string SourceClothingTintShader = """
        shader_type spatial;
        render_mode cull_disabled, depth_draw_opaque;
        uniform sampler2D original_diffuse : source_color, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_normal : hint_normal, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_specular : source_color, filter_linear_mipmap, repeat_enable;
        uniform sampler2D original_tint_mask : filter_linear_mipmap, repeat_enable;
        uniform int source_tint_debug_channel = -1;
        uniform bool use_source_palette = false;
        uniform vec4 source_primary_tint : source_color = vec4(1.0);
        uniform vec4 source_secondary_tint : source_color = vec4(1.0);
        uniform vec4 source_accent_tint : source_color = vec4(1.0);
        uniform bool use_helmet_crop = false;
        void fragment()
        {
            vec2 sample_uv = use_helmet_crop ? (fract(UV) - vec2(0.4375,0.0)) * vec2(1024.0/576.0,2.0) : UV;
            vec4 diffuse=texture(original_diffuse,sample_uv);
            vec3 source_specular=texture(original_specular,sample_uv).rgb;
            ALBEDO=diffuse.rgb;
            // Use the genuine source DDS alpha to distinguish fabric cutouts
            // from empty atlas space. Cutout threshold is diagnostic, not
            // confirmed to reproduce the original ESO material shader.
            ALPHA=diffuse.a;
            ALPHA_SCISSOR_THRESHOLD=0.42;
            ROUGHNESS=0.78;
            NORMAL_MAP=texture(original_normal,sample_uv).rgb;
            NORMAL_MAP_DEPTH=1.0;
            SPECULAR=clamp(dot(source_specular,vec3(0.2126,0.7152,0.0722)),0.04,1.0);
            if(use_source_palette)
            {
                vec3 weights=texture(original_tint_mask,sample_uv).rgb;
                float total=weights.r+weights.g+weights.b;
                vec3 palette=source_primary_tint.rgb*weights.r+
                    source_secondary_tint.rgb*weights.g+source_accent_tint.rgb*weights.b;
                ALBEDO=diffuse.rgb*mix(vec3(1.0),palette/max(total,0.0001),clamp(total,0.0,1.0));
            }
            if(source_tint_debug_channel>=0)
            {
                vec4 tint=texture(original_tint_mask,sample_uv);
                float value=source_tint_debug_channel==0?tint.r:
                    source_tint_debug_channel==1?tint.g:
                    source_tint_debug_channel==2?tint.b:tint.a;
                ALBEDO=vec3(value);
                SPECULAR=0.04;
            }
        }
        """;

    /// <summary>
    /// Read four genuine archived ESO colour/normal/specular/tint textures
    /// for clothing inspection. Mapping must explicitly list all four IDs.
    /// No inferred wearer, authored dye blend or material-ID proof.
    /// </summary>
    internal ShaderMaterial? LoadOriginalClothingDiagnostic(uint meshId) =>
        CreateClothingDiagnostic(SourceMapping(meshId));

    internal ShaderMaterial? LoadAppearanceClothingDiagnostic(uint appearanceId,uint meshId,
        ClothingPalette? palette=null) =>
        CreateClothingDiagnostic(AppearanceMapping(appearanceId,meshId),palette);

    internal Material? LoadVulkhelHelmet(uint appearance, uint mesh, ClothingPalette? palette)
    {
        var material = LoadAppearanceClothingDiagnostic(appearance, mesh, palette);
        if (material?.GetShaderParameter("original_diffuse").AsGodotObject() is Texture2D diffuse &&
            diffuse.GetSize() == new Vector2(576,256))
            material.SetShaderParameter("use_helmet_crop", true);
        return material ?? LoadAppearanceMaterial(appearance, mesh);
    }

    // Appearance part numbers and crop positions in the 1024x512 body UV layout.
    // Part 15 also supplies regions sampled by the torso. Part 57 can be an
    // atlas-only region used by skirts, robes, cuffs and decorative panels.
    private static readonly (uint Slot, Rect2I Crop)[] VulkhelClothingCrops =
    {
        (5,new(128,384,160,128)), (10,new(320,256,128,128)), (11,new(320,0,128,256)),
        (16,new(0,0,320,256)), (1,new(0,256,128,176)), (0,new(0,432,128,80)), (7,new(128,256,128,128)),
        (15,new(448,256,192,128)), (2,new(640,256,64,64)), (57,new(832,128,192,192)), (13,new(960,384,64,128))
    };

    internal sealed record VulkhelBodyMaterials(ShaderMaterial Clothing, ShaderMaterial BareSkin);

    internal VulkhelBodyMaterials? LoadVulkhelBodyMaterials(uint appearance, int variant, ClothingPalette? palette)
    {
        var materials = AppearanceMaterials();
        if (materials.FindSlot(6590, 28, variant) is not { } skin ||
            GetTexture(skin.Diffuse, _diffuse, false) is not { } skinDiffuse ||
            skinDiffuse.GetSize() != new Vector2(1024,512)) return null;

        _vulkhelBodyShader ??= new Shader { Code = VulkhelBodyShader };
        var clothing = new ShaderMaterial { Shader = _vulkhelBodyShader };
        var skinNormal = GetTexture(skin.Normal, _normal, true);
        void SetSkin(ShaderMaterial material)
        {
            material.SetShaderParameter("body_skin_diffuse", skinDiffuse);
            if (skinNormal != null)
            {
                material.SetShaderParameter("body_skin_normal", skinNormal);
                material.SetShaderParameter("has_skin_normal", true);
            }
        }
        SetSkin(clothing);
        if (!_vulkhelBareSkin.TryGetValue(variant, out var bare))
        {
            bare = new ShaderMaterial { Shader = _vulkhelBodyShader };
            SetSkin(bare);
            bare.SetShaderParameter("skin_only", true);
            _vulkhelBareSkin.Add(variant, bare);
        }

        using var diffuseAtlas = Image.CreateEmpty(1024,512,false,Image.Format.Rgba8);
        using var normalAtlas = Image.CreateEmpty(1024,512,false,Image.Format.Rgba8);
        using var specularAtlas = Image.CreateEmpty(1024,512,false,Image.Format.Rgba8);
        using var tintAtlas = Image.CreateEmpty(1024,512,false,Image.Format.Rgba8);
        diffuseAtlas.Fill(Colors.Transparent);
        normalAtlas.Fill(new Color(0.5f,0.5f,1f));
        specularAtlas.Fill(Colors.Black);
        tintAtlas.Fill(Colors.Black);
        Texture2D? backing = null;
        int baseTiles = 0, extensionTiles = 0;
        foreach (var (slot, crop) in VulkhelClothingCrops)
        {
            if (materials.FindSlot(appearance, slot, variant) is not { } tile) continue;
            var diffuse = GetBodyTile(tile.Diffuse);
            if (diffuse == null || !BlitBodyTile(diffuseAtlas, diffuse, crop)) continue;
            BlitBodyTile(normalAtlas, GetBodyTile(tile.Normal, packedNormal: true), crop);
            BlitBodyTile(specularAtlas, GetBodyTile(tile.Specular), crop);
            BlitBodyTile(tintAtlas, GetBodyTile(tile.Tint), crop);
            if (slot is 0 or 1 or 5 or 7 or 10 or 11 or 16) baseTiles++;
            else extensionTiles++;
            if (slot == 16) backing = GetTexture(tile.Diffuse, _diffuse, false);
        }
        if (baseTiles != 7 || backing == null) return null;
        diffuseAtlas.GenerateMipmaps();
        normalAtlas.GenerateMipmaps(true);
        specularAtlas.GenerateMipmaps();
        tintAtlas.GenerateMipmaps();
        clothing.SetShaderParameter("original_diffuse", ImageTexture.CreateFromImage(diffuseAtlas));
        clothing.SetShaderParameter("original_normal", ImageTexture.CreateFromImage(normalAtlas));
        clothing.SetShaderParameter("original_specular", ImageTexture.CreateFromImage(specularAtlas));
        clothing.SetShaderParameter("original_tint_mask", ImageTexture.CreateFromImage(tintAtlas));
        clothing.SetShaderParameter("garment_backing", backing);
        if (palette is ClothingPalette dyes)
        {
            clothing.SetShaderParameter("primary_dye", dyes.Primary);
            clothing.SetShaderParameter("secondary_dye", dyes.Secondary);
            clothing.SetShaderParameter("accent_dye", dyes.Accent);
        }
        clothing.SetMeta("body_atlas_extension_tiles", extensionTiles);
        return new VulkhelBodyMaterials(clothing, bare);
    }

    private static bool BlitBodyTile(Image atlas, Image? tile, Rect2I crop)
    {
        if (tile == null || tile.GetSize() != crop.Size) return false;
        atlas.BlitRect(tile, new Rect2I(Vector2I.Zero,crop.Size), crop.Position);
        return true;
    }

    private Image? GetBodyTile(uint id, bool packedNormal = false)
    {
        if (id == 0) return null;
        if (_vulkhelBodyTiles.TryGetValue((id, packedNormal), out var existing)) return existing;
        Image? tile = null;
        try
        {
            if (packedNormal)
            {
                using var source = ReadOriginalDds(id);
                if (source != null) tile = UnpackOriginalNormal(source);
            }
            else tile = ReadOriginalDds(id);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or OverflowException or ArgumentException)
        {
            GD.PushWarning($"Body atlas tile {id:X8} unavailable: {error.Message}");
        }
        _vulkhelBodyTiles.Add((id, packedNormal), tile);
        return tile;
    }

    private const string VulkhelBodyShader = """
        shader_type spatial;
        render_mode cull_disabled;
        uniform sampler2D original_diffuse : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D original_normal : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D original_specular : filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D original_tint_mask : filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D body_skin_diffuse : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D body_skin_normal : hint_normal, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform sampler2D garment_backing : source_color, filter_linear_mipmap_anisotropic, repeat_enable;
        uniform bool skin_only = false;
        uniform bool has_skin_normal = false;
        uniform vec4 primary_dye : source_color = vec4(1.0);
        uniform vec4 secondary_dye : source_color = vec4(1.0);
        uniform vec4 accent_dye : source_color = vec4(1.0);
        void fragment() {
            vec4 skin = texture(body_skin_diffuse, UV);
            vec3 skin_colour = skin.rgb * vec3(1.18, 1.12, 1.01);
            vec3 skin_normal = has_skin_normal ? texture(body_skin_normal, UV).rgb : vec3(0.5,0.5,1.0);
            ALBEDO = skin_colour;
            NORMAL_MAP = skin_normal;
            NORMAL_MAP_DEPTH = 0.48;
            ROUGHNESS = 0.88;
            SPECULAR = 0.14;
            if (!skin_only) {
                vec4 cloth = texture(original_diffuse, UV);
                vec3 weights = texture(original_tint_mask, UV).rgb;
                float strength = weights.r + weights.g + weights.b;
                vec3 dye = (primary_dye.rgb * weights.r + secondary_dye.rgb * weights.g + accent_dye.rgb * weights.b)
                    / max(strength, 0.0001);
                vec3 cloth_colour = cloth.rgb * mix(vec3(1.0), dye, clamp(strength, 0.0, 1.0));
                float cloth_layer = smoothstep(0.18,0.82,cloth.a);
                float skin_layer = smoothstep(0.10,0.75,skin.a);
                // Reuse the original garment textile for sparse UV islands outside the known crops.
                vec3 backing = texture(garment_backing, vec2(0.25,0.44) + fract(UV * 3.0) * vec2(0.18,0.20)).rgb;
                ALBEDO = mix(mix(backing,skin_colour,skin_layer),cloth_colour,cloth_layer);
                NORMAL_MAP = mix(mix(vec3(0.5,0.5,1.0),skin_normal,skin_layer),
                                  texture(original_normal,UV).rgb,cloth_layer);
                vec3 specular = texture(original_specular,UV).rgb;
                SPECULAR = mix(0.14,clamp(dot(specular,vec3(0.2126,0.7152,0.0722)),0.04,0.36),cloth_layer);
                NORMAL_MAP_DEPTH = mix(0.48,0.82,cloth_layer);
            }
        }
        """;

    private ShaderMaterial? CreateClothingDiagnostic(Mapping? mapping,ClothingPalette? palette=null)
    {
        if(mapping==null||mapping.Diffuse==0||mapping.Normal==0||
           mapping.Specular==0||mapping.Tint==0)return null;
        Texture2D? diffuse=GetTexture(mapping.Diffuse,_diffuse,false);
        Texture2D? normal=GetTexture(mapping.Normal,_normal,true);
        Texture2D? specular=GetTexture(mapping.Specular,_specular,false);
        Texture2D? tint=GetTexture(mapping.Tint,_tint,false);
        if(diffuse==null||normal==null||specular==null||tint==null||
           diffuse.GetWidth()!=normal.GetWidth()||
           diffuse.GetHeight()!=normal.GetHeight()||
           diffuse.GetWidth()!=specular.GetWidth()||
           diffuse.GetHeight()!=specular.GetHeight()||
           diffuse.GetWidth()!=tint.GetWidth()||
           diffuse.GetHeight()!=tint.GetHeight())return null;
        _diagnosticClothingTintShader??=new Shader{Code=SourceClothingTintShader};
        var material=new ShaderMaterial{Shader=_diagnosticClothingTintShader};
        material.SetShaderParameter("original_diffuse",diffuse);
        material.SetShaderParameter("original_normal",normal);
        material.SetShaderParameter("original_specular",specular);
        material.SetShaderParameter("original_tint_mask",tint);
        material.SetShaderParameter("source_tint_debug_channel",-1);
        if(palette is ClothingPalette dyes)
        {
            material.SetShaderParameter("use_source_palette",true);
            material.SetShaderParameter("source_primary_tint",dyes.Primary);
            material.SetShaderParameter("source_secondary_tint",dyes.Secondary);
            material.SetShaderParameter("source_accent_tint",dyes.Accent);
        }
        return material;
    }

    internal Material? LoadMaterial(uint meshId) =>
        CreateMaterial(SourceMapping(meshId));

    internal Material? LoadAppearanceMaterial(uint appearanceId,uint meshId) =>
        CreateMaterial(AppearanceMapping(appearanceId,meshId));

    private Material? CreateMaterial(Mapping? mapping)
    {
        if(mapping==null)return null;
        Texture2D? diffuse=mapping.Diffuse!=0?GetTexture(mapping.Diffuse,_diffuse,false):null;
        Texture2D? normal=mapping.Normal!=0?GetTexture(mapping.Normal,_normal,true):null;
        Texture2D? specular=mapping.Specular!=0?GetTexture(mapping.Specular,_specular,false):null;
        if(diffuse==null)return null;
        if(normal!=null &&
           (normal.GetWidth()!=diffuse.GetWidth()||
            normal.GetHeight()!=diffuse.GetHeight()))
        {
            GD.PushWarning($"ESO mesh 0x{mapping.MeshId:X8}: "+
                "discarding unmatched original normal-map dimensions");
            normal=null;
        }
        if(specular!=null &&
           (specular.GetWidth()!=diffuse.GetWidth()||
            specular.GetHeight()!=diffuse.GetHeight()))
        {
            GD.PushWarning($"ESO mesh 0x{mapping.MeshId:X8}: "+
                "discarding unmatched original specular-map dimensions");
            specular=null;
        }
        if(specular!=null)
        {
            _diagnosticSpecularShader??=new Shader{Code=SourceSpecularShader};
            var shaderMaterial=new ShaderMaterial{Shader=_diagnosticSpecularShader};
            shaderMaterial.SetShaderParameter("original_diffuse",diffuse);
            shaderMaterial.SetShaderParameter("original_normal",normal??diffuse);
            shaderMaterial.SetShaderParameter("original_specular",specular);
            shaderMaterial.SetShaderParameter("has_original_normal",normal!=null);
            return shaderMaterial;
        }
        var material=new StandardMaterial3D
        {
            AlbedoColor=Colors.White,AlbedoTexture=diffuse,
            Roughness=0.78f,CullMode=BaseMaterial3D.CullModeEnum.Disabled,
        };
        if(normal!=null)
        {
            material.NormalEnabled=true;
            material.NormalTexture=normal;
            material.NormalScale=1f;
        }
        return material;
    }

    private Texture2D? GetTexture(uint id,Dictionary<uint,Texture2D?> cache,bool normal)
    {
        if(cache.TryGetValue(id,out var value))return value;
        if(cache.Count>=256)return null;
        try
        {
            using var img=ReadOriginalDds(id);
            if(img==null){cache.Add(id,null);return null;}
            if(!normal)
            {
                if (!img.HasMipmaps()) img.GenerateMipmaps();
                var tex=ImageTexture.CreateFromImage(img);
                cache.Add(id,tex);
                return tex;
            }
            using var normalImage=UnpackOriginalNormal(img);
            normalImage.GenerateMipmaps();
            var texture=ImageTexture.CreateFromImage(normalImage);
            cache.Add(id,texture);
            return texture;
        }
        catch(Exception e) when(e is IOException or InvalidDataException or OverflowException or ArgumentException)
        {
            GD.PushWarning($"Original DDS {id:X8} unavailable: {e.Message}");
            cache[id]=null;
            return null;
        }
    }

    private static Image UnpackOriginalNormal(Image image)
    {
        int width=image.GetWidth(),height=image.GetHeight();
        byte[] source=image.GetData();
        int size=checked(width*height*4);
        if(source.Length<size)throw new InvalidDataException("Original DDS normal stream truncated");
        // ESO creature normal textures use X in alpha and Y in green.
        // Reject dark specular maps that happen to sit next to a model.
        long green=0,alpha=0;
        int count=0;
        int stride=Math.Max(1,(width*height)/4096);
        for(int pixel=0;pixel<width*height;pixel+=stride)
        {
            int offset=pixel*4;
            green+=source[offset+1];
            alpha+=source[offset+3];
            count++;
        }
        float meanGreen=green/(255f*count);
        float meanAlpha=alpha/(255f*count);
        if(meanGreen is <0.28f or >0.73f || meanAlpha is <0.28f or >0.73f)
            throw new InvalidDataException(
                $"Expected ESO packed-normal G/A channels; measured G={meanGreen:F2}, A={meanAlpha:F2}");
        byte[] converted=new byte[size];
        // Original ESO ZoCommon.fxh: normal X in alpha, Y in green.
        // Reconstruct positive tangent-space Z for Godot's normal map.
        for(int p=0;p<size;p+=4)
        {
            float x=source[p+3]/127.5f-1f;
            float y=source[p+1]/127.5f-1f;
            float z=MathF.Sqrt(MathF.Max(0,1-x*x-y*y));
            converted[p]=source[p+3];
            converted[p+1]=source[p+1];
            converted[p+2]=(byte)Math.Clamp((int)MathF.Round((z*0.5f+0.5f)*255f),0,255);
            converted[p+3]=255;
        }
        return Image.CreateFromData(width,height,false,Image.Format.Rgba8,converted);
    }

    private Image? ReadOriginalDds(uint id)
    {
        var record=_archive.FindId(id).FirstOrDefault(x=>
            _archive.GetIdIndexFields(x.Ordinal).Flags==0 &&
            x.UncompressedSize is >=128 and <=20_000_000);
        if(record.UncompressedSize==0)return null;
        byte[] bytes=_archive.ReadDecoded(record,_oodle);
        if(bytes.Length<128 || BinaryPrimitives.ReadUInt32LittleEndian(bytes)!=0x20534444u)
            return null;
        uint width=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(16,4));
        uint height=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(12,4));
        uint codec=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(84,4));
        int block=codec switch
        {
            0x31545844u=>8,  // BC1 / DXT1
            0x33545844u=>16, // BC2 / DXT3
            0x35545844u=>16, // BC3 / DXT5
            _=>0
        };
        if(width is <4 or >4096||height is <4 or >4096)
            return null;
        // The original hair tint masks are uncompressed 32-bit BGRA DDS.
        // Permit only that well-specified source pixel format, not arbitrary
        // DDS data mislabeled as an uncompressed image.
        if(block==0 && (codec!=0||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(80,4))!=0x41u||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(88,4))!=32u||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(92,4))!=0x00FF0000u||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(96,4))!=0x0000FF00u||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(100,4))!=0x000000FFu||
           BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(104,4))!=0xFF000000u))
            return null;
        uint linearSize=block==0?checked(width*height*4u):
            checked(((width+3u)/4u)*((height+3u)/4u)*(uint)block);
        if(bytes.Length<128+linearSize)return null;
        uint flags=BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(8,4));
        // ESO sometimes stores nonstandard pitch/linear-size fields. Patch
        // only a private in-memory copy, preserving the installed source.
        if(block!=0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8,4),
                (flags|0x80000u)&~0x8u);
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20,4),linearSize);
        }
        var image=new Image();
        if(image.LoadDdsFromBuffer(bytes)!=Error.Ok||image.IsEmpty())
        {image.Dispose();return null;}
        if(image.IsCompressed()&&image.Decompress()!=Error.Ok)
        {image.Dispose();return null;}
        image.Convert(Image.Format.Rgba8);
        return image;
    }

    public void Dispose()
    {
        foreach (var tile in _vulkhelBodyTiles.Values) tile?.Dispose();
        _vulkhelBodyTiles.Clear();
        _oodle.Dispose();
        _archive.Dispose();
    }
}
