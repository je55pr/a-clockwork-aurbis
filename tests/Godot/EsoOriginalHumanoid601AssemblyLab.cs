using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Godot;
using Process=System.Diagnostics.Process;

namespace EsoTest;

/// <summary>
/// The eight-piece ESO 601 assembly, with its source rest as the reference
/// and an optional Godot retarget of the original GEN_Walk animation.
/// </summary>
public partial class EsoOriginalHumanoid601AssemblyLab:Node3D
{
    private sealed record Part(uint Id,string Name,int Vertices,int BindingCount);
    private static readonly Part[] Parts=
    {
        new(0x001230D9,"ArmsLower_601",90,4),
        new(0x001230DB,"ArmsUpper_601",218,10),
        new(0x001230DD,"Hands_601",554,14),
        new(0x001230DF,"Torso_601",1462,22),
        new(0x001230E1,"Head_601",1443,38),
        new(0x001230E3,"LegsLower_601",230,10),
        new(0x001230E5,"LegsUpper_601",2328,8),
        new(0x001230E7,"Feet_601",426,6)
    };
    // This original female hairstyle binds to Head_601 by all ten names
    // through native Granny and has exactly identical original source rests.
    private static readonly Part OriginalHair=
        new(0x0029A87F,"HAR_F_HU_0343",2491,10);
    private static readonly Part OriginalBelt=
        new(0x001238F9,"Mephala_FEMBelt_A",266,3);
    private static readonly Part OriginalHelmet=
        new(0x00122F51,"Mephala_Helmet_A",1310,18);
    private const uint HairAppearance=13286;
    private const uint BodyAppearance=8343;
    private const int LowerLegPart=5;
    [Export]public bool SelfTest{get;set;}
    [Export]public bool SeparateRobeMotion{get;set;}=true;
    public int OriginalHairVertexCount{get;private set;}
    public int OriginalHairBindCount{get;private set;}
    public bool HasSourceHairMaterial=>_hairSourceMaterial!=null;
    public bool HasSourceBodyMaterial=>_bodySourceMaterial!=null;
    public bool SourceAppearanceActive{get;private set;}=true;
    public bool OriginalHairDdsVisible{get;private set;}=true;
    public bool OriginalHairTintMaskVisible{get;private set;}
    private MeshInstance3D? _hairInstance;
    private ShaderMaterial? _hairSourceMaterial;
    private Material? _hairNeutralMaterial;
    private ShaderMaterial? _bodySourceMaterial;
    private Material? _bodyNeutralMaterial;
    private MeshInstance3D[] _bodyParts=Array.Empty<MeshInstance3D>();
    private Node3D? _accessories;
    private EsoHumanoidHelmetPreview? _helmet;
    public int SourcePartCount{get;private set;}
    public int SourceVertexCount{get;private set;}
    public int MergedBoneCount{get;private set;}
    public int ExactSharedBoneReferences{get;private set;}
    public bool IsOriginalCustomizationRest{get;private set;}
    public bool WalkActive{get;private set;}
    public bool WalkPaused{get;private set;}
    private Skeleton3D? _skeleton;
    private EsoHumanoidWalkRetarget? _walk;
    private EsoHumanoidWalkRetarget? _robeWalk;
    private EsoHumanoidRobePreview? _robe;
    private float _walkTime;
    private Label? _info;
    private Camera3D? _camera;
    private float _yaw=0.17f,_pitch=0.09f,_distance=4.3f;
    private bool _dragging;
    private Vector3 _target=new(0,1.15f,0);
    private static string Root=>ProjectSettings.GlobalizePath("res://");
    private static string Cache=>Path.Combine(Root,".research","npc-rigs");
    private static string Helper=>Path.Combine(Root,"tools","ModelGeometry","bin",
        "Debug","net8.0","ModelGeometry.dll");
    private static string EsoRoot=>System.Environment.GetEnvironmentVariable("ESO_ROOT")??
        @"C:\ESO\The Elder Scrolls Online";
    private static string Granny=>System.Environment.GetEnvironmentVariable("ESO_GRANNY_DLL")??
        Path.Combine(EsoRoot,"game","client","granny2_x64.dll");
    private static string Manifest=>System.Environment.GetEnvironmentVariable("ESO_MNF")??
        Path.Combine(EsoRoot,"depot","eso.mnf");
    private static string Oodle=>OodleDecoder.ResolveLibraryPath(Path.Combine(Root,".research","ooz.dll"))!;

