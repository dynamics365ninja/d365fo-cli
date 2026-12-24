using System.Linq;
using D365FO.Core;
using D365FO.Core.Extract;
using D365FO.Core.Index;
using Spectre.Console.Cli;

namespace D365FO.Cli.Commands.Read;

/// <summary>
/// Base for all 'read' commands. Loads the SourcePath from the index and
/// extracts declaration / methods from the AOT XML file.
/// </summary>
public abstract class ReadBaseCommand<TSettings> : Command<TSettings>
    where TSettings : ReadBaseCommand<TSettings>.ReadSettings
{
    public abstract class ReadSettings : D365OutputSettings
    {
        [CommandArgument(0, "<NAME>")]
        public string Name { get; init; } = "";

        [CommandOption("--method <NAME>")]
        [System.ComponentModel.Description("If set, return only the source of this method. On a form, also takes the owner-qualified name `find refs` reports (e.g. CustTable.init).")]
        public string? Method { get; init; }

        [CommandOption("--declaration")]
        [System.ComponentModel.Description("Return only the top-level declaration block.")]
        public bool DeclarationOnly { get; init; }

        [CommandOption("--lines <RANGE>")]
        [System.ComponentModel.Description("Return only lines in the given 1-based inclusive range (e.g. 10-40). Requires --method.")]
        public string? Lines { get; init; }

        [CommandOption("--around <REGEX>")]
        [System.ComponentModel.Description("Return only lines matching the regex plus 3 lines of context. Requires --method.")]
        public string? Around { get; init; }
    }

    protected abstract (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name);

    public override int Execute(CommandContext ctx, TSettings settings)
    {
        var kind = OutputMode.Resolve(settings.Output);
        var repo = RepoFactory.Create();
        var (path, objKind, notFoundCode) = ResolveTarget(repo, settings.Name);

        if (string.IsNullOrEmpty(path))
        {
            return RenderHelpers.Render(kind,
                ToolResult<object>.Fail(notFoundCode, $"{objKind} '{settings.Name}' has no source in the index."));
        }

        var src = XppSourceReader.Read(path!);
        if (src is null)
        {
            return RenderHelpers.Render(kind,
                ToolResult<object>.Fail("SOURCE_UNREADABLE", $"Could not read X++ source at {path}."));
        }

        if (!string.IsNullOrWhiteSpace(settings.Method))
        {
            var m = XppSourceReader.FindMember(src, settings.Method!);
            if (m is null)
            {
                // A method callers use on a table is often not in the table's file at all: an
                // [ExtensionOf] class in another model adds it.
                IReadOnlyList<string> extensions = Array.Empty<string>();
                try { extensions = repo.GetExtensionClassesDeclaring(settings.Name, settings.Method!); }
                catch { /* the hint below still lists the object's own methods */ }
                return RenderHelpers.Render(kind,
                    ToolResult<object>.Fail("METHOD_NOT_FOUND",
                        $"Method '{settings.Method}' not found in the file of {objKind} '{settings.Name}' ({path})." +
                        (extensions.Count > 0 ? $" It is added by extension class(es): {string.Join(", ", extensions)}." : ""),
                        extensions.Count > 0
                            ? $"Read it there: `d365fo read class {extensions[0]} --method {settings.Method}`."
                            : $"Available methods: {string.Join(", ", src.Methods.Select(x => x.Name).Take(20))}"));
            }

            return RenderMethod(kind, objKind, settings.Name, src, m, settings.Lines, settings.Around);
        }

        if ((settings.Lines ?? settings.Around) is not null)
        {
            return RenderHelpers.Render(kind,
                ToolResult<object>.Fail("INVALID_ARGS", "--lines / --around require --method."));
        }

        if (settings.DeclarationOnly)
        {
            return RenderHelpers.Render(kind, ToolResult<object>.Success(new
            {
                kind = objKind, name = settings.Name, path = src.Path,
                declaration = src.Declaration
            }));
        }

        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            kind = objKind,
            name = settings.Name,
            path = src.Path,
            declaration = src.Declaration,
            methodCount = src.Methods.Count,
            methods = src.Methods
        }));
    }

    /// <summary>
    /// One method's source, optionally sliced by <paramref name="lines"/> or <paramref name="around"/>.
    /// Shared with <c>get method</c>, so the alias and the command it stands for answer alike.
    /// </summary>
    internal static int RenderMethod(OutputMode.Kind kind, string objKind, string name,
        XppSourceReader.SourceResult src, XppSourceReader.SourceBlock m, string? lines, string? around)
    {
        var body = m.Body;
        string? sliced = null;
        if (!string.IsNullOrWhiteSpace(lines))
        {
            var parts = lines.Split('-', 2);
            if (parts.Length == 2
                && int.TryParse(parts[0], out var from)
                && int.TryParse(parts[1], out var to))
            {
                sliced = XppSourceReader.Slice(body, from, to);
            }
            else
            {
                return RenderHelpers.Render(kind,
                    ToolResult<object>.Fail("INVALID_RANGE",
                        $"--lines expects FROM-TO (e.g. 10-40); got '{lines}'."));
            }
        }
        else if (!string.IsNullOrWhiteSpace(around))
        {
            sliced = XppSourceReader.AroundPattern(body, around!, 3);
        }

        // Read from the whole body, not the slice: the declaration and the flight checks may lie
        // outside the lines asked for.
        var shape = D365FO.Core.Analysis.MethodShape.FromSource(m.Name, body);
        return RenderHelpers.Render(kind, ToolResult<object>.Success(new
        {
            kind = objKind, name, path = src.Path,
            method = m.Name,
            signature = shape?.Signature,
            access = shape?.Access,
            @static = shape?.Static == true ? true : (bool?)null,
            returnType = shape?.ReturnType,
            parameters = shape?.Parameters,
            flights = shape?.Flights is { Count: > 0 } flights ? flights : null,
            features = shape?.Features is { Count: > 0 } features ? features : null,
            source = sliced ?? body
        }));
    }
}

public sealed class ReadClassCommand : ReadBaseCommand<ReadClassCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
    {
        var d = repo.GetClassDetails(name);
        return (d?.Class?.SourcePath, "class", "CLASS_NOT_FOUND");
    }
}

public sealed class ReadTableCommand : ReadBaseCommand<ReadTableCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
    {
        var d = repo.GetTableDetails(name);
        return (d?.Table?.SourcePath, "table", "TABLE_NOT_FOUND");
    }
}

public sealed class ReadFormCommand : ReadBaseCommand<ReadFormCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
    {
        var d = repo.GetForm(name);
        return (d?.Form?.SourcePath, "form", "FORM_NOT_FOUND");
    }
}

public sealed class ReadViewCommand : ReadBaseCommand<ReadViewCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
        => (repo.GetView(name)?.View.SourcePath, "view", D365FoErrorCodes.ViewNotFound);
}

public sealed class ReadQueryCommand : ReadBaseCommand<ReadQueryCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
        => (repo.GetQuery(name)?.Query.SourcePath, "query", D365FoErrorCodes.QueryNotFound);
}

public sealed class ReadEntityCommand : ReadBaseCommand<ReadEntityCommand.Settings>
{
    public sealed class Settings : ReadSettings { }
    protected override (string? SourcePath, string Kind, string NotFoundCode) ResolveTarget(MetadataRepository repo, string name)
        => (repo.GetDataEntity(name)?.Entity.SourcePath, "entity", D365FoErrorCodes.EntityNotFound);
}
