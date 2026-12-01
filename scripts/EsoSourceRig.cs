using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;

namespace EsoTest;

/// <summary>
/// Godot-side reader for verified, original ESO GR2 skeletal data exported
/// by ModelGeometry --inspect-rig. The proprietary asset data lives only
/// under .research. This class never loads Granny/Oodle DLLs into Godot.
/// A skin's vertex indices address the source mesh's BINDING TABLE, not
/// the skeleton's bone order. Inverse-world matrices provide true bind poses.
/// </summary>
internal sealed class EsoSourceRig
{
    internal sealed record Bone(string Name,int Parent,Transform3D InverseWorld);
    internal readonly string MeshName;
    internal readonly IReadOnlyList<Bone> Bones;
    internal readonly string[] BindingNames;
    internal readonly int[] Indices;
    internal readonly float[] Weights;
    internal int VertexCount => Indices.Length/4;

    private EsoSourceRig(string meshName,IReadOnlyList<Bone> bones,
        string[] bindings,int[] indices,float[] weights)
    {
        MeshName=meshName;Bones=bones;BindingNames=bindings;
        Indices=indices;Weights=weights;
    }

    internal static Transform3D ReadMatrix(JsonElement element)
    {
        var m=element.EnumerateArray().Select(x=>x.GetSingle()).ToArray();
        if(m.Length!=16 || m.Any(x=>!float.IsFinite(x)))
            throw new InvalidDataException("Invalid source inverse-world matrix");
        if(Math.Abs(m[3])+Math.Abs(m[7])+Math.Abs(m[11])>0.0005f ||
            Math.Abs(m[15]-1)>0.0005f)
            throw new InvalidDataException("Source inverse-world matrix is not affine");
        var basis=new Basis(new Vector3(m[0],m[1],m[2]),
            new Vector3(m[4],m[5],m[6]),
            new Vector3(m[8],m[9],m[10]));
        if(Math.Abs(basis.Determinant())<0.000001f)
            throw new InvalidDataException("Singular source bind matrix");
        return new Transform3D(basis,new Vector3(m[12],m[13],m[14]));
    }

    internal static EsoSourceRig Read(string path, bool worldDeltaSkin = false)
    {
        if(new FileInfo(path).Length is <100 or >8_000_000)
            throw new InvalidDataException("Source rig cache size out of range");
        // Historical local source metadata may be UTF-16 from Windows
        // PowerShell redirection, while new extracts are UTF-8. Preserve
        // the original numeric JSON values in either encoding.
        using var document=JsonDocument.Parse(File.ReadAllText(path));
        var root=document.RootElement;
        var rigMeshes=root.GetProperty("RigMeshes");
        var skeletons=root.GetProperty("RigSkeletons");
        if(rigMeshes.GetArrayLength()!=1 || skeletons.GetArrayLength()!=1)
            throw new InvalidDataException("Expected a single source mesh and skeleton");
        return ReadElements(rigMeshes[0],skeletons[0],worldDeltaSkin);
    }

    /// <summary>
    /// Some ORIGINAL ESO meshes intentionally contain no embedded skeleton:
    /// their binding names are resolved against a separately archived model.
    /// This path accepts only exact source binding names from the original
    /// target skeleton. It never infers/renames an incompatible joint.
    /// Native Granny binding must also be checked separately.
    /// </summary>
    internal static EsoSourceRig ReadExternal(string meshPath,string skeletonPath)
    {
        foreach(string path in new[]{meshPath,skeletonPath})
            if(new FileInfo(path).Length is <100 or >9_000_000)
                throw new InvalidDataException("External GR2 record size invalid");
        // Research GR2 skeleton catalogue may have been redirected using
        // UTF-16 PowerShell; ReadAllText honors either source encoding.
        using var model=JsonDocument.Parse(File.ReadAllText(meshPath));
        using var rig=JsonDocument.Parse(File.ReadAllText(skeletonPath));
        var meshes=model.RootElement.GetProperty("RigMeshes");
        var embedded=model.RootElement.GetProperty("RigSkeletons");
        var targets=rig.RootElement.GetProperty("RigSkeletons");
        if(meshes.GetArrayLength()!=1||embedded.GetArrayLength()!=0||
           targets.GetArrayLength()!=1 ||
           targets[0].GetProperty("Name").GetString()!="GrannyRootBone")
            throw new InvalidDataException(
                "External mesh/skeleton must be original single-mesh + standalone humanoid rig");
        return ReadElements(meshes[0],targets[0]);
    }

