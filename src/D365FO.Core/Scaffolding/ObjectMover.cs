using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using D365FO.Core.Index;
using D365FO.Core.ObjectTypes;
using static D365FO.Core.ObjectTypes.ObjectTypeRegistry;
using D365FO.Core.Validation;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// <c>move &lt;KIND&gt; &lt;NAME&gt; --to-model &lt;M&gt;</c>: move an object's file from one custom model to
/// another, optionally under a new name (classes), keeping its version-control history.
/// </summary>
/// <remarks>
/// <para>
/// This works on the files, not through the metadata provider: a create in one model and a
/// delete in the other would leave version control an add and a delete, and the history of the
/// file would stop at the move. <c>tf rename</c> (TFVC) or <c>git mv</c> records a rename.
/// </para>
/// <para>
/// The file is changed as text, so its layout (CRLF, tabs, CDATA) stays as it was. A class
/// renamed on the way gets the new name in its <c>&lt;Name&gt;</c>, its declaration and every
/// self-reference in its source (<c>new Old()</c>, <c>Old::construct()</c>), outside strings
/// and comments. Other objects are not changed; their references are listed.
/// </para>
/// </remarks>
public static class ObjectMover
{
    /// <summary>What to move, and where.</summary>
    /// <param name="Kind">Object kind (class, table, form, edt, …).</param>
    /// <param name="Name">Object name.</param>
    /// <param name="ToModel">Custom model to move it to.</param>
    /// <param name="FromModel">Custom model it is in; found from the files when null.</param>
    /// <param name="NewName">Classes only: the name it gets in the new model.</param>
    /// <param name="Vcs">auto (default), tf, git or none.</param>
    /// <param name="DryRun">Report what would happen and change nothing.</param>
    public sealed record Request(string Kind, string Name, string ToModel, string? FromModel = null, string? NewName = null,
        string Vcs = "auto", bool DryRun = false);

    /// <summary>Runs a version-control command; swapped in tests. Returns the exit code and the output.</summary>
    public static Func<string, IReadOnlyList<string>, string, (int ExitCode, string Output)> RunTool { get; set; } = RunProcess;

