using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace EsoTest;

/// <summary>
/// Resolves original appearance-slot mesh/material pairs (depot category 88)
/// and their archived texture IDs (category 80). Base slots can specify a body
/// selector instead of a mesh ID, which resolves through category 294.
/// </summary>
internal sealed class EsoAppearanceMaterials
{
    internal readonly record struct Material(
        uint Id, uint Diffuse, uint Normal, uint Specular, uint Tint);

    private const uint MaterialCategory = 80;
    private const uint AppearanceCategory = 88;
    private const uint BodyShapeCategory = 294;
    private const int MaterialRowSize = 42;
    private const int AppearanceHeaderSize = 29;
    private const int AppearanceSlotSize = 55;
    private const int MaxSlots = 64;
    private const uint MissingId = uint.MaxValue;
    private readonly record struct BodyShapes(uint First, uint Second);

    private readonly Dictionary<(uint Appearance, uint Mesh), Material?> _resolved = new();
    private readonly Dictionary<(uint Appearance, uint Part, int Variant), Material?> _slotMaterials = new();
    private readonly Dictionary<(uint Appearance, uint Part), bool> _emptyBodySlots = new();

    internal EsoAppearanceMaterials(EsoArchive archive, OodleDecoder decoder)
    {
        var materialTable = ReadTable(archive, decoder, MaterialCategory);
        var materials = new Dictionary<uint, Material>(materialTable.Entries.Count);
        for (int i = 0; i < materialTable.Entries.Count; i++)
        {
            ReadOnlySpan<byte> row = materialTable.ReadEntry(i);
            if (row.Length != MaterialRowSize)
                throw new InvalidDataException("Unexpected ESO appearance material row size.");

            uint id = ReadId(row, 0);
            if (id is 0 or MissingId) continue;
            var material = new Material(id, ReadId(row, 25), ReadId(row, 29),
                ReadId(row, 33), ReadId(row, 37));
            if (!materials.TryAdd(id, material) && materials[id] != material)
                throw new InvalidDataException($"Conflicting ESO material definitions for {id}.");
        }

        var bodyShapes = ReadBodyShapes(archive, decoder);
        var appearanceTable = ReadTable(archive, decoder, AppearanceCategory);
        for (int i = 0; i < appearanceTable.Entries.Count; i++)
        {
            ReadOnlySpan<byte> row = appearanceTable.ReadEntry(i);
            if (row.Length < AppearanceHeaderSize) continue;
            uint appearance = ReadId(row, 0);
            uint count = ReadId(row, 25);
            if (appearance is 0 or MissingId || count > MaxSlots ||
                AppearanceHeaderSize + count * AppearanceSlotSize > row.Length)
                continue;

            for (int j = 0; j < count; j++)
            {
                var slot = row.Slice(AppearanceHeaderSize + j * AppearanceSlotSize,
                    AppearanceSlotSize);
                uint part = ReadId(slot, 0);
                if (part > 100) continue;
                uint first = ReadId(slot, 16), second = ReadId(slot, 20);
                uint selector = ReadId(slot, 8), alternate = ReadId(slot, 12);
                if (IsBasePart(part))
                {
                    bool empty = first == 0 && second == 0 && selector == MissingId &&
                        alternate == MissingId && ReadId(slot, 4) == MissingId;
                    var key = (appearance, part);
                    _emptyBodySlots[key] = empty &&
                        (!_emptyBodySlots.TryGetValue(key, out bool older) || older);
                }
                // An explicit source mesh takes precedence. Base body rows use
                // the primary selector only when no alternate selector is present.
                if (alternate == MissingId && bodyShapes.TryGetValue((part, selector), out var shaped))
                {
                    if (first == 0) first = shaped.First;
                    if (second == 0) second = shaped.Second;
                }
                uint firstMaterial = ReadId(slot, 24), secondMaterial = ReadId(slot, 28);
                AddPair(appearance, first, firstMaterial, materials);
                AddPair(appearance, second, secondMaterial, materials);
                AddSlotMaterial(appearance, part, 0, firstMaterial, materials);
                AddSlotMaterial(appearance, part, 1, secondMaterial, materials);
            }
        }

        if (_resolved.Count == 0)
            throw new InvalidDataException("No ESO appearance material references were read.");
    }