    private static EsoSourceRig ReadElements(JsonElement mesh,JsonElement skeleton,bool worldDeltaSkin=false)
    {
        var bones=new List<Bone>();
        foreach(var bone in skeleton.GetProperty("Bones").EnumerateArray())
        {
            if(bones.Count>=(worldDeltaSkin?512:256))throw new InvalidDataException("Too many bones");
            int parent=bone.GetProperty("Parent").GetInt32();
            if(parent>=bones.Count || parent< -1)
                throw new InvalidDataException("Invalid source bone parent ordering");
            string name=bone.GetProperty("Name").GetString()??"";
            if(name.Length==0 || bones.Any(b=>b.Name==name))
                throw new InvalidDataException("Duplicate/empty source bone");
            bones.Add(new Bone(name,parent,
                ReadMatrix(bone.GetProperty("InverseWorld"))));
        }
        var names=mesh.GetProperty("BindingNames")
            .EnumerateArray().Select(x=>x.GetString()??"").ToArray();
        // Some clothing sources have a partial embedded rig. A world-delta
        // skin resolves named controls across parts without using their rests.
        if(names.Length is <1 or >256 || names.Any(string.IsNullOrEmpty) ||
            (!worldDeltaSkin && names.Any(name=>!bones.Any(b=>b.Name==name))))
            throw new InvalidDataException("Source mesh binding not in skeleton");
        int vertices=mesh.GetProperty("Vertices").GetArrayLength();
        if(vertices is <3 or >100000)
            throw new InvalidDataException("Source vertex count outside supported range");
        var indices=new int[vertices*4];
        var weights=new float[vertices*4];
        int v=0;
        foreach(var vertex in mesh.GetProperty("Vertices").EnumerateArray())
        {
            var ids=vertex.GetProperty("Indices").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
            var values=vertex.GetProperty("Weights").EnumerateArray().Select(x=>x.GetSingle()).ToArray();
            if(ids.Length!=4 || values.Length!=4)
                throw new InvalidDataException("Expected 4 source bone influences");
            float sum=0;
            for(int k=0;k<4;k++)
            {
                if(ids[k]<0 || ids[k]>=names.Length ||
                    !float.IsFinite(values[k]) || values[k]<0 || values[k]>1.01f)
                    throw new InvalidDataException("Invalid source vertex bone influence");
                indices[v*4+k]=ids[k];weights[v*4+k]=values[k];
                sum+=values[k];
            }
            if(Math.Abs(sum-1)>0.03f)
                throw new InvalidDataException("Non-normalized vertex bone weights");
            v++;
        }
        return new EsoSourceRig(mesh.GetProperty("Name").GetString()??"",
            bones,names,indices,weights);
    }