    /// <summary>Move the object. Both models must be custom models with folders under <paramref name="roots"/>.</summary>
    public static ToolResult<object> Move(Request request, IReadOnlyList<string> roots, Func<string, bool> isCustomModel, MetadataRepository? repo)
    {
        var type = string.IsNullOrWhiteSpace(request.Kind) ? null : ObjectTypeRegistry.Find(request.Kind);
        if (type is null)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{request.Kind}' is not an object kind.");
        var folder = type.AotSubfolder;
        var isClass = type.Kind == "class";
        var newName = string.IsNullOrWhiteSpace(request.NewName) ? null : request.NewName.Trim();
        if (newName is not null && !isClass)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "--rename applies to classes only.",
                "Move the object under its own name; rename other kinds in Visual Studio.");
        if (newName is not null && !Regex.IsMatch(newName, @"^[A-Za-z_]\w*$"))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{newName}' is not a valid X++ identifier.");
        if (!isCustomModel(request.ToModel))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Model '{request.ToModel}' is not a custom model.",
                "Add it to D365FO_CUSTOM_MODELS if you own it (`d365fo config set D365FO_CUSTOM_MODELS --add <MODEL>`).");

        var toDir = IndexSync.FindWritableModelDir(roots, request.ToModel);
        if (toDir is null)
            return ToolResult<object>.Fail("MODEL_NOT_FOUND", $"No folder for model '{request.ToModel}' was found under the model roots.",
                "`d365fo models create` makes one.");

        // Where the object is now: the model named, or the one custom model whose folder has the file.
        var candidates = new List<(string Model, string Path)>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            foreach (var dir in IndexSync.EnumerateModelDirs(root, request.FromModel))
            {
                var model = Path.GetFileName(dir);
                var file = Path.Combine(dir, folder, request.Name + ".xml");
                if (File.Exists(file) && !candidates.Any(c => SameFile(c.Path, file))) candidates.Add((model, file));
            }
        }
        candidates = candidates.Where(c => isCustomModel(c.Model)).ToList();
        if (candidates.Count == 0)
            return ToolResult<object>.Fail("NOT_FOUND",
                $"No {type.Kind} '{request.Name}' was found in {(request.FromModel is null ? "a custom model" : $"model '{request.FromModel}'")}.",
                "Only an object of a custom model can be moved; pass --from-model when the index is behind.");
        if (candidates.Count > 1)
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"'{request.Name}' is in several custom models: {string.Join(", ", candidates.Select(c => c.Model))}.", "Pass --from-model.");
        var (fromModel, fromPath) = candidates[0];
        if (string.Equals(fromModel, request.ToModel, StringComparison.OrdinalIgnoreCase))
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"'{request.Name}' is in model '{fromModel}' already.",
                newName is null ? null : $"To rename it in place: `d365fo modify rename class {request.Name} {newName}`.");

        var finalName = newName ?? Path.GetFileNameWithoutExtension(fromPath);
        var toPath = Path.Combine(toDir, folder, finalName + ".xml");
        if (File.Exists(toPath))
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, $"{toPath} exists already.");
        if (newName is not null && repo?.SymbolKinds(newName) is { Count: > 0 } taken)
            return ToolResult<object>.Fail(D365FoErrorCodes.AlreadyExists, $"'{newName}' is already a {string.Join("/", taken)} in the index.");

        foreach (var path in new[] { fromPath, toPath })
        {
            if (Guardrails.PathGuard.ReadOnlyRootOf(path, D365FoSettings.FromEnvironment()) is { } readOnlyRoot)
                return ToolResult<object>.Fail(D365FoErrorCodes.ModelReadOnly,
                    new Guardrails.ReadOnlyRootException(path, readOnlyRoot).Message, "A move writes in both models.");
        }

        // The text to write, worked out before anything moves.
        var original = File.ReadAllText(fromPath);
        // Read now: once the file has moved, fromPath no longer exists.
        var hasBom = HasBom(fromPath);
        var (text, selfReferences) = newName is null ? (original, 0) : RenameClassText(original, request.Name, newName);

        var vcs = ChooseVcs(request.Vcs, fromPath, toPath);
        if (vcs.Failure is not null) return vcs.Failure;

        IReadOnlyList<MetadataRepository.StructuralReference> references = [];
        try { references = repo?.FindStructuralReferences(request.Name) ?? references; } catch { /* listing only */ }

        if (!request.DryRun)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(toPath)!);
            if (vcs.Tool is "tf" or "git")
            {
                var args = vcs.Tool == "tf" ? new[] { "rename", fromPath, toPath } : new[] { "mv", fromPath, toPath };
                var (exit, output) = RunTool(vcs.Tool, args, vcs.WorkingDirectory!);
                if (exit != 0)
                    return ToolResult<object>.Fail("VCS_FAILED", $"`{vcs.Tool} {string.Join(' ', args.Take(1))}` failed: {output.Trim()}",
                        "Nothing was moved. Fix the version-control state, or pass --vcs none to move the file without it.");
            }
            else
            {
                File.Move(fromPath, toPath);
            }
            if (!ReferenceEquals(text, original))
                File.WriteAllText(toPath, text, new UTF8Encoding(hasBom));
        }

        var warnings = new List<string>
        {
            $"The index still has '{request.Name}' in {fromModel}: run `d365fo index refresh --model {fromModel}` and `--model {request.ToModel}`.",
            $"{request.ToModel} must reference every module the object uses (`d365fo models descriptor {request.ToModel} --add-reference <MODULE>`).",
        };
        if (references.Count > 0)
            warnings.Add($"{references.Count} metadata reference(s) to '{request.Name}' are listed in data.references; objects in models that do not reference {request.ToModel} stop compiling.");
        if (newName is not null)
            warnings.Add($"Code in other objects that uses '{request.Name}' is not changed: `d365fo find refs {request.Name}`.");
        if (vcs.Tool == "none")
            warnings.Add("The file was moved without version control, so its history does not follow it.");

        return ToolResult<object>.Success(new
        {
            kind = type.Kind,
            name = request.Name,
            newName,
            fromModel,
            toModel = request.ToModel,
            from = fromPath,
            to = toPath,
            vcs = vcs.Tool,
            dryRun = request.DryRun,
            selfReferencesRewritten = newName is null ? (int?)null : selfReferences,
            references = references.Select(r => new { r.Kind, r.Name, r.Model, r.Via }).ToList(),
        }, warnings);
    }

    /// <summary>
    /// A class's XML with <paramref name="oldName"/> renamed: the root <c>&lt;Name&gt;</c>, and every
    /// whole-word use in its CDATA source outside strings and comments. The rest of the text is untouched.
    /// </summary>
    internal static (string Text, int SelfReferences) RenameClassText(string xml, string oldName, string newName)
    {
        var count = 0;
        var nameTag = new Regex($@"(<AxClass\b[^>]*>\s*<Name>){Regex.Escape(oldName)}(</Name>)", RegexOptions.IgnoreCase);
        var renamed = nameTag.Replace(xml, m => m.Groups[1].Value + newName + m.Groups[2].Value, 1);
        var word = new Regex($@"(?<![\w.]){Regex.Escape(oldName)}\b", RegexOptions.IgnoreCase);
        renamed = Regex.Replace(renamed, @"<!\[CDATA\[(.*?)\]\]>", block =>
        {
            var code = block.Groups[1].Value;
            var masked = XppLexer.Mask(code);
            var matches = word.Matches(masked);
            count += matches.Count;
            var sb = new StringBuilder(code);
            foreach (Match m in matches.Reverse()) sb.Remove(m.Index, m.Length).Insert(m.Index, newName);
            return "<![CDATA[" + sb + "]]>";
        }, RegexOptions.Singleline);
        return (renamed, count);
    }

    private sealed record VcsChoice(string Tool, string? WorkingDirectory, ToolResult<object>? Failure);

    private static VcsChoice ChooseVcs(string requested, string fromPath, string toPath)
    {
        var choice = (requested ?? "auto").Trim().ToLowerInvariant();
        if (choice is not ("auto" or "tf" or "git" or "none"))
            return new("none", null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"--vcs '{requested}' is not auto, tf, git or none."));
        if (choice == "none") return new("none", null, null);

        var fromDir = Path.GetDirectoryName(fromPath)!;
        if (choice is "auto" or "git")
        {
            var (exit, top) = TryRun("git", ["rev-parse", "--show-toplevel"], fromDir);
            var (toExit, toTop) = TryRun("git", ["rev-parse", "--show-toplevel"], NearestExisting(Path.GetDirectoryName(toPath)!));
            var tracked = exit == 0 && TryRun("git", ["ls-files", "--error-unmatch", fromPath], fromDir).ExitCode == 0;
            if (tracked && toExit == 0 && SameFile(top.Trim(), toTop.Trim())) return new("git", top.Trim(), null);
            if (choice == "git")
                return new("git", null, ToolResult<object>.Fail("VCS_FAILED",
                    "--vcs git: the file is not tracked by git, or the two models are not in the same git repository."));
        }
        if (choice is "auto" or "tf")
        {
            var (exit, _) = TryRun("tf", ["vc", "info", fromPath], fromDir);
            if (exit == 0) return new("tf", fromDir, null);
            if (choice == "tf")
                return new("tf", null, ToolResult<object>.Fail("VCS_FAILED",
                    "--vcs tf: `tf vc info` does not know the file. Is tf on PATH, and is the folder mapped in a workspace?"));
        }
        return new("none", null, null);
    }

    private static (int ExitCode, string Output) TryRun(string tool, IReadOnlyList<string> args, string dir)
    {
        try { return RunTool(tool, args, dir); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException) { return (-1, ex.Message); }
    }

    private static (int, string) RunProcess(string tool, IReadOnlyList<string> args, string dir)
    {
        var info = new ProcessStartInfo(tool)
        {
            WorkingDirectory = dir,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        if (!process.WaitForExit(120_000)) { try { process.Kill(); } catch { } return (-1, $"{tool} did not finish in 2 minutes."); }
        return (process.ExitCode, stdout.Result + stderr);
    }

    private static string NearestExisting(string dir)
    {
        var d = dir;
        while (!string.IsNullOrEmpty(d) && !Directory.Exists(d)) d = Path.GetDirectoryName(d);
        return string.IsNullOrEmpty(d) ? dir : d;
    }

    private static bool SameFile(string a, string b)
        => string.Equals(RealPath(a), RealPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The path with every linked folder resolved: a package folder in PackagesLocalDirectory is
    /// often a junction to a source folder that is also a model root, so one file has two paths.
    /// </summary>
    private static string RealPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        try
        {
            var parts = new Stack<string>();
            var current = full;
            while (!string.IsNullOrEmpty(current))
            {
                var info = new DirectoryInfo(current);
                if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
                {
                    var resolved = target.FullName;
                    while (parts.Count > 0) resolved = Path.Combine(resolved, parts.Pop());
                    return resolved;
                }
                var parent = Path.GetDirectoryName(current);
                if (parent is null) break;
                parts.Push(Path.GetFileName(current));
                current = parent;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return full;
    }

    private static bool HasBom(string path)
    {
        try
        {
            using var s = File.OpenRead(path);
            Span<byte> head = stackalloc byte[3];
            return s.Read(head) == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF;
        }
        catch { return false; }
    }
}
