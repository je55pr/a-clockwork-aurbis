using System;
using System.Collections.Generic;
using System.IO;
using Godot;

namespace EsoTest;

internal static class SkinnedHumanoidAssembly
{
    internal sealed record Result(Skeleton3D Skeleton, MeshInstance3D[] Instances,
        Aabb Bounds, int UniqueBones, int SharedReferences);

    /// <summary>
    /// Assemble meshes loaded with their corresponding source rig's vertex influences.
    /// The returned skeleton owns the ordered instances and is ready to add to a scene.
    /// </summary>
    internal static Result Build(IReadOnlyList<EsoSourceRig> rigs, IReadOnlyList<ArrayMesh> meshes,
        string meshNamePrefix = "", Material? material = null)
    {
        if (rigs.Count != meshes.Count)
            throw new ArgumentException("Each rig requires its corresponding skinned mesh", nameof(meshes));

        const Mesh.ArrayFormat required = Mesh.ArrayFormat.FormatBones | Mesh.ArrayFormat.FormatWeights;
        for (int i = 0; i < meshes.Count; i++)
        {
            var mesh = meshes[i];
            int surfaceCount = mesh.GetSurfaceCount();
            if (surfaceCount == 0)
                throw new InvalidDataException($"Skinned mesh {rigs[i].MeshName} has no surfaces");
            for (int surface = 0; surface < surfaceCount; surface++)
            {
                var format = (Mesh.ArrayFormat)mesh.SurfaceGetFormat(surface);
                if ((format & required) != required ||
                    mesh.SurfaceGetArrayLen(surface) != rigs[i].VertexCount)
                    throw new InvalidDataException($"Skinned mesh {rigs[i].MeshName} does not match its rig");
            }
        }

        var merged = EsoSourceRig.BuildIdenticalRestAssembly(rigs);
        try
        {
            var instances = new MeshInstance3D[meshes.Count];
            var bounds = meshes[0].GetAabb();
            for (int i = 0; i < meshes.Count; i++)
            {
                var instance = new MeshInstance3D
                {
                    Name = meshNamePrefix + rigs[i].MeshName,
                    Mesh = meshes[i],
                    Skin = merged.Skins[i],
                    Skeleton = new NodePath(".."),
                    MaterialOverride = material
                };
                merged.Skeleton.AddChild(instance);
                instances[i] = instance;
                bounds = bounds.Merge(meshes[i].GetAabb());
            }
            return new Result(merged.Skeleton, instances, bounds, merged.UniqueBones, merged.SharedReferences);
        }
        catch
        {
            merged.Skeleton.Free();
            throw;
        }
    }
}
