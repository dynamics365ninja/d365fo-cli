using D365FO.Core;
using D365FO.Core.Analysis;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Models;

public sealed class ModelsListCommand : Command<ModelsListCommand.Settings>
{
    public sealed class Settings : D365OutputSettings { }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var items = RepoFactory.Create().ListModels();
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new { count = items.Count, items }));
    }
}

public sealed class ModelsDepsCommand : Command<ModelsDepsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var deps = RepoFactory.Create().GetModelDependencies(settings.Name);
        return RenderHelpers.Render(kind, deps is null
            ? ToolResult<object>.Fail("MODEL_NOT_FOUND", $"Model '{settings.Name}' not found.")
            : ToolResult<object>.Success(deps));
    }
}

/// <summary>
/// Graph metrics (fan-in, fan-out, instability, cycles) over
/// <c>ModelDependencies</c> — ROADMAP §6.2.
/// </summary>
public sealed class ModelsCouplingCommand : Command<ModelsCouplingCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandOption("-n|--top <N>")]
        [System.ComponentModel.Description("Rows to return in the ranking (default 20).")]
        public int TopN { get; init; } = 20;

        [CommandOption("--only-cycles")]
        [System.ComponentModel.Description("Skip the per-model ranking and return only detected dependency cycles.")]
        public bool OnlyCycles { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var graph = RepoFactory.Create().GetDependencyGraph();
        var report = CouplingAnalyzer.Analyse(graph);
        var top = report.Nodes.Take(settings.TopN);
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            modelCount = report.Nodes.Count,
            cycleCount = report.Cycles.Count,
            cycles = report.Cycles,
            top = settings.OnlyCycles
                ? Array.Empty<object>()
                : top.Select(n => new
                {
                    name = n.Name,
                    fanIn = n.FanIn,
                    fanOut = n.FanOut,
                    instability = Math.Round(n.Instability, 3),
                }).ToArray(),
        }));
    }
}

/// <summary><c>d365fo models objects</c> — every indexed object of one model.</summary>
public sealed class ModelsObjectsCommand : Command<ModelsObjectsCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<MODEL>")]
        public string Model { get; init; } = "";

        [CommandOption("--kind <KIND>")]
        [System.ComponentModel.Description("Only objects of this kind: Class, Table, Form, Edt, Enum, MenuItem, DataEntity, View, Query, Map, Report, Service, ServiceGroup, SecurityRole, SecurityDuty, SecurityPrivilege, SecurityPolicy, ConfigurationKey, Tile, Workspace, BusinessEvent, WorkflowType, Extension, Kpi, AggregateMeasurement, AggregateDimension, LicenseCode, MacroDictionary or Resource.")]
        public string? Kind { get; init; }

        [CommandOption("--with-methods")]
        [System.ComponentModel.Description("For each class, also read its XML for its access modifier and its methods with their line counts.")]
        public bool WithMethods { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind,
            D365FO.Core.Index.ModelObjectLister.List(RepoFactory.Create(), settings.Model, settings.Kind, settings.WithMethods));
    }
}