    private static string Extract(string[] args)
    {
        foreach(string path in new[]{Helper,Granny,Manifest,Oodle})
            if(!File.Exists(path))
                throw new FileNotFoundException("Original installed ESO source dependency missing: "+path);
        using var process=new Process();
        process.StartInfo=new ProcessStartInfo("dotnet")
        {
            WorkingDirectory=Root,
            UseShellExecute=false,CreateNoWindow=true,
            RedirectStandardOutput=true,RedirectStandardError=true
        };
        process.StartInfo.ArgumentList.Add(Helper);
        foreach(var arg in args)process.StartInfo.ArgumentList.Add(arg);
        if(!process.Start())
            throw new IOException("Original ESO GR2 extractor did not start");
        var stdout=process.StandardOutput.ReadToEndAsync();
        var stderr=process.StandardError.ReadToEndAsync();
        if(!process.WaitForExit(45000))
        {
            process.Kill(entireProcessTree:true);
            throw new TimeoutException("Original ESO source extraction exceeded timeout");
        }
        string output=stdout.GetAwaiter().GetResult();
        string error=stderr.GetAwaiter().GetResult();
        if(process.ExitCode!=0)
            throw new InvalidDataException(
                "Native original humanoid GR2 extraction failed: "+
                error[..Math.Min(error.Length,500)]);
        return output;
    }

    private static (string Rig,string Mesh) Prepare(Part part)
    {
        Directory.CreateDirectory(Cache);
        string hex=part.Id.ToString("X8");
        string prefix=Path.Combine(Cache,"original-humanoid601-"+hex);
        string rig=prefix+"-rig.json",mesh=prefix+"-mesh.esm";
        if(!File.Exists(rig))
            File.WriteAllText(rig,
                Extract(new[]{"--inspect-rig",Granny,hex,Manifest,Oodle}));
        if(!File.Exists(mesh))
            Extract(new[]{Granny,hex,mesh,Manifest,Oodle});
        return (rig,mesh);
    }