    /// <summary>
    /// Reconstruct one source customization rest skeleton from multiple
    /// original ESO body pieces, but ONLY if all overlapping bone names
    /// have identical source parents AND inverse-world rest matrices.
    /// This does not bridge to the different animated GrannyRootBone rig.
    /// </summary>
    internal static (Skeleton3D Skeleton,Skin[] Skins,int UniqueBones,int SharedReferences)
        BuildIdenticalRestAssembly(IReadOnlyList<EsoSourceRig> parts)
    {
        if(parts.Count is <2 or >24)
            throw new ArgumentException("Expected a bounded original body-part family");

        var names=new List<string>();
        var parents=new List<string?>();
        var inverse=new List<Transform3D>();
        var indices=new Dictionary<string,int>(StringComparer.Ordinal);
        int shared=0;

        static float MatrixDelta(Transform3D a,Transform3D b)
        {
            float error=Math.Max(Math.Abs(a.Origin.X-b.Origin.X),
                Math.Max(Math.Abs(a.Origin.Y-b.Origin.Y),
                    Math.Abs(a.Origin.Z-b.Origin.Z)));
            for(int col=0;col<3;col++)
            {
                Vector3 x=a.Basis[col],y=b.Basis[col];
                error=Math.Max(error,Math.Abs(x.X-y.X));
                error=Math.Max(error,Math.Abs(x.Y-y.Y));
                error=Math.Max(error,Math.Abs(x.Z-y.Z));
            }
            return error;
        }

        foreach(EsoSourceRig part in parts)
        {
            foreach(var bone in part.Bones)
            {
                string? parent=bone.Parent<0?null:part.Bones[bone.Parent].Name;
                if(indices.TryGetValue(bone.Name,out int existing))
                {
                    if(parents[existing]!=parent)
                        throw new InvalidDataException(
                            $"Source customization parent disagreement on {bone.Name}");
                    float error=MatrixDelta(inverse[existing],bone.InverseWorld);
                    if(error>0.00001f)
                        throw new InvalidDataException(
                            $"Source customization inverse-rest disagreement on {bone.Name}: {error:F8}");
                    shared++;
                    continue;
                }
                if(parent!=null&&!indices.ContainsKey(parent))
                    throw new InvalidDataException(
                        $"Original subset skeleton's parent missing before {bone.Name}");
                indices.Add(bone.Name,names.Count);
                names.Add(bone.Name);
                parents.Add(parent);
                inverse.Add(bone.InverseWorld);
                if(names.Count>256)
                    throw new InvalidDataException("Source customization skeleton exceeds 256 bones");
            }
        }

        var skeleton=new Skeleton3D{Name="OriginalMergedCustomizationSkeleton"};
        var world=inverse.Select(x=>x.AffineInverse()).ToArray();
        for(int i=0;i<names.Count;i++)
        {
            skeleton.AddBone(names[i]);
            int parent=parents[i]==null?-1:indices[parents[i]!];
            if(parent>=i)
                throw new InvalidDataException("Merged source skeleton order is not topological");
            if(parent>=0)skeleton.SetBoneParent(i,parent);
            skeleton.SetBoneRest(i,parent<0
                ?world[i]:world[parent].AffineInverse()*world[i]);
        }
        skeleton.ResetBonePoses();

        for(int i=0;i<names.Count;i++)
        {
            var reconstructed=skeleton.GetBoneGlobalPose(i).AffineInverse();
            if(MatrixDelta(reconstructed,inverse[i])>0.0001f)
                throw new InvalidDataException(
                    $"Merged original customization rest drifted for {names[i]}");
        }
        var skins=new Skin[parts.Count];
        for(int i=0;i<parts.Count;i++)
        {
            var skin=new Skin();
            foreach(string name in parts[i].BindingNames)
            {
                if(!indices.TryGetValue(name,out int target))
                    throw new InvalidDataException($"Original skin bind missing: {name}");
                skin.AddBind(target,inverse[target]);
            }
            skins[i]=skin;
        }
        return (skeleton,skins,names.Count,shared);
    }

    internal void AddInfluences(Godot.Collections.Array arrays,int vertices)
    {
        if(vertices!=VertexCount)
            throw new InvalidDataException($"Source rig {VertexCount} vertices != mesh {vertices}");
        arrays[(int)Mesh.ArrayType.Bones]=Indices;
        arrays[(int)Mesh.ArrayType.Weights]=Weights;
    }

    /// <summary>
    /// Bind a separately-authored original ESO GR2 mesh to another original
    /// CustomizationSkeleton, but ONLY when every named mesh binding has an
    /// exact counterpart and the two ORIGINAL inverse-world bind matrices
    /// agree. This is not a name-similarity heuristic or rest-pose retarget.
    /// Both sources must have been verified separately with native Granny.
    /// </summary>
    internal Skin BindToIdenticalSourceRest(EsoSourceRig target,float tolerance=0.00001f)
    {
        if(tolerance<=0||tolerance>0.00001f)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        var result=new Skin();
        foreach(string name in BindingNames)
        {
            int srcIndex=-1,targetIndex=-1;
            for(int i=0;i<Bones.Count;i++)
                if(Bones[i].Name==name){srcIndex=i;break;}
            for(int i=0;i<target.Bones.Count;i++)
                if(target.Bones[i].Name==name){targetIndex=i;break;}
            if(srcIndex<0||targetIndex<0)
                throw new InvalidDataException(
                    $"Original source binding {name} missing from matching head rig");
            var from=Bones[srcIndex].InverseWorld;
            var to=target.Bones[targetIndex].InverseWorld;
            float mismatch=Math.Max(Math.Abs(from.Origin.X-to.Origin.X),
                Math.Max(Math.Abs(from.Origin.Y-to.Origin.Y),
                    Math.Abs(from.Origin.Z-to.Origin.Z)));
            for(int axis=0;axis<3;axis++)
            {
                Vector3 a=from.Basis[axis],b=to.Basis[axis];
                mismatch=Math.Max(mismatch,Math.Max(Math.Abs(a.X-b.X),
                    Math.Max(Math.Abs(a.Y-b.Y),Math.Abs(a.Z-b.Z))));
            }
            if(mismatch>tolerance)
                throw new InvalidDataException(
                    $"Original ESO source rest mismatch for {name}: {mismatch:F8}");
            result.AddBind(targetIndex,from);
        }
        if(result.GetBindCount()!=BindingNames.Length)
            throw new InvalidDataException("Original matching source skin incomplete");
        return result;
    }