/// <summary>
/// <c>d365fo models create &lt;NAME&gt;</c>: a new model folder with its descriptor, optionally linked into
/// PackagesLocalDirectory and added to D365FO_CUSTOM_MODELS.
/// </summary>
public sealed class ModelsCreateCommand : Command<ModelsCreateCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Model name. Also the package (module) name.")]
        public string Name { get; init; } = "";

        [CommandOption("--publisher <PUBLISHER>")]
        [System.ComponentModel.Description("Publisher written in the descriptor. Required.")]
        public string? Publisher { get; init; }

        [CommandOption("--layer <LAYER>")]
        [System.ComponentModel.Description("Layer: usr (default), cus, var, isv, …")]
        public string Layer { get; init; } = "usr";

        [CommandOption("--reference <MODULE>")]
        [System.ComponentModel.Description("Module the model references (repeatable). ApplicationPlatform, ApplicationFoundation and ApplicationSuite are always added.")]
        public string[]? Reference { get; init; }

        [CommandOption("--description <TEXT>")]
        [System.ComponentModel.Description("Description written in the descriptor.")]
        public string? Description { get; init; }

        [CommandOption("--root <PATH>")]
        [System.ComponentModel.Description("Folder to create the package in. Defaults to the first D365FO_CUSTOM_PACKAGES_PATH entry, else D365FO_PACKAGES_PATH.")]
        public string? Root { get; init; }

        [CommandOption("--link")]
        [System.ComponentModel.Description("Also link the package into D365FO_PACKAGES_PATH (a junction on Windows), so Visual Studio and the build see a model kept in a source folder.")]
        public bool Link { get; init; }

        [CommandOption("--add-to-custom-models")]
        [System.ComponentModel.Description("Also add the model to D365FO_CUSTOM_MODELS in settings.json.")]
        public bool AddToCustomModels { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        return RenderHelpers.Render(kind, Create(settings, D365FoSettings.FromEnvironment()));
    }

    internal static ToolResult<object> Create(Settings settings, D365FoSettings cfg)
    {
        var name = settings.Name.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[A-Za-z][A-Za-z0-9_]*$"))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{name}' is not a valid model name: a letter, then letters, digits or _.");
        if (string.IsNullOrWhiteSpace(settings.Publisher))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--publisher is required.");
        if (D365FO.Core.Scaffolding.ModelDescriptor.LayerOrdinal(settings.Layer) is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Unknown layer '{settings.Layer}'.",
                $"Layers: {string.Join(", ", D365FO.Core.Scaffolding.ModelDescriptor.Layers)}.");

        var root = settings.Root ?? cfg.WritablePackagesPaths.FirstOrDefault() ?? cfg.PackagesPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return ToolResult<object>.Fail("PACKAGES_PATH_NOT_FOUND", $"The folder to create the model in does not exist: '{root}'.",
                "Pass --root, or set D365FO_CUSTOM_PACKAGES_PATH or D365FO_PACKAGES_PATH.");
        try { D365FO.Core.Guardrails.PathGuard.EnsureWritable(Path.Combine(root, name), cfg); }
        catch (D365FO.Core.Guardrails.ReadOnlyRootException ex)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelReadOnly, ex.Message, "Pass --root with a folder of your own.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                "The root must be D365FO_PACKAGES_PATH, the workspace or a D365FO_CUSTOM_PACKAGES_PATH entry.");
        }

        var roots = cfg.ModelRoots.Append(root).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var existing = D365FO.Core.Scaffolding.ModelDescriptor.Find(roots, name) ?? D365FO.Core.Index.IndexSync.FindModelDir(roots, name);
        if (existing is not null)
            return ToolResult<object>.Fail("ALREADY_EXISTS", $"Model '{name}' exists already: {existing}.");
        var linkPath = settings.Link && !string.IsNullOrWhiteSpace(cfg.PackagesPath) ? Path.Combine(cfg.PackagesPath!, name) : null;
        if (settings.Link && linkPath is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--link needs D365FO_PACKAGES_PATH, the folder to link into.");
        if (linkPath is not null && (Directory.Exists(linkPath) || File.Exists(linkPath))
            && !string.Equals(Path.GetFullPath(root), Path.GetFullPath(cfg.PackagesPath!), StringComparison.OrdinalIgnoreCase))
            return ToolResult<object>.Fail("ALREADY_EXISTS", $"{linkPath} exists already, so the link cannot be made.");

        var references = D365FO.Core.Eval.L3ModelProvisioner.StandardModuleReferences.Concat(settings.Reference ?? []).ToList();
        var warnings = new List<string>();
        foreach (var reference in references.Skip(3).Where(r => D365FO.Core.Scaffolding.ModelDescriptor.Find(cfg.ModelRoots, r) is null
                     && D365FO.Core.Index.IndexSync.FindModelDir(cfg.ModelRoots, r) is null))
            warnings.Add($"No package or model named '{reference}' was found under the model roots; check the reference.");

        var created = D365FO.Core.Scaffolding.ModelDescriptor.Create(root, name, settings.Publisher!.Trim(), settings.Layer, references,
            settings.Description, usedIds: D365FO.Core.Scaffolding.ModelDescriptor.UsedIds(roots));

        string? linked = null;
        if (linkPath is not null && !string.Equals(Path.GetFullPath(root), Path.GetFullPath(cfg.PackagesPath!), StringComparison.OrdinalIgnoreCase))
        {
            if (D365FO.Core.Scaffolding.DirectoryLinks.Create(linkPath, created.PackageFolder) is { } linkError)
                warnings.Add($"The model was created, but the link {linkPath} was not: {linkError}");
            else
                linked = linkPath;
        }

        SettingsEditor.Result? custom = null;
        if (settings.AddToCustomModels)
        {
            custom = SettingsEditor.Apply("D365FO_CUSTOM_MODELS", SettingsEditor.Action.Add, name, profile: null);
            if (custom.EffectiveSource is not null && custom.EffectiveSource != "settings")
                warnings.Add($"D365FO_CUSTOM_MODELS is taken from {custom.EffectiveSource}, so add '{name}' there too.");
        }

        return ToolResult<object>.Success(new
        {
            model = name,
            packageFolder = created.PackageFolder,
            modelFolder = created.ModelFolder,
            descriptor = created.DescriptorPath,
            id = created.Id,
            layer = settings.Layer.ToLowerInvariant(),
            references,
            linked,
            customModels = custom?.After,
            next = new[]
            {
                $"Create a Visual Studio project for {name}, or add objects with `d365fo generate … --install-to {name}`.",
                $"After the first object: `d365fo index refresh --model {name}`.",
            },
        }, warnings.Count > 0 ? warnings : null);
    }
}

