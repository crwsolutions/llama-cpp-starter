using System.Text.Json;
using LlamaCppStarterApp.Models;
using LlamaCppStarterApp.Repositories;

namespace LlamaCppStarterApp.Services;

public class ModelScannerService
{
    private const string GlobalLaunchDefaultsSetting = "GlobalLaunchDefaults";

    private readonly IModelRepository _modelRepository;
    private readonly IProfileRepository _profileRepository;
    private readonly IAppSettingsRepository _appSettings;

    public ModelScannerService(IModelRepository modelRepository, IProfileRepository profileRepository, IAppSettingsRepository appSettings)
    {
        _modelRepository = modelRepository;
        _profileRepository = profileRepository;
        _appSettings = appSettings;
    }

    /// <summary>Number of companion files (projector/draft/MTP) kept out of the model list during the last scan.</summary>
    public int SkippedCompanionCount { get; private set; }

    /// <summary>
    /// Recursively scan for *.gguf (reparse points/system files are skipped).
    /// Exclusion: projector/draft/MTP names + standalone spec architectures (GGUF read per file).
    /// Upsert on Path (incl. ModelId/MetadataJson); files that disappeared from this folder are deleted.
    /// Models without a Default profile are seeded with the app-global launch defaults.
    /// </summary>
    public async Task<List<Model>> ScanAsync(string directory)
    {
        var models = new List<Model>();
        var skippedCompanions = 0;
        var scannedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        if (Directory.Exists(directory))
        {
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint
            };
            var dirs = Directory.EnumerateFiles(directory, "*.gguf", options)
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

            // Split (multipart) GGUF sets: only the first part (-00001-of-…) is a model;
            // llama-server loads the rest automatically. Sum their sizes for the entry.
            var splitSizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in Directory.EnumerateFiles(directory, "*.gguf", options))
            {
                if (ModelCompanionService.IsSplitPart(file) && !ModelCompanionService.IsFirstSplitPart(file))
                {
                    var key = ModelCompanionService.SplitSetKey(file);
                    if (key is not null)
                    {
                        splitSizes[key] = splitSizes.GetValueOrDefault(key) + new FileInfo(file).Length;
                    }
                }
            }