    /// <summary>
    /// Attach an original source accessory to an already merged customization
    /// skeleton ONLY if every source binding name and inverse-world rest
    /// matrix matches its bone exactly. Never remap anatomy by approximation.
    /// </summary>
    internal Skin BindToMergedSourceRest(Skeleton3D skeleton,float tolerance=0.00001f)
    {
        if(tolerance<=0||tolerance>0.00001f)
            throw new ArgumentOutOfRangeException(nameof(tolerance));
        var result=new Skin();
        foreach(string name in BindingNames)
        {
            int target=skeleton.FindBone(name);
            int source=-1;
            for(int i=0;i<Bones.Count;i++)
                if(Bones[i].Name==name){source=i;break;}
            if(source<0||target<0)
                throw new InvalidDataException(
                    $"Original accessory skin {name} absent from merged source anatomy");
            Transform3D original=Bones[source].InverseWorld;
            // An accessory can be attached while the character is animated.
            // Its inverse bind must match the authored rest, which the pose does not change.
            Transform3D merged=skeleton.GetBoneGlobalRest(target).AffineInverse();
            float error=Math.Max(Math.Abs(original.Origin.X-merged.Origin.X),
                Math.Max(Math.Abs(original.Origin.Y-merged.Origin.Y),
                    Math.Abs(original.Origin.Z-merged.Origin.Z)));
            for(int axis=0;axis<3;axis++)
            {
                Vector3 a=original.Basis[axis],b=merged.Basis[axis];
                error=Math.Max(error,Math.Abs(a.X-b.X));
                error=Math.Max(error,Math.Abs(a.Y-b.Y));
                error=Math.Max(error,Math.Abs(a.Z-b.Z));
            }
            if(error>tolerance)
                throw new InvalidDataException(
                    $"Original accessory rest mismatch for {name}: {error:F8}");
            result.AddBind(target,original);
        }
        if(result.GetBindCount()!=BindingNames.Length)
            throw new InvalidDataException("Original accessory skin incomplete");
        return result;
    }

    internal (Skeleton3D Skeleton,Skin Skin) BuildSkeleton()
    {
        var skeleton=new Skeleton3D{Name="ESOCustomizationRig"};
        // Godot computes bone rest locally. Granny supplies one inverse-world
        // transform per bone; compose local rest relative to its source parent.
        var world=Bones.Select(b=>b.InverseWorld.AffineInverse()).ToArray();
        for(int i=0;i<Bones.Count;i++)
        {
            skeleton.AddBone(Bones[i].Name);
            int parent=Bones[i].Parent;
            if(parent>=0)skeleton.SetBoneParent(i,parent);
            skeleton.SetBoneRest(i,parent<0
                ? world[i] : world[parent].AffineInverse()*world[i]);
        }
        // Setting bone rests alone does not initialize Godot's editable pose.
        // Without this reset, GPU skinning applies inverse binds against an
        // identity pose and collapses character geometry toward the origin.
        skeleton.ResetBonePoses();
        for(int i=0;i<Bones.Count;i++)
        {
            var bindTest=skeleton.GetBoneGlobalPose(i)*Bones[i].InverseWorld;
            if(bindTest.Origin.Length()>0.002f ||
               !bindTest.Basis.IsEqualApprox(Basis.Identity))
                throw new InvalidDataException($"Source rest/bind mismatch at {Bones[i].Name}");
        }
        var skin=new Skin();
        for(int i=0;i<BindingNames.Length;i++)
        {
            int boneIndex=-1;
            for(int b=0;b<Bones.Count;b++)
                if(Bones[b].Name==BindingNames[i]){boneIndex=b;break;}
            if(boneIndex<0)throw new InvalidDataException("Unmatched source binding");
            // Skin indices match local source GR2 binding indices.
            skin.AddBind(boneIndex,Bones[boneIndex].InverseWorld);
        }
        return (skeleton,skin);
    }
}