/// <summary>
/// <c>d365fo models descriptor &lt;MODEL&gt;</c>: add or remove module references and InternalsVisibleTo
/// entries in a custom model's descriptor.
/// </summary>
public sealed class ModelsDescriptorCommand : Command<ModelsDescriptorCommand.Settings>
{
    public sealed class Settings : D365OutputSettings
    {
        [CommandArgument(0, "<MODEL>")]
        [System.ComponentModel.Description("Custom model whose descriptor to change.")]
        public string Model { get; init; } = "";

        [CommandOption("--add-reference <MODULE>")]
        [System.ComponentModel.Description("Module to add to ModuleReferences (repeatable).")]
        public string[]? AddReference { get; init; }

        [CommandOption("--remove-reference <MODULE>")]
        [System.ComponentModel.Description("Module to remove from ModuleReferences (repeatable).")]
        public string[]? RemoveReference { get; init; }

        [CommandOption("--add-internals-visible-to <MODEL>")]
        [System.ComponentModel.Description("Model that may use this model's internal classes and methods, such as its test model (repeatable).")]
        public string[]? AddInternalsVisibleTo { get; init; }

        [CommandOption("--remove-internals-visible-to <MODEL>")]
        [System.ComponentModel.Description("Model to remove from InternalsVisibleTo (repeatable).")]
        public string[]? RemoveInternalsVisibleTo { get; init; }
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        D365FO.Core.Index.MetadataRepository? repo = null;
        try { repo = RepoFactory.Create(); } catch { /* the setting decides then */ }
        return RenderHelpers.Render(kind, Change(settings, D365FoSettings.FromEnvironment(), repo));
    }

    internal static ToolResult<object> Change(Settings settings, D365FoSettings cfg, D365FO.Core.Index.MetadataRepository? repo)
    {
        if ((settings.AddReference?.Length ?? 0) + (settings.RemoveReference?.Length ?? 0)
            + (settings.AddInternalsVisibleTo?.Length ?? 0) + (settings.RemoveInternalsVisibleTo?.Length ?? 0) == 0)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "Nothing to change.",
                "Pass --add-reference, --remove-reference, --add-internals-visible-to or --remove-internals-visible-to.");

        var model = settings.Model.Trim();
        var isCustom = repo?.ListModels().FirstOrDefault(m => string.Equals(m.Name, model, StringComparison.OrdinalIgnoreCase))?.IsCustom
                       ?? new ModelMatcher(cfg.CustomModels).IsMatch(model);
        if (!isCustom)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"Model '{model}' is not a custom model, so its descriptor is not changed.",
                "Add it to D365FO_CUSTOM_MODELS (`d365fo config set D365FO_CUSTOM_MODELS --add <MODEL>`) if you own it.");

        var path = D365FO.Core.Scaffolding.ModelDescriptor.Find(cfg.ModelRoots, model);
        if (path is null)
            return ToolResult<object>.Fail("MODEL_NOT_FOUND", $"No descriptor for model '{model}' was found under the model roots.",
                "The descriptor is <root>\\<Package>\\Descriptor\\<Model>.xml; check D365FO_CUSTOM_PACKAGES_PATH.");

        if (D365FO.Core.Guardrails.PathGuard.ReadOnlyRootOf(path, cfg) is { } readOnlyRoot)
            return ToolResult<object>.Fail(D365FoErrorCodes.ModelReadOnly,
                new D365FO.Core.Guardrails.ReadOnlyRootException(path, readOnlyRoot).Message);

        try
        {
            var edited = D365FO.Core.Scaffolding.ModelDescriptor.Edit(path,
                settings.AddReference, settings.RemoveReference, settings.AddInternalsVisibleTo, settings.RemoveInternalsVisibleTo);
            var warnings = new List<string>(edited.Unchanged);
            if (edited.AddedReferences.Count + edited.RemovedReferences.Count > 0)
                warnings.Add("A changed reference list takes effect after Visual Studio reloads the model and a full build of it.");
            return ToolResult<object>.Success(new
            {
                model,
                descriptor = path,
                changed = edited.Changed,
                addedReferences = edited.AddedReferences,
                removedReferences = edited.RemovedReferences,
                addedInternalsVisibleTo = edited.AddedInternalsVisibleTo,
                removedInternalsVisibleTo = edited.RemovedInternalsVisibleTo,
            }, warnings.Count > 0 ? warnings : null);
        }
        catch (Exception ex) when (ex is IOException or System.Xml.XmlException or InvalidDataException or UnauthorizedAccessException)
        {
            return ToolResult<object>.Fail("METADATA_READ_FAILED", $"Could not change {path}: {ex.Message}");
        }
    }
}