    public override void _Ready()
    {
        try
        {
            var rigs=new List<EsoSourceRig>();
            var meshes=new List<ArrayMesh>();
            foreach(Part part in Parts)
            {
                var (rigPath,meshPath)=Prepare(part);
                var source=EsoSourceRig.Read(rigPath);
                if(source.MeshName!=part.Name||
                   source.VertexCount!=part.Vertices||
                   source.BindingNames.Length!=part.BindingCount||
                   source.Bones.Count is <5 or >150)
                    throw new InvalidDataException(
                        $"Original humanoid 601 body part identity changed: {part.Name}");
                var mesh=EsoHumanoidVisualLayer.LoadMesh(meshPath,part.Name,source);
                if(mesh.GetSurfaceCount()!=1||mesh.SurfaceGetArrayLen(0)!=part.Vertices)
                    throw new InvalidDataException("Original humanoid mesh mismatch: "+part.Name);
                rigs.Add(source);
                meshes.Add(mesh);
                SourcePartCount++;
                SourceVertexCount+=part.Vertices;
            }
            if(SourcePartCount!=8||SourceVertexCount!=6751)
                throw new InvalidDataException("Original eight-piece humanoid incomplete");
            var material=new StandardMaterial3D
            {
                AlbedoColor=new Color("#b7bec4"),
                Roughness=0.85f,
                CullMode=BaseMaterial3D.CullModeEnum.Disabled
            };
            var merged=SkinnedHumanoidAssembly.Build(rigs,meshes,"Original601_",material);
            _bodyNeutralMaterial=material;
            _bodyParts=merged.Instances;
            var skeleton=merged.Skeleton;
            _skeleton=skeleton;
            AddChild(skeleton);
            if(merged.UniqueBones!=110||merged.SharedReferences!=98)
                throw new InvalidDataException(
                    "Original ESO humanoid rest agreement was not reproduced");
            for(int i=0;i<Parts.Length;i++)
                if(merged.Instances[i].Skin?.GetBindCount()!=Parts[i].BindingCount)
                    throw new InvalidDataException("Original humanoid skin mismatch: "+Parts[i].Name);
            MergedBoneCount=merged.UniqueBones;
            ExactSharedBoneReferences=merged.SharedReferences;

            var (hairRigPath,hairMeshPath)=Prepare(OriginalHair);
            string native=Extract(new[]{"--inspect-native-binding",Granny,
                OriginalHair.Id.ToString("X8"),"001230E1",Manifest,Oodle});
            if(!native.Contains("total=10, exact=10, name-differing=0, index-unmapped=0",
                    StringComparison.Ordinal)||
               !native.Contains("COMPATIBLE_SOURCE_RIG:",StringComparison.Ordinal))
                throw new InvalidDataException(
                    "Original Granny rejected Head_601 and HAR_F_HU_0343 binding");
            var sourceHair=EsoSourceRig.Read(hairRigPath);
            if(sourceHair.MeshName!=OriginalHair.Name||
               sourceHair.VertexCount!=OriginalHair.Vertices||
               sourceHair.BindingNames.Length!=OriginalHair.BindingCount)
                throw new InvalidDataException("Original ESO hairstyle source identity changed");
            Skin hairSkin=sourceHair.BindToMergedSourceRest(skeleton);
            ArrayMesh hairMesh=EsoHumanoidVisualLayer.LoadMesh(
                hairMeshPath,OriginalHair.Name,sourceHair);
            if(hairMesh.SurfaceGetArrayLen(0)!=OriginalHair.Vertices ||
               hairSkin.GetBindCount()!=OriginalHair.BindingCount)
                throw new InvalidDataException("Original ESO hair source skin changed");
            using(var textures=new EsoOriginalCreatureTextures(Manifest,Oodle))
            {
                foreach(int part in new[]{0,1,2,3,4,6,7})
                    VerifyBodyMaterial(textures,Parts[part]);
                VerifyBodyMaterial(textures,OriginalBelt);
                VerifyBodyMaterial(textures,OriginalHelmet);
                if(!textures.HasEmptyAppearanceBodySlot(BodyAppearance,10))
                    throw new InvalidDataException("The source appearance no longer disables the lower-leg slot");
                _bodySourceMaterial=textures.LoadAppearanceClothingDiagnostic(BodyAppearance,Parts[3].Id)??
                    throw new InvalidDataException("Original 601 appearance textures could not be decoded");
                var mapping=textures.AppearanceMapping(HairAppearance,OriginalHair.Id);
                if(mapping==null||mapping.Evidence!="source-verified"||
                   mapping.Diffuse!=0x0029A877u||
                   mapping.Normal!=0x0029A879u||
                   mapping.Specular!=0x0029A87Bu||
                   mapping.Tint!=0x0029A87Du)
                    throw new InvalidDataException(
                        "Original hairstyle appearance texture assignment changed");
                _hairSourceMaterial=textures.LoadAppearanceAlphaCutoutMaterial(
                    HairAppearance,OriginalHair.Id)??
                    throw new InvalidDataException(
                        "Original female hair DXT5 diffuse/AG normal/specular could not be decoded");
            }
            _hairNeutralMaterial=new StandardMaterial3D
            {
                AlbedoColor=new Color("#8b919a"),
                Roughness=0.88f,
                CullMode=BaseMaterial3D.CullModeEnum.Disabled
            };
            _hairInstance=new MeshInstance3D
            {
                Name="OriginalHair_0029A87F",
                Mesh=hairMesh,Skin=hairSkin,Skeleton=new NodePath(".."),
                MaterialOverride=_hairSourceMaterial
            };
            skeleton.AddChild(_hairInstance);
            _accessories=new Node3D{Name="OriginalMephalaAccessories"};
            AddChild(_accessories);
            var (beltRig,beltMesh)=ReadAppearancePart(OriginalBelt);
            var belt=new MeshInstance3D
            {
                Name="Original8343Belt",Mesh=beltMesh,Skin=beltRig.BindToMergedSourceRest(skeleton),
                MaterialOverride=_bodySourceMaterial,ExtraCullMargin=0.6f
            };
            _accessories.AddChild(belt);
            belt.Skeleton=belt.GetPathTo(skeleton);
            var (helmetRig,helmetMesh)=ReadAppearancePart(OriginalHelmet);
            _helmet=EsoHumanoidHelmetPreview.Attach(skeleton,helmetRig,helmetMesh,_bodySourceMaterial!);
            ApplyBodyAppearance();
            OriginalHairVertexCount=OriginalHair.Vertices;
            OriginalHairBindCount=hairSkin.GetBindCount();
            IsOriginalCustomizationRest=true;
            GD.Print($"PASS original ESO humanoid 601 complete rest assembly: "+
                $"{SourcePartCount} untouched original meshes, "+
                $"{SourceVertexCount} original vertices, {MergedBoneCount} "+
                $"source bones, {ExactSharedBoneReferences} exact duplicate "+
                $"rest matrices/parent links; {OriginalHairVertexCount} original hair "+
                $"vertices with {OriginalHairBindCount}/{OriginalHairBindCount} native "+
                "head binds. No guessed skeleton conversion.");
            if(SelfTest)
            {
                // Regression against accidentally mixing a different original
                // humanoid face with this native body family. The original
                // Head_600 has incompatible facial inverse-world rests.
                string foreignPath=Path.Combine(Cache,
                    "original-humanoid601-negative-head600-rig.json");
                if(!File.Exists(foreignPath))
                    File.WriteAllText(foreignPath,Extract(new[]{
                        "--inspect-rig",Granny,"001076DD",Manifest,Oodle}));
                var incompatible=EsoSourceRig.Read(foreignPath);
                var mixed=new List<EsoSourceRig>(rigs);
                mixed[4]=incompatible;
                bool correctlyRejected=false;
                try
                {
                    EsoSourceRig.BuildIdenticalRestAssembly(mixed);
                }
                catch(InvalidDataException)
                {
                    correctlyRejected=true;
                }
                if(!correctlyRejected)
                    throw new InvalidDataException(
                        "Incompatible original Head_600 was silently accepted");
                GD.Print("PASS source-rest collision negative: "+
                    "original Head_600 cannot be substituted for Head_601");
                GetTree().Quit(0);
                return;
            }
            SetupDisplay(merged.Bounds);
        }
        catch(Exception e)
        {
            GD.PushError("Original ESO humanoid source-rest assembly failed: "+e);
            GetTree().Quit(1);
        }
    }