            foreach (var file in dirs)
            {
                if (!IsModelGguf(file))
                {
                    skippedCompanions++;
                    continue;
                }

                // Skip later parts of a split set (they are not standalone models).
                if (ModelCompanionService.IsSplitPart(file) && !ModelCompanionService.IsFirstSplitPart(file))
                {
                    continue;
                }

                var extraBytes = 0L;
                if (ModelCompanionService.IsSplitPart(file))
                {
                    var key = ModelCompanionService.SplitSetKey(file);
                    if (key is not null)
                    {
                        splitSizes.TryGetValue(key, out extraBytes);
                    }
                }

                models.Add(await Task.Run(() => BuildModel(directory, file, scannedAt, extraBytes)));
            }
        }

        SkippedCompanionCount = skippedCompanions;

        await _modelRepository.UpsertManyAsync(models);

        // Remove files that disappeared from this folder (only within the scanned folder)
        var dirPrefix = directory.Replace('\\', '/').TrimEnd('/').ToLowerInvariant() + "/";
        var existingPaths = models.Select(m => m.Path.Replace('\\', '/').ToLowerInvariant()).ToHashSet();
        var all = await _modelRepository.GetAllAsync();
        foreach (var model in all)
        {
            var path = model.Path.Replace('\\', '/').ToLowerInvariant();
            if (path.StartsWith(dirPrefix, StringComparison.Ordinal) && !existingPaths.Contains(path))
            {
                await _modelRepository.DeleteAsync(model.Id);
            }
        }

        // Default profile seeding: only the still-existing DB rows from the scanned folder
        // (the local upsert list has no autoincrement Ids yet).
        all = await _modelRepository.GetAllAsync();
        var scannedDbModels = all
            .Where(m => m.Path.Replace('\\', '/').ToLowerInvariant().StartsWith(dirPrefix, StringComparison.Ordinal))
            .ToList();
        await SeedDefaultProfilesAsync(scannedDbModels);

        return all;
    }

    private static Model BuildModel(string root, string file, long scannedAt, long extraSplitBytes = 0)
    {
        var metadata = GgufMetadataReader.TryRead(file);
        var quant = ModelCompanionService.InferQuant(file);
        if (string.IsNullOrWhiteSpace(quant))
        {
            var fileType = metadata.TryGetValue("general.file_type", out var value) ? value?.ToString() ?? string.Empty : string.Empty;
            quant = string.IsNullOrWhiteSpace(fileType) ? "unknown" : fileType.ToUpperInvariant();
        }

        // Strip the split suffix (-NNNNN-of-MMMMM) from the display name so a split
        // model reads as "Qwen4 35B A3B UD Q4 K M", not "... 00001 Of 00002".
        var displayName = Path.GetFileNameWithoutExtension(file);
        if (ModelCompanionService.IsSplitPart(file))
        {
            var setKey = ModelCompanionService.SplitSetKey(file);
            if (!string.IsNullOrEmpty(setKey))
            {
                displayName = setKey;
            }
        }

        return new Model
        {
            Path = file,
            ModelId = ModelCompanionService.ModelIdForPath(root, file),
            Name = ModelCompanionService.FriendlyName(displayName),
            Quant = quant,
            SizeBytes = new FileInfo(file).Length + extraSplitBytes,
            MmprojPath = FindMmproj(Path.GetDirectoryName(file)),
            ScannedAt = scannedAt,
            MetadataJson = BuildMetadataJson(file, quant, scannedAt, metadata)
        };
    }

    /// <summary>
    /// Metadata JSON blob with exactly the 9 specified fields (source: GGUF header + file name).
    /// Corrupt/unreadable non-GGUF → ggufMetadataAvailable=false + "unknown" fields (must not crash).
    /// </summary>
    public static string BuildMetadataJson(string file, string quant, long scannedAt, IReadOnlyDictionary<string, object?> metadata)
    {
        var architecture = metadata.TryGetValue("general.architecture", out var architectureValue)
            ? architectureValue?.ToString() ?? string.Empty
            : string.Empty;
        var contextLength = ModelCapabilityService.ContextLength(metadata, architecture);

        var fields = new Dictionary<string, object?>
        {
            ["sourceFolder"] = Path.GetDirectoryName(Path.GetFullPath(file)) ?? string.Empty,
            ["modelFile"] = file,
            ["quant"] = quant,
            ["registeredAt"] = scannedAt,
            ["ggufMetadataAvailable"] = metadata.Count > 0
        };
        fields["ggufArchitecture"] = string.IsNullOrWhiteSpace(architecture) ? "unknown" : architecture;
        fields["ggufQuantization"] = string.IsNullOrWhiteSpace(quant) ? "unknown" : quant;
        if (contextLength > 0)
        {
            fields["ggufContextLength"] = contextLength;
        }
        fields["ggufHasChatTemplate"] = metadata.ContainsKey("tokenizer.chat_template");

        return JsonSerializer.Serialize(fields, new JsonSerializerOptions
        {
            WriteIndented = false,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
    }

    /// <summary>
    /// A .gguf file is a model unless its name is a projector/draft/MTP head
    /// or its GGUF header contains a standalone spec architecture (eagle3/dflash/*-assistant).
    /// </summary>
    public static bool IsModelGguf(string file)
    {
        var name = Path.GetFileName(file);

        var looksLikeVisionProjectorName = !ModelCompanionService.LooksLikeVisionProjectorName(name);
        var looksLikeDraftOrMtpHeadName = !ModelCompanionService.LooksLikeDraftOrMtpHeadName(name);
        var hasStandaloneSpeculativeArchitecture = !ModelCompanionService.HasStandaloneSpeculativeArchitecture(file);

        var result = name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            &&  looksLikeVisionProjectorName
            //&& looksLikeDraftOrMtpHeadName
            &&  hasStandaloneSpeculativeArchitecture;

        return result;
    }

    /// <summary>
    /// Launch-default seed for a model: GlobalLaunchDefaults from AppSettings
    /// (fallback: app-global defaults); for models WITHOUT MTP (nextn) the speculative
    /// fields are cleared (no --spec-type/--spec-draft-n-max).
    /// </summary>
    public async Task<ProfileParameters> ResolveLaunchDefaultsAsync(Model model)
    {
        // Missing/empty/corrupt AppSettings row (e.g. "{}") → fall back to the app-global defaults.
        var defaultsJson = await _appSettings.GetValueAsync(GlobalLaunchDefaultsSetting);
        var parameters = !string.IsNullOrWhiteSpace(defaultsJson)
            && ProfileParameters.TryParse(defaultsJson, out var parsed, out _)
            && !parsed.IsEmpty()
            ? parsed
            : ProfileParameters.GlobalLaunchDefaults;

        var hasMtp = await Task.Run(() => HasModelMtp(model));
        var seed = hasMtp ? parameters.Clone() : parameters.WithoutMtpSpec();

        // AppSettings rows seeded before the LogColors parameter existed lack the key;
        // every seed must force ANSI colors so the Overview log renders colored.
        seed.LogColors ??= ProfileParameters.GlobalLaunchDefaults.LogColors;
        return seed;
    }

    /// <summary>Same detection as the capability "MTP" chip (per selection, not stored in the metadata blob).</summary>
    public static bool HasModelMtp(Model model)
    {
        var metadata = GgufMetadataReader.TryRead(model.Path);
        var nameText = $"{model.Name} {Path.GetFileName(model.Path)} {model.MetadataJson ?? string.Empty}";
        return ModelCapabilityService.HasMtp(metadata, nameText);
    }

    /// <summary>
    /// Default profile seeding for all scanned models without a Default:
    /// ParamsJson = the launch-default seed (see <see cref="ResolveLaunchDefaultsAsync"/>).
    /// </summary>
    private async Task SeedDefaultProfilesAsync(List<Model> models)
    {
        foreach (var model in models)
        {
            var profiles = await _profileRepository.GetByModelAsync(model.Id);
            if (profiles.Any(p => p.IsDefault))
            {
                continue;
            }

            var seed = await ResolveLaunchDefaultsAsync(model);
            await _profileRepository.UpsertAsync(new Profile
            {
                Name = "Default",
                ModelId = model.Id,
                IsDefault = true,
                Port = 8080,
                ParamsJson = seed.ToJson()
            });
        }
    }

    private static string? FindMmproj(string? folder)
    {
        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
        {
            return null;
        }

        return Directory.EnumerateFiles(folder, "*.gguf")
            .FirstOrDefault(f => f.Contains("mmproj", StringComparison.OrdinalIgnoreCase));
    }
}
