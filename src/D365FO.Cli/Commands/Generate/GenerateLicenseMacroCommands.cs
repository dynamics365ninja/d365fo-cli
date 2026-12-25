using System.Xml.Linq;
using D365FO.Core;
using D365FO.Core.Scaffolding;
using Spectre.Console.Cli;

using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;

namespace D365FO.Cli.Commands.Generate;

/// <summary>Scaffolds an <c>AxLicenseCode</c>, the code an ISV solution's configuration keys hang under.</summary>
public sealed class GenerateLicenseCodeCommand : Command<GenerateLicenseCodeCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("License code name.")]
        public string Name { get; init; } = "";

        [CommandOption("--label <KEY>")]
        public string? Label { get; init; }

        [CommandOption("--certificate <RESOURCE>")]
        [System.ComponentModel.Description("AxResource holding the public key (.cer) of the certificate the licenses are signed with. The ISV route.")]
        public string? Certificate { get; init; }

        [CommandOption("--public-key <NUMBER>")]
        [System.ComponentModel.Description("Numeric PublicKey, as the shipped license codes carry. Pass this or --certificate.")]
        public string? PublicKey { get; init; }

        [CommandOption("--group <GROUP>")]
        [System.ComponentModel.Description("System (default), Module, Access, Language, Partner or Web.")]
        public string? Group { get; init; }

        [CommandOption("--package <PACKAGE>")]
        [System.ComponentModel.Description("AdditionalModules (default), AdvanceManagement, BusinessEssential or BusinessValue.")]
        public string? Package { get; init; }

        [CommandOption("--type <TYPE>")]
        [System.ComponentModel.Description("Boolean (default) or Number.")]
        public string? Type { get; init; }

        [CommandOption("--prerequisite <LICENSE_CODE>")]
        [System.ComponentModel.Description("Repeatable, up to five: a license code that must be enabled first.")]
        public string[] Prerequisites { get; init; } = Array.Empty<string>();
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        XDocument doc;
        try
        {
            doc = LicenseAndMacroScaffolder.LicenseCode(new LicenseCodeSpec(settings.Name, settings.Label, settings.Certificate,
                settings.PublicKey, settings.Group, settings.Package, settings.Type, settings.Prerequisites));
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message));
        }

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.LicenseCode, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        try
        {
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            var warnings = new List<string>();
            if (!string.IsNullOrWhiteSpace(settings.Certificate))
                warnings.Add($"Resources are not indexed, so '{settings.Certificate}' was not checked. Create it with `d365fo generate resource {settings.Certificate} --file-name <cert>.cer --source <path> --type Certificate` if it does not exist yet.");
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxLicenseCode",
                name = settings.Name,
                certificate = settings.Certificate,
                prerequisites = settings.Prerequisites,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            }, warnings);
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}

/// <summary>Scaffolds an <c>AxMacroDictionary</c>: a macro library of <c>#define</c> lines.</summary>
public sealed class GenerateMacroDictionaryCommand : Command<GenerateMacroDictionaryCommand.Settings>
{
    public sealed class Settings : GenerateSettings
    {
        [CommandArgument(0, "<NAME>")]
        [System.ComponentModel.Description("Macro dictionary name, used as #<NAME> where it is included.")]
        public string Name { get; init; } = "";

        [CommandOption("--define <SPEC>")]
        [System.ComponentModel.Description("Repeatable: <Name>=<Value>, written as #define.<Name>(<Value>). Example: --define FmFleetFlight='FmFleetFlight'")]
        public string[] Defines { get; init; } = Array.Empty<string>();
    }

    public override int Execute(CommandContext ctx, Settings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        XDocument doc;
        try
        {
            doc = LicenseAndMacroScaffolder.MacroDictionary(settings.Name,
                settings.Defines.Select(LicenseAndMacroScaffolder.ParseDefine).ToList());
        }
        catch (ArgumentException ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, ex.Message,
                "For a value used in code, a class constant (public const) is usually the better choice: it is type-checked and cross-referenced."));
        }

        if (!GenerateViewCommand.TryResolveOutPath(kind, settings, Folders.MacroDictionary, settings.Name, out var outPath, out var pathFailure))
            return pathFailure;

        try
        {
            var gate = GenerateInstaller.Gate(settings, settings.Name, doc);
            if (gate.Failure is not null) return RenderHelpers.Render(kind, gate.Failure);

            var res = GenerateInstaller.Write(gate, doc, outPath!, settings.Overwrite);
            return GenerateInstaller.Done(kind, gate, settings, new
            {
                kind = "AxMacroDictionary",
                name = settings.Name,
                macros = settings.Defines.Length,
                path = res.Path,
                bytes = res.Bytes,
                backup = res.BackupPath,
                model = settings.InstallTo,
            });
        }
        catch (Exception ex)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed, ex.Message));
        }
    }
}