    private static void VerifyBodyMaterial(EsoOriginalCreatureTextures textures,Part part)
    {
        var assignment=textures.AppearanceMapping(BodyAppearance,part.Id);
        if(assignment==null||assignment.Evidence!="source-verified"||
           assignment.Diffuse!=0x00123105u||assignment.Normal!=0x00123111u||
           assignment.Specular!=0x00123113u||assignment.Tint!=0x00123115u)
            throw new InvalidDataException("Original Mephala appearance material assignment changed: "+part.Name);
    }

    private static (EsoSourceRig Rig,ArrayMesh Mesh) ReadAppearancePart(Part part)
    {
        var prepared=Prepare(part);
        var rig=EsoSourceRig.Read(prepared.Rig);
        var mesh=EsoHumanoidVisualLayer.LoadMesh(prepared.Mesh,part.Name,rig);
        if(rig.MeshName!=part.Name||rig.VertexCount!=part.Vertices||rig.BindingNames.Length!=part.BindingCount)
            throw new InvalidDataException("Original appearance source identity changed: "+part.Name);
        return (rig,mesh);
    }
    private void SetupDisplay(Aabb bounds)
    {
        AddChild(new WorldEnvironment
        {
            Environment=new Godot.Environment
            {
                BackgroundMode=Godot.Environment.BGMode.Color,
                BackgroundColor=new Color("#1b252d"),
                AmbientLightSource=Godot.Environment.AmbientSource.Color,
                AmbientLightColor=new Color("#ced6da"),
                AmbientLightEnergy=0.85f
            }
        });
        AddChild(new DirectionalLight3D
        {
            RotationDegrees=new Vector3(-35,-22,0),
            LightEnergy=1.4f
        });
        _target=bounds.GetCenter();
        _distance=Math.Max(3.2f,bounds.Size.Length()*1.35f);
        _camera=new Camera3D
        {
            Name="Original601Camera",Current=true,Fov=45
        };
        AddChild(_camera);
        var canvas=new CanvasLayer();
        AddChild(canvas);
        _info=new Label
        {
            Name="Original601Info",
            Position=new Vector2(15,15)
        };
        _info.AddThemeFontSizeOverride("font_size",17);
        canvas.AddChild(_info);
        UpdateInfo();
        UpdateCamera();
    }