    internal Material? Find(uint appearance, uint mesh) =>
        _resolved.TryGetValue((appearance, mesh), out var material) ? material : null;

    internal Material? FindSlot(uint appearance, uint part, int variant) =>
        _slotMaterials.TryGetValue((appearance, part, variant), out var material) ? material : null;

    // An absent record or a present but unsupported selector is not an empty slot.
    internal bool HasEmptyBodySlot(uint appearance, uint part) =>
        _emptyBodySlots.TryGetValue((appearance, part), out bool empty) && empty;

    private static bool IsBasePart(uint part) => part is 0 or 1 or 5 or 7 or 10 or 11 or 16 or 31;

    private static Dictionary<(uint Part, uint Selector), BodyShapes> ReadBodyShapes(
        EsoArchive archive, OodleDecoder decoder)
    {
        const int headerSize = 29;
        const int bodyShapeSize = 20;
        var result = new Dictionary<(uint Part, uint Selector), BodyShapes>();
        var table = ReadTable(archive, decoder, BodyShapeCategory);
        if (table.Entries.Count != 1)
            throw new InvalidDataException("Unexpected ESO body shape table.");
        ReadOnlySpan<byte> row = table.ReadEntry(0);
        if (row.Length < headerSize)
            throw new InvalidDataException("Truncated ESO body shape table.");
        uint count = ReadId(row, 25);
        if (count > (row.Length - headerSize) / bodyShapeSize)
            throw new InvalidDataException("Invalid ESO body shape count.");
        for (int i = 0; i < count; i++)
        {
            var shape = row.Slice(headerSize + i * bodyShapeSize, bodyShapeSize);
            uint part = ReadId(shape, 0);
            // These are the body slots validated against native mesh families.
            if (!IsBasePart(part)) continue;
            var key = (part, ReadId(shape, 4));
            var value = new BodyShapes(ReadId(shape, 8), ReadId(shape, 12));
            if (!result.TryAdd(key, value) && result[key] != value)
                throw new InvalidDataException($"Conflicting ESO body shapes for {key}.");
        }
        return result;
    }

    private void AddPair(uint appearance, uint mesh, uint materialId,
        Dictionary<uint, Material> materials)
    {
        if (mesh is 0 or MissingId || materialId is 0 or MissingId)
            return;

        Material? material = materials.TryGetValue(materialId, out var resolved)
            ? resolved : null;
        var key = (appearance, mesh);
        if (!_resolved.TryAdd(key, material) && _resolved[key] != material)
            _resolved[key] = null;
    }

    private void AddSlotMaterial(uint appearance, uint part, int variant, uint id,
        Dictionary<uint, Material> materials)
    {
        if (!materials.TryGetValue(id, out var material)) return;
        var key = (appearance, part, variant);
        if (!_slotMaterials.TryAdd(key, material) && _slotMaterials[key] != material)
            _slotMaterials[key] = null;
    }

    private static DepotMetadataContainer ReadTable(EsoArchive archive,
        OodleDecoder decoder, uint category)
    {
        var record = archive.FindId(category)
            .Where(r => archive.GetIdIndexFields(r.Ordinal) == (0, 0x6000))
            .OrderByDescending(r => r.Ordinal)
            .FirstOrDefault();
        if (record.UncompressedSize == 0)
            throw new InvalidDataException($"Original ESO depot category {category} is missing.");
        byte[] data = archive.ReadDecoded(record, decoder);
        return DepotMetadataContainer.Parse(data, data.Length);
    }

    private static uint ReadId(ReadOnlySpan<byte> row, int offset) =>
        BinaryPrimitives.ReadUInt32BigEndian(row.Slice(offset, sizeof(uint)));
}
