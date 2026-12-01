using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Godot;
using Process = System.Diagnostics.Process;

namespace EsoTest;

/// <summary>
/// First source-backed humanoid visual pass. Eight genuine ESO customization
/// body/hair meshes share their authoring-space bind pose (0..2.3m).
/// No character appearance or animation is inferred from a wiki NPC name.
/// The files and licensed native decoders remain outside the Git repository.
/// </summary>
public partial class EsoHumanoidVisualLayer : Node3D
{
    // These IDs were verified against the installed depot's GR2 mesh names,
    // anatomy bounds, and original bone-weight/indices vertex streams.
    private static readonly uint[][] Parts =
    {
        new uint[] { 0x000DEE23, 0x000DEE5B, 0x000DEE9D, 0x000DEF03,
            0x000DEDDB, 0x000DEDA1, 0x000E2CFF, 0x0009EC43 },
        new uint[] { 0x000DEE25, 0x000DEE5D, 0x000DEE9F, 0x000DEF05,
            0x000DEDDD, 0x000DEDA3, 0x000E2D77, 0x0009FB4D }
    };
    private static readonly string[] Names =
        { "Feet", "Lower legs", "Upper legs", "Torso", "Upper arms", "Lower arms", "Head", "Hair", "Helmet", "Shoulders", "Hands" };
    private const int HandsPart = 10;
    private const uint TownHands = 0x000DAEA9;
    private const uint FemaleTownHands = 0x000D5FB3;
    private const uint FemaleArmouredSleeves = 0x000E3851;
    // Customization shape 8 in depot category 294, male column then female column.
    private const uint ElvenMaleHead = 0x0012A5A3;
    private const uint ElvenFemaleHead = 0x00129B5D;
    private const uint TownHairAppearance = 13286;
    private static readonly (uint Mesh, uint Appearance)[] HairAppearanceMaterials =
    {
        (0x0009EC43, 4548), (0x0009FB4D, 4582), (0x0029B2AF, TownHairAppearance), (0x0029A87F, TownHairAppearance),
        (0x0011F235, 12414), (0x002BAE0D, 14499), (0x002FEF4B, 15435),
        (0x0011F273, 12414), (0x002FD4B9, 15435)
    };
    private static readonly uint[] ElvenMaleHair = { 0x0011F235, 0x002BAE0D, 0x002FEF4B, 0x0029B2AF };
    private static readonly uint[] ElvenFemaleHair = { 0x0011F273, 0x002FD4B9, 0x0029A87F };
    private static readonly (uint Mesh, uint Appearance)[] ArmourAppearanceMaterials =
    {
        (0x0015F6D9, 9120), (0x0015F6DB, 9120), (0x0015F6E5, 9122), (0x0015F6E7, 9122),
        (0x0023F697, 10278), (0x0023F699, 10278), (0x0023F693, 10280), (0x0023F695, 10280)
    };
    private const uint DiplomatAppearance = 13444;
    private static readonly uint[] DiplomatBodyParts =
        { 0x0029DCA5, 0x0029DCA1, 0x0029DC9D, 0x0029DC91, 0x0029DC95, 0x0029DC99, FemaleTownHands };
    // The six CosDaggerfallDip_A_U source materials share dyes 809, 848 and 621.
    private static readonly EsoOriginalCreatureTextures.ClothingPalette DiplomatPalette =
        new(new Color("#455773"), new Color("#735F45"), new Color("#735E45"));
    private static readonly uint[][] HairStyles =
    {
        new uint[] {0x0009EC43,0x0029B6EB,0x0011EEE7,0x0029B2AF},
        new uint[] {0x0009FB4D,0x0029B6ED,0x0011EEE9,0x0029A87F}
    };
    private static readonly string[] SourcePrefixes =
        { "Feet_", "LegsLower_", "LegsUpper_", "Torso_", "ArmsUpper_", "ArmsLower_", "Head_004", "HAR_" };
    private readonly ConcurrentQueue<(uint Id, string Path, string Error)> _prepared = new();
    private readonly Dictionary<uint, ArrayMesh> _meshes = new();
    private readonly Dictionary<uint, string> _geometryPaths = new();
    private readonly List<PopulationSpawnPlanner.Placement> _placements = new();
    private readonly Dictionary<string, JsonElement> _people = new();
    private readonly HashSet<string> _renderedIds = new();
    private (uint Id, EsoRecord Source)[] _source = Array.Empty<(uint, EsoRecord)>();
    private string _root = "";
    private string _manifest = "";
    private string _oodle = "";
    private volatile bool _workerFinished, _stopping;
    private bool _built;
    public bool HasOriginalBodies { get; private set; }
    public int OriginalBodyCount { get; private set; }
    public int SourcePartTypes => _meshes.Count;
    public IReadOnlyList<int> OutfitCounts => _outfitCounts;
    private readonly int[] _outfitCounts=new int[EsoHumanoidWardrobe.KitCount];
    public static uint HeadSourceId(int variant) => Parts[variant][6];
    public bool HasRenderedPerson(string id) => _renderedIds.Contains(id);
    public event Action? Completed;
    private Func<float, float, float?>? _patrolGround;
    private Action<string, Vector3>? _positionChanged;
    private bool _elvenPreview;
    private PopulationSpawnPlanner.Placement[] _motionCandidates = Array.Empty<PopulationSpawnPlanner.Placement>();
    private readonly HashSet<string> _motionCandidateIds = new();
    private readonly HashSet<string> _diplomatResidents = new();
    private readonly Dictionary<string, List<StaticBatch.Slot>> _staticSlots = new();
    private Task<MotionSources>? _motionLoading;
    private Task<CrowdSources>? _crowdLoading;
    private readonly Dictionary<string, List<EsoVulkhelCrowd.Part>> _crowdParts = new();
    private EsoTownNpcAppearance? _motionAppearance;
    private ShaderMaterial? _townHairMaterial;
    private readonly Dictionary<uint, Material> _sourceWardrobeMaterials = new();
    private readonly Dictionary<(uint Mesh, Color Shade), ShaderMaterial> _previewHairMaterials = new();
    private readonly Material?[] _previewHeadMaterials = new Material?[2];
    private sealed record PreviewOutfit(EsoVulkhelWardrobe.Outfit Outfit, int Variant, Material?[] Materials);
    private readonly Dictionary<string, PreviewOutfit> _previewOutfits = new();
    private Material[]? _diplomatMaterials;
    private ActiveNpc? _activeNpc;
    private float _nearbyCheck;
    internal string? AnimatedNpcId => _activeNpc?.Placement.Id;

    internal void ConfigureNearbyMotion(Func<float, float, float?> ground, Action<string, Vector3> positionChanged,
        bool elvenPreview = false)
    {
        _patrolGround = ground;
        _positionChanged = positionChanged;
        _elvenPreview = elvenPreview;
    }