    private void UpdateInfo(string? error=null)
    {
        if(_info==null)return;
        string mode=WalkActive?(WalkPaused?"GEN_Walk retarget (paused)":"GEN_Walk retarget"):"Source rest";
        string appearance=SourceAppearanceActive?"Mephala appearance 8343":"Raw body and source hair";
        _info.Text=$"ESO 601 humanoid  |  {mode}\n"+
            $"{appearance}\n"+
            "W: walk / rest   Space: pause   Drag: orbit   Wheel: zoom\n"+
            "B: source outfit / raw body   T: neutral hair   Y: hair tint mask";
        if(error!=null)_info.Text+="\n"+error;
    }

    private void ApplyBodyAppearance()
    {
        for(int part=0;part<_bodyParts.Length;part++)
        {
            // Original appearance 8343 explicitly disables source body slot 10.
            var instance=_bodyParts[part];
            instance.Visible=!SourceAppearanceActive||part!=LowerLegPart;
            instance.MaterialOverride=SourceAppearanceActive&&part!=LowerLegPart
                ?_bodySourceMaterial:_bodyNeutralMaterial;
        }
        if(_accessories!=null)_accessories.Visible=SourceAppearanceActive;
        if(_helmet!=null)_helmet.Instance.Visible=SourceAppearanceActive;
        if(_hairInstance!=null)_hairInstance.Visible=!SourceAppearanceActive;
    }