    public static bool CanUseHumanoidBody(string race) =>
        race.Equals("Altmer", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("High Elf", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Bosmer", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Wood Elf", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Dunmer", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Dark Elf", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Breton", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Nord", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Redguard", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Reachman", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Imperial", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("Orc", StringComparison.OrdinalIgnoreCase);

    public void Setup(EsoArchive archive, OodleDecoder decoder,
        IReadOnlyList<PopulationSpawnPlanner.Placement> placements,
        IReadOnlyDictionary<string, JsonElement> people)
    {
        _root = ProjectSettings.GlobalizePath("res://");
        _manifest = archive.SourcePath;
        _oodle = decoder.LibraryPath;
        _placements.AddRange(placements);
        foreach (var kv in people) _people[kv.Key] = kv.Value;
        var sources = new List<(uint, EsoRecord)>();
        foreach (uint id in Parts.SelectMany(x => x).Concat(EsoHumanoidWardrobe.Sources)
            .Concat(HairStyles.SelectMany(x=>x)).Concat(EsoHumanoidWardrobe.AccessorySources).Distinct())
        {
            var record = archive.FindId(id).FirstOrDefault(r =>
                archive.GetIdIndexFields(r.Ordinal).Flags == 0);
            if (record.UncompressedSize is < 64 or > 32_000_000)
                throw new FileNotFoundException($"ESO character source 0x{id:X8} unavailable");
            sources.Add((id, record));
        }
        _source = sources.ToArray();
    }

    public override void _Ready()
    {
        _ = Task.Run(Prepare);
    }

    private void Prepare()
    {
        foreach (var (id, source) in _source)
        {
            if (_stopping) break;
            try { _prepared.Enqueue((id, EnsureGeometry(id, source), "")); }
            catch (Exception e) { _prepared.Enqueue((id, "", e.Message)); }
        }
        bool prepareMotion = !_elvenPreview && _patrolGround != null && _placements.Any(IsMotionCandidate);
        if (!_stopping && (_elvenPreview || prepareMotion))
        {
            try
            {
                using var archive = new EsoArchive(_manifest);
                var motionParts = prepareMotion ? DiplomatBodyParts.Append(TownHands) : Enumerable.Empty<uint>();
                var elvenParts = _elvenPreview ? ElvenMaleHair.Concat(ElvenFemaleHair).Concat(
                    new[] { ElvenMaleHead, ElvenFemaleHead, TownHands, FemaleTownHands, FemaleArmouredSleeves })
                    .Concat(EsoVulkhelWardrobe.Sources)
                    : Enumerable.Empty<uint>();
                foreach (uint id in motionParts.Concat(elvenParts).Distinct())
                {
                    if (_stopping) break;
                    try
                    {
                        var record = archive.FindId(id).FirstOrDefault(r => archive.GetIdIndexFields(r.Ordinal).Flags == 0);
                        if (record.UncompressedSize < 64)
                            throw new FileNotFoundException($"Original town outfit source 0x{id:X8} is unavailable");
                        _prepared.Enqueue((id, EnsureGeometry(id, record), ""));
                    }
                    catch (Exception e) { _prepared.Enqueue((id, "", e.Message)); }
                }
            }
            catch (Exception e) { _prepared.Enqueue((TownHands, "", e.Message)); }
        }
        _workerFinished = true;
    }

    private string EnsureGeometry(uint id, EsoRecord record)
    {
        string directory = Path.Combine(_root, ".research", "npc-geometry");
        Directory.CreateDirectory(directory);
        string output = Path.Combine(directory,
            $"{id:X8}-a{record.ArchiveIndex}-o{record.Offset}-c{record.CompressedSize}-" +
            $"h{record.Hash:X8}-u{record.UncompressedSize}-v5.esm");
        if (File.Exists(output) && new FileInfo(output).Length > 32) return output;
        _ = RunModelTool(GrannyPath, id.ToString("X8"), output, _manifest, _oodle);
        if (!File.Exists(output))
            throw new InvalidDataException($"Character geometry 0x{id:X8} was not written");
        return output;
    }

    private string GrannyPath
    {
        get
        {
            if (System.Environment.GetEnvironmentVariable("ESO_GRANNY_DLL") is { Length: > 0 } configured)
                return configured;
            if (System.Environment.GetEnvironmentVariable("ESO_ROOT") is { Length: > 0 } install)
            {
                var installed = Path.Combine(install, "game", "client", "granny2_x64.dll");
                if (File.Exists(installed)) return installed;
            }
            return Path.Combine(_root, ".research", "uesp-esoapps", "EsoExtractData",
                "EsoExtractData", "granny2_x64.dll");
        }
    }

    private string RunModelTool(params string[] arguments)
    {
        string helper = Path.Combine(_root, "tools", "ModelGeometry", "bin", "Debug", "net8.0", "ModelGeometry.dll");
        if (!File.Exists(helper) || !File.Exists(GrannyPath))
            throw new FileNotFoundException("Build ModelGeometry and configure a local Granny decoder.");
        using var process = new Process();
        process.StartInfo = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _root, UseShellExecute = false,
            CreateNoWindow = true, RedirectStandardError = true,
            RedirectStandardOutput = true
        };
        process.StartInfo.ArgumentList.Add(helper);
        foreach (string arg in arguments)
            process.StartInfo.ArgumentList.Add(arg);
        if (!process.Start()) throw new IOException("Could not start source geometry process");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(45000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("ESO character asset reader exceeded 45 seconds");
        }
        string error = stderr.GetAwaiter().GetResult();
        string result = stdout.GetAwaiter().GetResult();
        if (process.ExitCode != 0)
            throw new InvalidDataException(error[..Math.Min(error.Length, 480)]);
        return result;
    }

    public override void _Process(double delta)
    {
        if (_stopping) return;
        if (_built)
        {
            if (_elvenPreview) InstallCrowdWhenReady();
            else UpdateNearbyMotion((float)delta);
            return;
        }
        // Only one CPU mesh upload per rendered frame.
        if (_prepared.TryDequeue(out var item))
        {
            try
            {
                if (item.Error.Length > 0) throw new InvalidDataException(item.Error);
                _meshes[item.Id] = LoadMesh(item.Path, SourcePartPrefix(item.Id));
                _geometryPaths[item.Id] = item.Path;
            }
            catch (Exception e)
            {
                GD.PushWarning($"ESO humanoid part 0x{item.Id:X8} unavailable: {e.Message}");
            }
        }
        if (!_workerFinished || !_prepared.IsEmpty) return;
        _built = true;
        if (!_elvenPreview && _patrolGround != null && Parts[0].All(_meshes.ContainsKey) &&
            _meshes.ContainsKey(HairStyles[0][3]))
            _motionCandidates = _placements.Where(IsMotionCandidate).ToArray();
        if (_placements.Any(p => CanUseHumanoidBody(p.Race)))
        {
            try
            {
                using var textures = new EsoOriginalCreatureTextures(_manifest, _oodle);
                foreach (var (mesh, appearance) in HairAppearanceMaterials)
                    if (_meshes.ContainsKey(mesh) && textures.LoadAppearanceAlphaCutoutMaterial(appearance, mesh) is { } hair)
                    {
                        _sourceWardrobeMaterials[mesh] = hair;
                        if (mesh == HairStyles[0][3]) _townHairMaterial = hair;
                    }
                foreach (var (mesh, appearance) in ArmourAppearanceMaterials)
                    if (_meshes.ContainsKey(mesh) && textures.LoadAppearanceMaterial(appearance, mesh) is { } material)
                        _sourceWardrobeMaterials[mesh] = material;
                if (_motionCandidates.Length > 0 && DiplomatBodyParts.All(_meshes.ContainsKey))
                {
                    var texturesForOutfit = DiplomatBodyParts.Select((id, part) =>
                        textures.LoadAppearanceClothingDiagnostic(DiplomatAppearance, id,
                            part < EsoHumanoidWardrobe.PartCount ? DiplomatPalette : null)).ToArray();
                    if (texturesForOutfit.All(material => material != null))
                        _diplomatMaterials = texturesForOutfit.Select(material => material!).ToArray();
                }
                if (_elvenPreview)
                {
                    _previewHeadMaterials[0] = textures.LoadVulkhelHeadMaterial(female: false);
                    _previewHeadMaterials[1] = textures.LoadVulkhelHeadMaterial(female: true);
                    PreparePreviewOutfits(textures);
                }
            }
            catch (Exception e)
            {
                GD.PushWarning($"Some original NPC outfit materials could not be opened: {e.Message}");
            }
        }
        if (_diplomatMaterials == null && !_meshes.ContainsKey(TownHands))
            _motionCandidates = Array.Empty<PopulationSpawnPlanner.Placement>();
        foreach (var candidate in _motionCandidates)
            _motionCandidateIds.Add(candidate.Id);
        if (_diplomatMaterials != null)
            _diplomatResidents.UnionWith(_motionCandidateIds);
        RenderHumanoids();
        if (_elvenPreview && _crowdParts.Count != 0)
        {
            HasOriginalBodies = false;
            uint[] ids = _crowdParts.Values.SelectMany(parts => parts.Select(part => part.Source)).Distinct().ToArray();
            _crowdLoading = Task.Run(() => PrepareCrowd(ids));
            return;
        }
        Completed?.Invoke();
        if (_motionCandidates.Length == 0)
            SetProcess(false);
        else
            _motionLoading = Task.Run(PrepareMotion);
    }

    private sealed record MotionSources(uint[] Ids, EsoSourceRig[] Rigs,
        EsoHumanoidWalkRetarget.Clip Idle, EsoHumanoidWalkRetarget.Clip Walk);

    private sealed record CrowdSources(Dictionary<uint, EsoSourceRig> Rigs,
        Dictionary<EsoVulkhelCrowd.Routine, EsoHumanoidWalkRetarget.Clip> Clips,
        Dictionary<uint, string> HeldGeometry, EsoHumanoidWalkRetarget.Clip[]? CastClips, string? CrystalGeometry,
        List<WeaponMotionSource> Weapons);
    private sealed record WeaponMotionSource(EsoFirstPersonWeapons.Source Definition,
        EsoFirstPersonMotion Motion, string? Geometry);

    private CrowdSources PrepareCrowd(uint[] ids)
    {
        string directory = Path.Combine(_root, ".research", "npc-rigs");
        Directory.CreateDirectory(directory);
        var rigs = new ConcurrentDictionary<uint, EsoSourceRig>();
        System.Threading.Tasks.Parallel.ForEach(ids, new ParallelOptions { MaxDegreeOfParallelism = 4 }, id =>
        {
            if (_stopping) return;
            try { rigs[id] = ReadPartRig(directory, GrannyPath, id, worldDeltaSkin: true); }
            catch (Exception error) { throw new InvalidDataException($"NPC rig {id:X8}: {error.Message}", error); }
        });
        string reference = EnsureMotionReference(directory, GrannyPath);
        var clips = new ConcurrentDictionary<EsoVulkhelCrowd.Routine, EsoHumanoidWalkRetarget.Clip>();
        System.Threading.Tasks.Parallel.ForEach(EsoVulkhelCrowd.Clips, new ParallelOptions { MaxDegreeOfParallelism = 4 }, clip =>
        {
            if (_stopping) return;
            string stock = Path.Combine(directory, $"vulkhel-{clip.Id}-native-30.json");
            clips[clip.Routine] = ReadMotionClip(reference, stock, clip.Id, clip.Name, EsoVulkhelCrowd.SampleRate);
        });
        var heldGeometry = new Dictionary<uint, string>();
        using var archive = new EsoArchive(_manifest);
        foreach (var item in EsoVulkhelCrowd.HeldSources)
        {
            var record = archive.FindId(item.Id).FirstOrDefault(row => archive.GetIdIndexFields(row.Ordinal).Flags == 0);
            if (record.UncompressedSize == 0) continue;
            try { heldGeometry.Add(item.Id, EnsureGeometry(item.Id, record)); }
            catch (Exception error) { GD.PushWarning($"Resident prop {item.Id:X8} unavailable: {error.Message}"); }
        }
        EsoHumanoidWalkRetarget.Clip[]? castClips = null;
        string? crystalGeometry = null;
        try
        {
            if (!_stopping)
            {
                castClips = ReadFirstPersonClips(reference, directory, EsoCrystalCast.Phases);
                crystalGeometry = FindPreviewGeometry(EsoCrystalCast.ProjectileId);
            }
        }
        catch (Exception error)
        {
            GD.PushWarning($"First-person crystal cast assets: {error.GetBaseException().Message}");
        }
        var weapons = new List<WeaponMotionSource>();
        foreach (var source in EsoFirstPersonWeapons.Sources)
        {
            if (_stopping) break;
            try
            {
                var motion = new EsoFirstPersonMotion(source.Phases, ReadFirstPersonClips(reference, directory, source.Phases));
                weapons.Add(new WeaponMotionSource(source, motion, FindPreviewGeometry(source.MeshId)));
            }
            catch (Exception error)
            {
                GD.PushWarning($"First-person {source.Name} preview: {error.GetBaseException().Message}");
            }
        }
        return new CrowdSources(rigs.ToDictionary(), clips.ToDictionary(), heldGeometry, castClips, crystalGeometry, weapons);

        string? FindPreviewGeometry(uint id)
        {
            var record = archive.FindId(id).FirstOrDefault(row => archive.GetIdIndexFields(row.Ordinal).Flags == 0);
            return record.UncompressedSize > 0 ? EnsureGeometry(id, record) : null;
        }
    }

    private EsoHumanoidWalkRetarget.Clip[] ReadFirstPersonClips(string reference, string directory,
        EsoFirstPersonMotion.Phase[] phases) => phases.Select(phase => ReadMotionClip(reference,
            Path.Combine(directory, $"first-person-{phase.Id}-{EsoFirstPersonMotion.SampleRate}.json"),
            phase.Id, phase.Name, EsoFirstPersonMotion.SampleRate, minimumDuration: 0.1f)).ToArray();

    private string ServiceOf(string id) => _people.TryGetValue(id, out var profile) &&
        profile.ValueKind == JsonValueKind.Object && profile.TryGetProperty("service", out var service) &&
        service.ValueKind == JsonValueKind.String ? service.GetString() ?? "resident" : "resident";

    internal Action<EsoVulkhelCrowd>? CrowdReady { get; set; }

    private void InstallCrowdWhenReady()
    {
        if (_crowdLoading is not { IsCompleted: true } finished) return;
        _crowdLoading = null;
        EsoVulkhelCrowd? crowd = null;
        try
        {
            var sources = finished.GetAwaiter().GetResult();
            var assets = sources.Rigs.ToDictionary(pair => pair.Key, pair =>
                new EsoVulkhelCrowd.Geometry(pair.Value, LoadMesh(_geometryPaths[pair.Key],
                    SourcePartPrefix(pair.Key), pair.Value)));
            var heldItems = new Dictionary<uint, EsoVulkhelCrowd.HeldMesh>();
            var weapons = new List<EsoFirstPersonWeapons.Preview>();
            EsoCrystalCast? crystalCast = null;
            using (var textures = new EsoOriginalCreatureTextures(_manifest, _oodle))
            {
                foreach (var prop in EsoVulkhelCrowd.HeldSources)
                {
                    if (!sources.HeldGeometry.TryGetValue(prop.Id, out var path)) continue;
                    try
                    {
                        var mesh = LoadMesh(path, prop.Name, enforceHumanoidBounds: false);
                        var material = new StandardMaterial3D
                        {
                            AlbedoTexture = textures.LoadOriginalDiffuse(prop.Diffuse),
                            Roughness = 0.88f, CullMode = BaseMaterial3D.CullModeEnum.Disabled
                        };
                        heldItems.Add(prop.Id, new EsoVulkhelCrowd.HeldMesh(mesh, material));
                    }
                    catch (Exception error) { GD.PushWarning($"Resident prop {prop.Id:X8} unavailable: {error.Message}"); }
                }
                if (sources.CastClips is { } castClips)
                {
                    ArrayMesh? shard = null;
                    Material? material = null;
                    if (sources.CrystalGeometry is { } crystalGeometry)
                        try
                        {
                            shard = LoadMesh(crystalGeometry, "FX_PRT_CrystalShard", enforceHumanoidBounds: false);
                            material = new StandardMaterial3D
                            {
                                AlbedoTexture = textures.LoadOriginalDiffuse(EsoCrystalCast.ProjectileDiffuse),
                                AlbedoColor = new Color(0.78f, 0.52f, 1f), Roughness = 0.47f,
                                EmissionEnabled = true, Emission = new Color(0.30f, 0.06f, 0.55f),
                                EmissionEnergyMultiplier = 0.65f
                            };
                        }
                        catch (Exception error) { GD.PushWarning($"Crystal shard preview unavailable: {error.Message}"); }
                    crystalCast = new EsoCrystalCast(castClips, shard, material);
                }
                foreach (var weapon in sources.Weapons)
                {
                    ArrayMesh? mesh = null;
                    Material? material = null;
                    if (weapon.Geometry is { } geometry)
                        try
                        {
                            mesh = LoadMesh(geometry, weapon.Definition.MeshName, enforceHumanoidBounds: false);
                            material = new StandardMaterial3D
                            {
                                AlbedoTexture = textures.LoadOriginalDiffuse(weapon.Definition.Diffuse),
                                Roughness = 0.76f, CullMode = BaseMaterial3D.CullModeEnum.Disabled
                            };
                        }
                        catch (Exception error)
                        {
                            GD.PushWarning($"First-person {weapon.Definition.Name} mesh: {error.Message}");
                        }
                    weapons.Add(new EsoFirstPersonWeapons.Preview(weapon.Definition, weapon.Motion, mesh, material));
                }
            }
            crowd = new EsoVulkhelCrowd(sources.Clips, assets, heldItems, _positionChanged)
            {
                CrystalCast = crystalCast,
                PlayerWeapons = weapons
            };
            var routes = new List<Vector3>();
            var activities = new HashSet<EsoVulkhelCrowd.Routine>();
            foreach (var resident in _placements)
            {
                if (!_crowdParts.TryGetValue(resident.Id, out var parts)) continue;
                string role = ServiceOf(resident.Id);
                var routine = EsoVulkhelCrowd.Activity(role, PreviewPick(resident.Id, "behaviour", 8));
                EsoVulkhelCrowd.Route? route = null;
                if (role is "courier" or "traveller" or "guard" or "soldier" or "resident")
                    if (FindPatrol(resident, routes) is { } patrol)
                    {
                        var center = PatrolCenter(resident, patrol.Side);
                        routes.Add(center);
                        route = new EsoVulkhelCrowd.Route(center, patrol.Side, patrol.Heights);
                        routine = EsoVulkhelCrowd.Routine.Walk;
                    }
                crowd.AddResident(new EsoVulkhelCrowd.Resident(resident.Id, Variant(resident, _people), PlacementTransform(resident), resident.Facing,
                    role, routine, parts, route));
                activities.Add(routine);
            }
            AddChild(crowd);
            HasOriginalBodies = crowd.ResidentCount > 0;
            GD.Print($"VULKHEL NPC ANIMATION: {crowd.ResidentCount}/{_placements.Count} animated residents, " +
                $"{activities.Count} original motion types, {routes.Count} ground-checked walks");
            Completed?.Invoke();
        }
        catch (Exception error)
        {
            if (crowd != null) crowd.QueueFree();
            GD.PushError($"Vulkhel NPC animation failed: {error.GetBaseException().Message}");
        }
        if (crowd != null && !crowd.IsQueuedForDeletion())
            CrowdReady?.Invoke(crowd);
        SetProcess(false);
    }

    private bool IsMotionCandidate(PopulationSpawnPlanner.Placement NPC)
    {
        if (!CanUseHumanoidBody(NPC.Race) || Variant(NPC, _people) != 0 ||
            HairStyle(NPC.Id, 0) != 3) return false;
        _people.TryGetValue(NPC.Id, out var profile);
        return EsoHumanoidWardrobe.Choose(NPC.Id, profile) == 0;
    }

    private int ResidentKit(PopulationSpawnPlanner.Placement person)
    {
        _people.TryGetValue(person.Id, out var profile);
        if (!_elvenPreview) return EsoHumanoidWardrobe.Choose(person.Id, profile);
        string role = profile.ValueKind == JsonValueKind.Object &&
            profile.TryGetProperty("service", out var service) && service.ValueKind == JsonValueKind.String
            ? service.GetString() ?? "" : "";
        int roll = PreviewPick(person.Id, "wardrobe", 100);
        if (role.Contains("guard", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("soldier", StringComparison.OrdinalIgnoreCase))
            return roll < 85 ? 2 : 1;
        if (role.Contains("merchant", StringComparison.OrdinalIgnoreCase) ||
            role.Contains("provisioner", StringComparison.OrdinalIgnoreCase))
            return roll < 72 ? 0 : roll < 90 ? 1 : 3;
        return roll switch { < 43 => 0, < 71 => 1, < 89 => 2, _ => 3 };
    }

    // The roster uses sequential IDs, so use higher FNV bits for small choices.
    private static int PreviewPick(string id, string attribute, int count) =>
        (PopulationSpawnPlanner.StableHash(id + ":" + attribute) >> 12) % count;

    private void PreparePreviewOutfits(EsoOriginalCreatureTextures textures)
    {
        var available = new List<PreviewOutfit>();
        foreach (var outfit in EsoVulkhelWardrobe.Outfits)
        for (int variant = 0; variant < 2; variant++)
        {
            if (variant == 0 && !outfit.IncludeMaleInCrowd) continue;
            uint[] ids = outfit.Parts(variant);
            var atlas = textures.LoadVulkhelBodyMaterials(outfit.Appearance, variant, outfit.Dyes);
            if (atlas == null || !ids.Take(7).All(_meshes.ContainsKey))
            {
                GD.PushWarning($"Vulkhel outfit {outfit.Appearance} variant {variant} is incomplete");
                continue;
            }
            var materials = new Material?[ids.Length];
            for (int part = 0; part < 7; part++)
                materials[part] = ids[part] is TownHands or FemaleTownHands ? atlas.BareSkin : atlas.Clothing;
            for (int part = 7; part < ids.Length; part++)
                if (ids[part] != 0 && _meshes.ContainsKey(ids[part]))
                    materials[part] = part == 7 ? textures.LoadVulkhelHelmet(outfit.Appearance, ids[part], outfit.Dyes)
                        : atlas.Clothing;
            available.Add(new PreviewOutfit(outfit, variant, materials));
        }
        foreach (var person in _placements.Where(p => IsAltmer(p.Race)))
        {
            int variant = Variant(person, _people);
            int kit = ResidentKit(person);
            var choices = available.Where(outfit => outfit.Variant == variant && outfit.Outfit.Kit == kit).ToArray();
            if (choices.Length == 0) choices = available.Where(outfit => outfit.Variant == variant).ToArray();
            if (choices.Length != 0)
                _previewOutfits.Add(person.Id, choices[PreviewPick(person.Id, "outfit-set", choices.Length)]);
        }
    }

    private MotionSources PrepareMotion()
    {
        string directory = Path.Combine(_root, ".research", "npc-rigs");
        Directory.CreateDirectory(directory);
        string granny = GrannyPath;
        var bodyParts = _diplomatMaterials != null ? DiplomatBodyParts : Parts[0][..6].Append(TownHands);
        uint head = Parts[0][6];
        uint[] ids = bodyParts.Concat(new[] { head, HairStyles[0][3] }).ToArray();
        var rigs = ids.Select(id => ReadPartRig(directory, granny, id)).ToArray();
        string rig = EnsureMotionReference(directory, granny);
        int rate = EsoHumanoidWalkRetarget.FrameRate;
        var idle = ReadMotionClip(rig, Path.Combine(directory, "town-male-idle-native.json"),
            EsoHumanoidWalkRetarget.IdleId, "1H_Idle", rate);
        var walk = ReadMotionClip(rig, Path.Combine(directory, "original-humanoid601-walk-native.json"),
            EsoHumanoidWalkRetarget.AnimationId, "GEN_Walk", rate);
        return new MotionSources(ids, rigs, idle, walk);
    }

    private EsoSourceRig ReadPartRig(string directory, string granny, uint id, bool worldDeltaSkin = false)
    {
        string name = Path.GetFileNameWithoutExtension(_geometryPaths[id]);
        string rigFile = Path.Combine(directory, name[..^3] + "-rig.json");
        if (!File.Exists(rigFile))
            WriteRigCache(rigFile, RunModelTool("--inspect-rig", granny, id.ToString("X8"), _manifest, _oodle));
        return EsoSourceRig.Read(rigFile, worldDeltaSkin);
    }

    private string EnsureMotionReference(string directory, string granny)
    {
        string rig = Path.Combine(directory, "original-humanoid601-walk-rig.json");
        if (!File.Exists(rig))
            WriteRigCache(rig, RunModelTool("--inspect-rig", granny, EsoHumanoidWalkRetarget.SkeletonId, _manifest, _oodle));
        return rig;
    }

    private EsoHumanoidWalkRetarget.Clip ReadMotionClip(string rig, string file, string id, string name, int rate,
        float minimumDuration = 0.5f)
    {
        if (File.Exists(file)) return EsoHumanoidWalkRetarget.LoadNativeClip(rig, file, id, name, rate, minimumDuration);
        string pending = file + "." + Guid.NewGuid().ToString("N");
        try
        {
            _ = RunModelTool("--sample-native-pose", GrannyPath, EsoHumanoidWalkRetarget.SkeletonId, id,
                _manifest, _oodle, pending, rate.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var loaded = EsoHumanoidWalkRetarget.LoadNativeClip(rig, pending, id, name, rate, minimumDuration);
            File.Move(pending, file, overwrite: true);
            return loaded;
        }
        finally
        {
            File.Delete(pending);
            File.Delete(pending + ".tmp");
        }
    }

    private static void WriteRigCache(string path, string contents)
    {
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private void UpdateNearbyMotion(float delta)
    {
        if (_motionLoading is { IsCompleted: true } finished)
        {
            _motionLoading = null;
            try
            {
                var source = finished.GetAwaiter().GetResult();
                var meshes = new ArrayMesh[source.Ids.Length];
                for (int i = 0; i < meshes.Length; i++)
                    meshes[i] = LoadMesh(_geometryPaths[source.Ids[i]], SourcePartPrefix(source.Ids[i]), source.Rigs[i]);
                var materials = new Material?[source.Ids.Length];
                if (_diplomatMaterials != null)
                    Array.Copy(_diplomatMaterials, materials, _diplomatMaterials.Length);
                materials[^1] = _townHairMaterial;
                _motionAppearance = new EsoTownNpcAppearance(source.Rigs, meshes, source.Idle, source.Walk, materials);
            }
            catch (Exception e)
            {
                GD.PushWarning($"Nearby ESO humanoid animation unavailable: {e.Message}");
                SetProcess(false);
                return;
            }
        }
        if (_motionAppearance == null) return;
        if (!IsVisibleInTree())
        {
            RestoreStaticNpc();
            return;
        }
        var camera = GetViewport().GetCamera3D();
        if (camera == null) return;

        if ((_nearbyCheck -= delta) <= 0f)
        {
            _nearbyCheck = 0.25f;
            var localEye = ToLocal(camera.GlobalPosition);
            // Keep the active actor until it is clearly outside the promotion radius.
            if (_activeNpc != null && localEye.DistanceSquaredTo(_activeNpc.Actor.Root.Position) > 18f * 18f)
                RestoreStaticNpc();
            if (_activeNpc == null)
            {
                var closest = _motionCandidates.MinBy(p => localEye.DistanceSquaredTo(p.Position));
                if (localEye.DistanceSquaredTo(closest.Position) < 14f * 14f)
                    Promote(closest);
            }
        }
        if (_activeNpc is { } npc)
        {
            npc.Update(Mathf.Clamp(delta, 0f, 0.1f));
            _positionChanged?.Invoke(npc.Placement.Id, npc.Actor.Root.Position);
        }
    }

    private void Promote(PopulationSpawnPlanner.Placement placement)
    {
        if (_motionAppearance == null || !_staticSlots.TryGetValue(placement.Id, out var slots)) return;
        EsoTownNpcAppearance.Actor? actor = null;
        try
        {
            var colors = Enumerable.Range(0, EsoHumanoidWardrobe.PartCount)
                .Concat(new[] { HandsPart, 6, 7 }).Select(part => PartColour(placement, part, 0)).ToArray();
            actor = _motionAppearance.Instantiate(colors);
            actor.Root.Name = "AnimatedTownNpc";
            actor.Root.Transform = PlacementTransform(placement);
            BuildAnimatedFace(actor.Face, placement);
            actor.Update(0f, 0f);
            var npc = new ActiveNpc(placement, actor, FindPatrol(placement));
            AddChild(actor.Root);
            foreach (var slot in slots) slot.Owner.SetVisible(slot, false);
            _activeNpc = npc;
        }
        catch (Exception error)
        {
            foreach (var slot in slots) slot.Owner.SetVisible(slot, true);
            actor?.Root.QueueFree();
            GD.PushWarning($"World outfit could not be animated: {error.Message}");
            SetProcess(false);
        }
    }

    private void RestoreStaticNpc()
    {
        if (_activeNpc is not { } npc) return;
        npc.Actor.Root.Hide();
        npc.Actor.Root.QueueFree();
        _activeNpc = null;
        foreach (var slot in _staticSlots[npc.Placement.Id]) slot.Owner.SetVisible(slot, true);
        _positionChanged?.Invoke(npc.Placement.Id, npc.Placement.Position);
    }

    private const int PatrolSamples = 28;
    private const float PatrolRadius = 1.7f;
    private sealed record Patrol(float[] Heights, float Side);

    private Patrol? FindPatrol(PopulationSpawnPlanner.Placement placement, IReadOnlyList<Vector3>? reservedCenters = null)
    {
        if (_patrolGround == null) return null;
        foreach (float side in new[] { 1f, -1f })
        {
            var center = PatrolCenter(placement, side);
            if (reservedCenters != null && reservedCenters.Any(other =>
                new Vector2(other.X - center.X, other.Z - center.Z).LengthSquared() < 4.25f * 4.25f))
                continue;
            var heights = new float[PatrolSamples + 1];
            bool clear = true;
            for (int i = 0; i < heights.Length; i++)
            {
                var point = PatrolPoint(placement, side, i * Mathf.Tau / PatrolSamples);
                float? ground = _patrolGround(point.X, point.Z);
                if (ground == null || !float.IsFinite(ground.Value) ||
                    (i == 0 && Mathf.Abs(ground.Value - placement.Position.Y) > 0.1f) ||
                    (i > 0 && Mathf.Abs(ground.Value - heights[i - 1]) > 0.16f) ||
                    _placements.Any(other => other.Id != placement.Id &&
                        other.Position.DistanceSquaredTo(point with { Y = ground ?? point.Y }) < 1.6f * 1.6f))
                {
                    clear = false;
                    break;
                }
                heights[i] = ground.Value;
            }
            if (clear) return new Patrol(heights, side);
        }
        return null;
    }

    private static Vector3 PatrolPoint(PopulationSpawnPlanner.Placement placement, float side, float angle)
    {
        var local = new Vector3(side * (1f - Mathf.Cos(angle)), 0f, Mathf.Sin(angle)) * PatrolRadius;
        return placement.Position + local.Rotated(Vector3.Up, placement.Facing);
    }

    private static Vector3 PatrolCenter(PopulationSpawnPlanner.Placement placement, float side) =>
        placement.Position + (Vector3.Right * side * PatrolRadius).Rotated(Vector3.Up, placement.Facing);

    private sealed class ActiveNpc(PopulationSpawnPlanner.Placement placement, EsoTownNpcAppearance.Actor actor,
        Patrol? patrol)
    {
        internal PopulationSpawnPlanner.Placement Placement { get; } = placement;
        internal EsoTownNpcAppearance.Actor Actor { get; } = actor;
        private float _elapsed, _angle;

        internal void Update(float delta)
        {
            _elapsed += delta;
            bool moving = patrol != null && _elapsed >= 1.2f;
            float weight = Actor.Update(delta, moving ? 1f : 0f);
            if (!moving || patrol == null) return;
            // The native clip's planted foot moves back at roughly 2 m/s in source units.
            _angle = Mathf.PosMod(_angle + delta * weight * (2f * Actor.Root.Scale.Y) / PatrolRadius, Mathf.Tau);
            var point = PatrolPoint(Placement, patrol.Side, _angle);
            float sample = _angle * PatrolSamples / Mathf.Tau;
            int i = Math.Min(Mathf.FloorToInt(sample), PatrolSamples - 1);
            point.Y = Mathf.Lerp(patrol.Heights[i], patrol.Heights[i + 1], sample - i);
            Actor.Root.Position = point;
            Actor.Root.Rotation = new Vector3(0f, Placement.Facing + patrol.Side * _angle, 0f);
        }
    }

    private static string SourcePartPrefix(uint id)
    {
        if (id is ElvenMaleHead or ElvenFemaleHead) return "Head_008";
        if (id is TownHands or FemaleTownHands) return "Hands_";
        if (id == FemaleArmouredSleeves) return "ArmsLower_";
        if (ElvenMaleHair.Contains(id)) return "HAR_";
        if (ElvenFemaleHair.Contains(id)) return "HAR_";
        if (EsoVulkhelWardrobe.Prefix(id) is string previewPrefix) return previewPrefix;
        int diplomatPart = Array.IndexOf(DiplomatBodyParts, id);
        if (diplomatPart >= 0) return diplomatPart == 6 ? "Hands_" : SourcePrefixes[diplomatPart];
        for(int variant=0;variant<Parts.Length;variant++)
            for(int part=0;part<Parts[variant].Length;part++)
                if(Parts[variant][part]==id)return SourcePrefixes[part];
        if(EsoHumanoidWardrobe.TryGetPart(id,out int wardrobePart))
            return SourcePrefixes[wardrobePart];
        if(HairStyles.Any(styles=>styles.Contains(id)))return "HAR_";
        if(EsoHumanoidWardrobe.TryGetAccessoryName(id,out string name))return name;
        throw new InvalidDataException($"Unknown source body-part ID 0x{id:X8}");
    }

    internal static ArrayMesh LoadMesh(string path,string expectedPrefix,EsoSourceRig? rig=null,bool enforceHumanoidBounds=true)
    {
        if (new FileInfo(path).Length is < 64 or > 72_000_000)
            throw new InvalidDataException("Invalid character mesh cache size");
        using var reader = new BinaryReader(File.OpenRead(path));
        if (new string(reader.ReadChars(4)) != "ESM5")
            throw new InvalidDataException("Unsupported source character mesh");
        int meshCount = reader.ReadInt32();
        if (meshCount != 1)
            throw new InvalidDataException("Expected a single customization body part");
        string sourceName = reader.ReadString();
        if(rig!=null && sourceName!=rig.MeshName)
            throw new InvalidDataException("Source rig/mesh identity mismatch");
        if(!sourceName.StartsWith(expectedPrefix,StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Expected {expectedPrefix} but source named {sourceName}");
        int nv = reader.ReadInt32(), ni = reader.ReadInt32(), ng = reader.ReadInt32();
        bool frame = reader.ReadBoolean(), uv2Present = reader.ReadBoolean();
        if (nv is < 3 or > 100000 || ni is < 3 or > 600000 || ni % 3 != 0 ||
            ng is < 1 or > 40) throw new InvalidDataException("Character geometry limits");
        var vertices = new Vector3[nv];
        for (int i = 0; i < nv; i++)
        {
            vertices[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            if (!vertices[i].IsFinite()) throw new InvalidDataException("Nonfinite vertex");
        }
        var uv = new Vector2[nv];
        for (int i = 0; i < nv; i++) uv[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
        var uv2 = new Vector2[nv];
        for (int i = 0; i < nv; i++) uv2[i] = new Vector2(reader.ReadSingle(), reader.ReadSingle());
        var normals = new Vector3[nv];
        for (int i = 0; i < nv; i++)
            normals[i] = new Vector3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
        var tangents = new float[nv * 4];
        for (int i = 0; i < tangents.Length; i++) tangents[i] = reader.ReadSingle();
        var indices = new int[ni];
        for (int i = 0; i < ni; i++)
        {
            indices[i] = reader.ReadInt32();
            if (indices[i] < 0 || indices[i] >= nv)
                throw new InvalidDataException("Character source triangle index out of range");
        }
        var model = new ArrayMesh();
        for (int g = 0; g < ng; g++)
        {
            _ = reader.ReadString();
            int first = reader.ReadInt32(), triangles = reader.ReadInt32();
            for (int k = 0; k < 5; k++) _ = reader.ReadUInt32();
            for (int k = 0; k < 6; k++) _ = reader.ReadBoolean();
            _ = reader.ReadInt32(); _ = reader.ReadInt32();
            for (int k = 0; k < 3; k++) _ = reader.ReadSingle();
            if (first < 0 || triangles < 1 || (long)(first + triangles) * 3 > ni)
                throw new InvalidDataException("Character source material range");
            var part = new int[triangles * 3];
            Array.Copy(indices, first * 3, part, 0, part.Length);
            var arrays = new Godot.Collections.Array();
            arrays.Resize((int)Mesh.ArrayType.Max);
            arrays[(int)Mesh.ArrayType.Vertex] = vertices;
            arrays[(int)Mesh.ArrayType.TexUV] = uv;
            if (uv2Present) arrays[(int)Mesh.ArrayType.TexUV2] = uv2;
            if (frame)
            {
                arrays[(int)Mesh.ArrayType.Normal] = normals;
                arrays[(int)Mesh.ArrayType.Tangent] = tangents;
            }
            arrays[(int)Mesh.ArrayType.Index] = part;
            rig?.AddInfluences(arrays,nv);
            model.AddSurfaceFromArrays(Mesh.PrimitiveType.Triangles, arrays);
        }
        if (reader.BaseStream.Position != reader.BaseStream.Length)
            throw new InvalidDataException("Trailing character geometry data");
        var bounds = model.GetAabb();
        // Ordinary humanoid customization pieces share one strict bind-space.
        // Fully skinned creatures have their own valid native sizes and origins.
        if (!bounds.Position.IsFinite() || !bounds.Size.IsFinite() ||
            (enforceHumanoidBounds && (bounds.Size.Y > 2.7f ||
                bounds.End.Y > 2.6f || bounds.Position.Y < -0.2f)) ||
            (!enforceHumanoidBounds && (bounds.Size.Length() > 40f ||
                bounds.Position.Length() > 40f)))
            throw new InvalidDataException("Original source mesh bounds outside expected range");
        return model;
    }

    private static int Variant(PopulationSpawnPlanner.Placement spawn,
        IReadOnlyDictionary<string, JsonElement> people)
    {
        if (people.TryGetValue(spawn.Id, out var source) &&
            source.TryGetProperty("gender", out var gender) &&
            gender.ValueKind == JsonValueKind.String)
        {
            string value = gender.GetString() ?? "";
            if (value.Equals("Female", StringComparison.OrdinalIgnoreCase)) return 1;
            if (value.Equals("Male", StringComparison.OrdinalIgnoreCase)) return 0;
        }
        return PopulationSpawnPlanner.StableHash(spawn.Id) % 2;
    }

    private static Color SkinColour(string race)
    {
        return race.ToLowerInvariant() switch
        {
            "altmer" or "high elf" => new Color("#c4a16d"),
            "bosmer" or "wood elf" => new Color("#b98c61"),
            "dunmer" or "dark elf" => new Color("#777e96"),
            "redguard" => new Color("#86533c"),
            "orc" => new Color("#8f9870"),
            "nord" => new Color("#d6a58c"),
            "reachman" => new Color("#b08a72"),
            _ => new Color("#bd917b")
        };
    }

    private static Color HairColour(string id)
    {
        Color[] shades =
        {
            new("#302924"), new("#5d4633"), new("#957452"),
            new("#bb9a67"), new("#7d5140"), new("#b0a79d")
        };
        return shades[PopulationSpawnPlanner.StableHash(id + ":hair") % shades.Length];
    }

    private static int HairStyle(string id, int variant) =>
        (PopulationSpawnPlanner.StableHash(id + ":hair-model") / 127) % HairStyles[variant].Length;

    private int ResidentHairStyle(string id, int variant) => _elvenPreview
        ? PreviewPick(id, "hair-model", variant == 0 ? ElvenMaleHair.Length : ElvenFemaleHair.Length)
        : HairStyle(id, variant);

    private static bool IsAltmer(string race) => race.Equals("Altmer", StringComparison.OrdinalIgnoreCase) ||
        race.Equals("High Elf", StringComparison.OrdinalIgnoreCase);

    private uint ResidentHair(PopulationSpawnPlanner.Placement person, int gender, int style)
    {
        uint source=HairStyles[gender][style];
        if (_elvenPreview && IsAltmer(person.Race))
        {
            uint fitted = gender == 0 ? ElvenMaleHair[style] : ElvenFemaleHair[style];
            if (_meshes.ContainsKey(fitted)) return fitted;
        }
        return _meshes.ContainsKey(source)?source:Parts[gender][7];
    }

    private uint ResidentHead(PopulationSpawnPlanner.Placement person, int gender)
    {
        if (!_elvenPreview || !IsAltmer(person.Race)) return Parts[gender][6];
        uint head = gender == 0 ? ElvenMaleHead : ElvenFemaleHead;
        // The legacy Head_004 pair is also listed in the reverse order in Parts.
        return _meshes.ContainsKey(head) ? head : Parts[1 - gender][6];
    }

    private static float PlacementScale(PopulationSpawnPlanner.Placement person) =>
        0.86f + (PopulationSpawnPlanner.StableHash(person.Id + ":size") % 10) * 0.007f;

    private Transform3D PlacementTransform(PopulationSpawnPlanner.Placement person)
    {
        float height = PlacementScale(person);
        Vector3 proportions = Vector3.One * height;
        if (_elvenPreview)
        {
            height = 0.78f + PreviewPick(person.Id, "height", 20) * 0.01f;
            float frame = 0.84f + PreviewPick(person.Id, "frame", 25) * 0.01f;
            float depth = 0.92f + PreviewPick(person.Id, "depth", 15) * 0.01f;
            proportions = new Vector3(height * frame, height, height * frame * depth);
        }
        return new Transform3D(Basis.FromEuler(new Vector3(0f, person.Facing, 0f)) * Basis.FromScale(proportions),
            person.Position);
    }

    private ShaderMaterial? PreviewHair(uint mesh, Color shade)
    {
        if (_previewHairMaterials.TryGetValue((mesh, shade), out var tinted)) return tinted;
        if (_sourceWardrobeMaterials.GetValueOrDefault(mesh) is not ShaderMaterial original) return null;
        tinted = EsoOriginalCreatureTextures.TintVulkhelHair(original, shade);
        _previewHairMaterials.Add((mesh, shade), tinted);
        return tinted;
    }

    private static Color OutfitColour(string id, int part)
    {
        Color[] cloth =
        {
            new("#536c7e"), new("#8b5c44"), new("#586c4e"),
            new("#74637e"), new("#a28955"), new("#65636a")
        };
        int hash = PopulationSpawnPlanner.StableHash(id + ":outfit");
        int at = (hash / 7 + (part <= 2 ? 1 : 0)) % cloth.Length;
        return cloth[at];
    }

    // Original character face materials are applied by ESO's customization
    // system, not by GR2 material diffuse IDs. Until those shader inputs are
    // decoded, give the source Head_004 shell subtle, clearly non-skeletal
    // facial features. All features reuse one mesh and batch by type.
    private static readonly (string Name, Vector3[] Spots, Vector3 Scale)[] FaceFeatures =
    {
        ("EyeWhites", new [] { new Vector3(-0.035f,2.122f,0), new Vector3(0.035f,2.122f,0) },
            new Vector3(0.011f,0.0057f,0.003f)),
        ("Irises", new [] { new Vector3(-0.035f,2.121f,0.004f), new Vector3(0.035f,2.121f,0.004f) },
            new Vector3(0.0044f,0.0047f,0.0022f)),
        ("Eyebrows", new [] { new Vector3(-0.037f,2.150f,0), new Vector3(0.037f,2.150f,0) },
            new Vector3(0.020f,0.0026f,0.0025f)),
        ("Nose", new [] { new Vector3(0,2.074f,0.008f) },
            new Vector3(0.007f,0.020f,0.009f)),
        ("Lips", new [] { new Vector3(0,2.016f,0.012f) },
            new Vector3(0.017f,0.0028f,0.0024f))
    };

    private static Color FaceColour(string name, PopulationSpawnPlanner.Placement person) => name switch
    {
        "EyeWhites" => new Color("#ded9cd"),
        "Irises" => new Color("#343b40"),
        "Eyebrows" => HairColour(person.Id).Darkened(0.35f),
        "Lips" => SkinColour(person.Race).Darkened(0.28f),
        _ => SkinColour(person.Race).Darkened(0.065f)
    };

    private static SphereMesh FaceMesh() => new() { Radius = 1f, Height = 2f, RadialSegments = 12, Rings = 8 };

    private static void BuildAnimatedFace(Node3D face, PopulationSpawnPlanner.Placement person)
    {
        var sphere = FaceMesh();
        foreach (var feature in FaceFeatures)
        {
            var material = new StandardMaterial3D { AlbedoColor = FaceColour(feature.Name, person), Roughness = 0.93f };
            foreach (var spot in feature.Spots)
                face.AddChild(new MeshInstance3D
                {
                    Mesh = sphere,
                    MaterialOverride = material,
                    Position = spot + new Vector3(0f, 0f, 0.086f),
                    Scale = feature.Scale
                });
        }
    }

    private void RenderFaceFeatures(int variant,
        IReadOnlyList<PopulationSpawnPlanner.Placement> matches)
    {
        float front = variant == 0 ? 0.086f : 0.077f;
        var unitSphere = FaceMesh();
        var faceMaterial = new StandardMaterial3D
        {
            Roughness=0.93f, VertexColorUseAsAlbedo=true,
            CullMode=BaseMaterial3D.CullModeEnum.Disabled
        };
        foreach (var feature in FaceFeatures)
        {
            int count=matches.Count*feature.Spots.Length;
            var multi = new MultiMesh { Mesh=unitSphere, UseColors=true,
                TransformFormat=MultiMesh.TransformFormatEnum.Transform3D,
                InstanceCount=count };
            (Transform3D Transform, Color Colour) SlotAt(int index)
            {
                var person=matches[index/feature.Spots.Length];
                var position=feature.Spots[index%feature.Spots.Length]+new Vector3(0,0,front);
                var local=new Transform3D(Basis.Identity.Scaled(feature.Scale),position);
                return (PlacementTransform(person)*local,FaceColour(feature.Name,person));
            }
            for(int i=0;i<count;i++)
            {
                var slot=SlotAt(i);
                multi.SetInstanceTransform(i,slot.Transform);
                multi.SetInstanceColor(i,slot.Colour);
            }
            TrackStaticBatch(multi,matches,feature.Spots.Length,SlotAt);
            AddChild(new MultiMeshInstance3D
            {
                Name=$"Face_{feature.Name}_Variant{variant}",
                Multimesh=multi,MaterialOverride=faceMaterial
            });
        }
    }

    private static Color WardrobeColour(string id,int part,int kit)
    {
        // Colour is a test tint only; ESO customization textures have not
        // been mapped to these GR2 part files yet.
        Color[] town={new("#556a7b"),new("#816451"),new("#63775d"),
            new("#836e80"),new("#8a7a5c")};
        Color[] travel={new("#5c573e"),new("#67624c"),new("#476453"),
            new("#795e42"),new("#585a51")};
        Color[] armour={new("#778087"),new("#757367"),new("#6d7883"),
            new("#837a6d"),new("#63686b")};
        Color[] ceremonial={new("#7a5161"),new("#466880"),new("#876c43"),
            new("#65618c"),new("#6c7e62")};
        var palette=kit switch {1=>travel,2=>armour,3=>ceremonial,_=>town};
        Color colour=palette[PopulationSpawnPlanner.StableHash(id+":fabric")%palette.Length];
        if(part==0 || part==1) return colour.Darkened(0.25f);
        if(part==4 || part==5) return colour.Darkened(0.08f);
        return colour;
    }

    private Color PartColour(PopulationSpawnPlanner.Placement person,int part,int kit) =>
        part==7 ? HairColour(person.Id)
        : part is 6 or HandsPart || (part==5 && kit==0) ? ResidentSkinColour(person)
        : WardrobeColour(person.Id,part,Math.Max(0,kit));

    private Color ResidentSkinColour(PopulationSpawnPlanner.Placement person)
    {
        if (!_elvenPreview || !IsAltmer(person.Race)) return SkinColour(person.Race);
        var warm=new Color("#ae8e72");
        float variation=(PopulationSpawnPlanner.StableHash(person.Id+":complexion")%13)/100f;
        return warm.Lightened(variation);
    }

    private void RenderPartBatch(int gender,int kit,int part,
        IReadOnlyList<PopulationSpawnPlanner.Placement> people,uint id,int style=-1,Material? sourceMaterial=null)
    {
        bool metal=kit==2 && (part<EsoHumanoidWardrobe.PartCount || part is 8 or 9);
        var original = sourceMaterial ?? _sourceWardrobeMaterials.GetValueOrDefault(id);
        if (_elvenPreview)
        {
            foreach (var person in people)
            {
                if (!_crowdParts.TryGetValue(person.Id, out var parts))
                    _crowdParts.Add(person.Id, parts = new());
                var partMaterial = original ?? new StandardMaterial3D
                {
                    AlbedoColor = PartColour(person, part, kit), Roughness = metal ? 0.58f : 0.86f,
                    Metallic = metal ? 0.33f : 0.02f, CullMode = BaseMaterial3D.CullModeEnum.Disabled
                };
                parts.Add(new EsoVulkhelCrowd.Part(id, part, style, partMaterial));
            }
            return;
        }
        var multi=new MultiMesh
        {
            Mesh=_meshes[id],
            TransformFormat=MultiMesh.TransformFormatEnum.Transform3D,
            UseColors=true,
            InstanceCount=people.Count
        };
        (Transform3D Transform, Color Colour) SlotAt(int index) =>
            (PlacementTransform(people[index]),PartColour(people[index],part,kit));
        for(int i=0;i<people.Count;i++)
        {
            var slot=SlotAt(i);
            multi.SetInstanceTransform(i,slot.Transform);
            multi.SetInstanceColor(i,slot.Colour);
        }
        TrackStaticBatch(multi,people,1,SlotAt);
        var material=new StandardMaterial3D
        {
            AlbedoColor=Colors.White,
            VertexColorUseAsAlbedo=true,
            Roughness=metal?0.58f:0.86f,
            Metallic=metal?0.33f:0.02f,
            CullMode=BaseMaterial3D.CullModeEnum.Disabled
        };
        AddChild(new MultiMeshInstance3D
        {
            Name=$"ESO_{Names[part].Replace(" ","")}_Kit{kit}_Variant{gender}"+
                (style>=0?$"_Style{style}":""),
            Multimesh=multi,
            MaterialOverride=original ?? material
        });
    }

    private bool HasNamedHelmet(PopulationSpawnPlanner.Placement npc,int gender)
    {
        if (_previewOutfits.TryGetValue(npc.Id, out var outfit)) return WearsPreviewHelmet(npc, outfit);
        _people.TryGetValue(npc.Id,out var profile);
        if(EsoHumanoidWardrobe.Choose(npc.Id,profile)!=2)return false;
        int style=EsoHumanoidWardrobe.ArmourStyle(npc.Id);
        return style<2 && _meshes.ContainsKey(
            EsoHumanoidWardrobe.Accessory(gender,style,0));
    }

    private static bool WearsPreviewHelmet(PopulationSpawnPlanner.Placement person, PreviewOutfit outfit) =>
        outfit.Materials.Length > 7 && outfit.Materials[7] != null &&
        PreviewPick(person.Id, "helmet-worn", 3) != 0;

    private void RenderPreviewOutfit(int gender, int kit, PreviewOutfit outfit,
        PopulationSpawnPlanner.Placement[] residents)
    {
        var parts = outfit.Outfit.Parts(gender);
        for (int slot = 0; slot < parts.Length; slot++)
        {
            if (outfit.Materials[slot] is not { } material) continue;
            int part = slot switch { 6 => HandsPart, 7 => 8, 8 => 9, _ => slot };
            var wearers = slot == 7 ? residents.Where(person => WearsPreviewHelmet(person, outfit)).ToArray() : residents;
            if (wearers.Length != 0)
                RenderPartBatch(gender, kit, part, wearers, parts[slot], (int)outfit.Outfit.Appearance, material);
        }
    }

    private void RenderHumanoids()
    {
        for(int gender=0;gender<Parts.Length;gender++)
        {
            if(Parts[gender].Any(id=>!_meshes.ContainsKey(id)))continue;
            var rendered=new List<PopulationSpawnPlanner.Placement>();
            for(int kit=0;kit<EsoHumanoidWardrobe.KitCount;kit++)
            {
                var matches=_placements.Where(p=>
                {
                    if(!CanUseHumanoidBody(p.Race) || Variant(p,_people)!=gender)
                        return false;
                    return ResidentKit(p)==kit;
                }).ToArray();
                if(matches.Length==0)continue;
                var motionOutfit=gender==0&&kit==0
                    ? matches.Where(p=>_motionCandidateIds.Contains(p.Id)).ToArray()
                    : Array.Empty<PopulationSpawnPlanner.Placement>();
                var diplomatOutfit=gender==0&&kit==0&&_diplomatMaterials!=null
                    ? matches.Where(p=>_diplomatResidents.Contains(p.Id)).ToArray()
                    : Array.Empty<PopulationSpawnPlanner.Placement>();
                var baseClothing = matches.Where(p => !_diplomatResidents.Contains(p.Id) &&
                    !_previewOutfits.ContainsKey(p.Id)).ToArray();
                foreach (var group in matches.Where(p => !_diplomatResidents.Contains(p.Id) &&
                    _previewOutfits.ContainsKey(p.Id)).GroupBy(p => _previewOutfits[p.Id]))
                    RenderPreviewOutfit(gender, kit, group.Key, group.ToArray());
                for(int part=0;part<EsoHumanoidWardrobe.PartCount&&baseClothing.Length>0;part++)
                {
                    uint source=EsoHumanoidWardrobe.Source(gender,kit,part);
                    if (_elvenPreview && kit == 2 && part == 5)
                    {
                        // ArmsLower_146 is one-sided. These bilateral sleeves align at both
                        // elbows and have the original gender-specific bare-hand wrist ring.
                        source = gender == 1 && _meshes.ContainsKey(FemaleArmouredSleeves)
                            ? FemaleArmouredSleeves : EsoHumanoidWardrobe.Source(gender, 1, part);
                    }
                    if(!_meshes.ContainsKey(source))
                        source=Parts[gender][part]; // Partial archive failures never dismember NPCs
                    RenderPartBatch(gender,kit,part,baseClothing,source);
                    if(_elvenPreview&&part==5)
                    {
                        uint hands=gender==0?TownHands:FemaleTownHands;
                        if(_meshes.ContainsKey(hands))RenderPartBatch(gender,kit,HandsPart,baseClothing,hands);
                    }
                }
                if(_diplomatMaterials==null&&!_elvenPreview&&motionOutfit.Length>0)
                    RenderPartBatch(gender,kit,HandsPart,motionOutfit,TownHands);
                if(diplomatOutfit.Length>0)
                    for(int part=0;part<DiplomatBodyParts.Length;part++)
                        RenderPartBatch(gender,kit,part==6?HandsPart:part,diplomatOutfit,
                            DiplomatBodyParts[part],(int)DiplomatAppearance,_elvenPreview && part==6 ? null : _diplomatMaterials![part]);
                rendered.AddRange(matches);
                _outfitCounts[kit]+=matches.Length;
            }
            if(rendered.Count==0)continue;
            for(int style=0;style<2;style++)
            {
                int selectedStyle=style;
                var protectedHeads=rendered.Where(p=>!_previewOutfits.ContainsKey(p.Id) && HasNamedHelmet(p,gender) &&
                    EsoHumanoidWardrobe.ArmourStyle(p.Id)==selectedStyle).ToArray();
                if(protectedHeads.Length==0)continue;
                for(int accessoryPart=0;accessoryPart<2;accessoryPart++)
                {
                    uint item=EsoHumanoidWardrobe.Accessory(gender,style,accessoryPart);
                    if(_meshes.ContainsKey(item))
                        RenderPartBatch(gender,2,8+accessoryPart,protectedHeads,item,style);
                }
            }
            foreach(var headGroup in rendered.GroupBy(person=>ResidentHead(person,gender)))
            {
                var residents=headGroup.ToArray();
                var originalFace = headGroup.Key is ElvenMaleHead or ElvenFemaleHead ? _previewHeadMaterials[gender] : null;
                RenderPartBatch(gender,-1,6,residents,headGroup.Key,headGroup.Key==Parts[gender][6]?-1:8,originalFace);
                if(!_elvenPreview && headGroup.Key==Parts[gender][6])
                    RenderFaceFeatures(gender,residents);
            }
            for(int style=0;style<HairStyles[gender].Length;style++)
            {
                int selectedStyle=style;
                var haircuts=rendered.Where(p=>!HasNamedHelmet(p,gender) && ResidentHairStyle(p.Id,gender)==selectedStyle)
                    .GroupBy(p => (Mesh: ResidentHair(p,gender,selectedStyle), Shade: _elvenPreview ? HairColour(p.Id) : Colors.White));
                foreach(var haircut in haircuts)
                {
                    var material = _elvenPreview ? PreviewHair(haircut.Key.Mesh, haircut.Key.Shade) : null;
                    RenderPartBatch(gender,-1,7,haircut.ToArray(),haircut.Key.Mesh,style,material);
                }
            }
            foreach(var person in rendered)_renderedIds.Add(person.Id);
            OriginalBodyCount+=rendered.Count;
        }
        HasOriginalBodies=OriginalBodyCount>0;
        var originalOutfits = _previewOutfits.Where(pair => !_diplomatResidents.Contains(pair.Key))
            .Select(pair => pair.Value.Outfit.Appearance).ToList();
        string materials=originalOutfits.Count != 0
            ? $"{_previewOutfits.Keys.Union(_diplomatResidents).Count()} residents with {originalOutfits.Distinct().Count()} original outfit sets"
            : _diplomatMaterials==null
            ? "test outfit tints"
            : "original Diplomat materials for compatible residents";
        GD.Print($"ESO HUMANOID VISUALS: {OriginalBodyCount}/{_placements.Count} " +
            $"people, {_meshes.Count} GR2 meshes, " +
            $"wardrobe [{string.Join(",",_outfitCounts)}]; " +
            $"{materials}; {(_previewHeadMaterials.All(material => material != null) ? "original face maps" : "provisional face details")}");
    }


    private void TrackStaticBatch(MultiMesh multi, IReadOnlyList<PopulationSpawnPlanner.Placement> people, int entries,
        Func<int, (Transform3D Transform, Color Colour)> source)
    {
        if (_motionCandidateIds.Count == 0 || !people.Any(p => _motionCandidateIds.Contains(p.Id))) return;
        var batch = new StaticBatch(multi, source);
        for (int i = 0; i < people.Count; i++)
        {
            string id = people[i].Id;
            if (!_motionCandidateIds.Contains(id)) continue;
            if (!_staticSlots.TryGetValue(id, out var slots)) _staticSlots[id] = slots = new();
            for (int k = 0; k < entries; k++) slots.Add(batch.Slots[i * entries + k]);
        }
    }

    private sealed class StaticBatch
    {
        internal sealed class Slot(StaticBatch owner, int index, Transform3D transform, Color color)
        {
            internal StaticBatch Owner { get; } = owner;
            internal int Index { get; set; } = index;
            internal Transform3D Transform { get; } = transform;
            internal Color Color { get; } = color;
        }

        private readonly MultiMesh _mesh;
        private int _visible;
        internal Slot[] Slots { get; }

        internal StaticBatch(MultiMesh mesh, Func<int, (Transform3D Transform, Color Colour)> source)
        {
            _mesh = mesh;
            _visible = mesh.InstanceCount;
            Slots = new Slot[_visible];
            for (int i = 0; i < Slots.Length; i++)
            {
                var slot = source(i);
                Slots[i] = new Slot(this, i, slot.Transform, slot.Colour);
            }
        }

        internal void SetVisible(Slot slot, bool visible)
        {
            if ((slot.Index < _visible) == visible) return;
            // MultiMesh displays a prefix. Swap across its boundary so other
            // residents retain their own transforms and colors.
            int boundary = visible ? _visible : _visible - 1;
            var other = Slots[boundary];
            if (other != slot)
            {
                int former = slot.Index;
                Slots[former] = other;
                Slots[boundary] = slot;
                other.Index = former;
                slot.Index = boundary;
                _mesh.SetInstanceTransform(former, other.Transform);
                _mesh.SetInstanceColor(former, other.Color);
                _mesh.SetInstanceTransform(boundary, slot.Transform);
                _mesh.SetInstanceColor(boundary, slot.Color);
            }
            _visible += visible ? 1 : -1;
            _mesh.VisibleInstanceCount = _visible;
        }
    }

    public override void _ExitTree() { _stopping = true; }
}