    private void ToggleWalk()
    {
        if(_skeleton==null)return;
        if(WalkActive)
        {
            _robe?.Hide();
            _skeleton.ResetBonePoses();
            _helmet?.Reset();
            WalkActive=false;
            WalkPaused=false;
            IsOriginalCustomizationRest=true;
            UpdateInfo();
            return;
        }
        try
        {
            if(_walk==null)
            {
                string rig=Path.Combine(Cache,"original-humanoid601-walk-rig.json");
                string poses=Path.Combine(Cache,"original-humanoid601-walk-native.json");
                if(!File.Exists(rig))
                    File.WriteAllText(rig,Extract(new[]{"--inspect-rig",Granny,
                        EsoHumanoidWalkRetarget.SkeletonId,Manifest,Oodle}));
                if(!File.Exists(poses))
                    Extract(new[]{"--sample-native-pose",Granny,EsoHumanoidWalkRetarget.SkeletonId,
                        EsoHumanoidWalkRetarget.AnimationId,Manifest,Oodle,poses,
                        EsoHumanoidWalkRetarget.FrameRate.ToString(System.Globalization.CultureInfo.InvariantCulture)});
                var clip=EsoHumanoidWalkRetarget.LoadClip(rig,poses,EsoHumanoidWalkRetarget.AnimationId);
                if(SeparateRobeMotion)
                {
                    _robe??=new EsoHumanoidRobePreview(_skeleton,
                        _skeleton.GetNode<MeshInstance3D>("Original601_LegsUpper_601"));
                    _robe.Show();
                    _robeWalk=clip.BindSkirt(_robe.Skeleton);
                }
                _walk=clip.Bind(_skeleton);
            }
            _walkTime=0f;
            _walk.Apply(_walkTime);
            _robe?.Show();
            _robeWalk?.Apply(_walkTime);
            _helmet?.Apply();
            WalkActive=true;
            IsOriginalCustomizationRest=false;
            UpdateInfo();
        }
        catch(Exception error)
        {
            _robe?.Hide();
            _skeleton.ResetBonePoses();
            _helmet?.Reset();
            WalkActive=false;
            IsOriginalCustomizationRest=true;
            UpdateInfo("Walk unavailable. See the Godot log.");
            GD.PushError("ESO 601 walk preview failed: "+error);
        }
    }

    public override void _Process(double delta)
    {
        if(!WalkActive||WalkPaused||_walk==null)return;
        _walkTime=Mathf.PosMod(_walkTime+(float)delta,_walk.Duration);
        _walk.Apply(_walkTime);
        _robeWalk?.Apply(_walkTime);
        _helmet?.Apply();
    }

    private void UpdateCamera()
    {
        if(_camera==null)return;
        var vec=new Vector3(Mathf.Sin(_yaw)*Mathf.Cos(_pitch),
            Mathf.Sin(_pitch),Mathf.Cos(_yaw)*Mathf.Cos(_pitch));
        _camera.Position=_target+vec*_distance;
        _camera.LookAt(_target,Vector3.Up);
    }
    public override void _Input(InputEvent evt)
    {
        if(SelfTest)return;
        if(evt is InputEventMouseButton button)
        {
            if(button.ButtonIndex==MouseButton.Left)
                _dragging=button.Pressed;
            if(button.Pressed&&button.ButtonIndex is MouseButton.WheelUp or MouseButton.WheelDown)
            {
                _distance=Mathf.Clamp(_distance*
                    (button.ButtonIndex==MouseButton.WheelUp?0.86f:1.15f),1f,20f);
                UpdateCamera();
            }
        }
        else if(evt is InputEventMouseMotion move && _dragging)
        {
            _yaw+=move.Relative.X*0.004f;
            _pitch=Mathf.Clamp(_pitch-move.Relative.Y*0.004f,-1.1f,1.1f);
            UpdateCamera();
        }
        else if(evt is InputEventKey key&&key.Pressed&&!key.Echo)
        {
            if(key.Keycode==Key.Escape)GetTree().Quit();
            else if(key.Keycode==Key.W)ToggleWalk();
            else if(key.Keycode==Key.B)
            {
                SourceAppearanceActive=!SourceAppearanceActive;
                ApplyBodyAppearance();
                UpdateInfo();
            }
            else if(key.Keycode==Key.Space&&WalkActive)
            {
                WalkPaused=!WalkPaused;
                UpdateInfo();
            }
            else if(key.Keycode==Key.Y && _hairSourceMaterial!=null)
            {
                OriginalHairTintMaskVisible=!OriginalHairTintMaskVisible;
                _hairSourceMaterial.SetShaderParameter("tint_debug_view",
                    OriginalHairTintMaskVisible?1:0);
            }
            else if(key.Keycode==Key.T && _hairInstance!=null)
            {
                OriginalHairDdsVisible=!OriginalHairDdsVisible;
                _hairInstance.MaterialOverride=OriginalHairDdsVisible
                    ?_hairSourceMaterial:_hairNeutralMaterial;
            }
        }
    }
}
