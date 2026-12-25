using System.Text;
using System.Xml;
using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Journal;

namespace D365FO.Core.Labels;

/// <summary>
/// <c>d365fo labels export</c> and <c>labels import</c>: a model's label texts out to a file a
/// translator or a translation tool works on, and the translations back in.
/// </summary>
/// <remarks>
/// <para>
/// Two formats. <b>CSV</b> is one row per key with a column per language
/// (<c>File,Key,Comment,en-US,de,…</c>), UTF-8 with a byte order mark so a spreadsheet opens it
/// as Unicode. <b>XLIFF 1.2</b> is one source and one target language, the format translation
/// tools read: a <c>trans-unit</c> per key, its id <c>File:Key</c>, the comment under the key as
/// a <c>note</c>.
/// </para>
/// <para>
/// Import writes only into label files the model already has. A language without its
/// <c>&lt;File&gt;.&lt;lang&gt;.label.txt</c> is reported, not created: a new language also needs
/// its <c>AxLabelFile</c> descriptor, which <c>generate label-file</c> writes. A key that already
/// has a different text is a conflict unless <c>overwrite</c> is set, so a stale export never
/// silently undoes a newer edit. Comments are exported for context and never imported.
/// </para>
/// </remarks>
public static class LabelTransfer
{
    /// <summary>The file formats.</summary>
    public enum Format
    {
        /// <summary>Comma-separated, a column per language.</summary>
        Csv,

        /// <summary>XLIFF 1.2, one source and one target language.</summary>
        Xliff,
    }

    private const string XliffNs = "urn:oasis:names:tc:xliff:document:1.2";

    /// <summary>One entry of a label file: its text and the comment lines under it.</summary>
    internal sealed record Entry(string Text, string? Comment);

    /// <summary>The model's label texts: file → language → key → entry.</summary>
    internal sealed class Texts
    {
        public SortedDictionary<string, SortedDictionary<string, Dictionary<string, Entry>>> Files { get; } =
            new(StringComparer.OrdinalIgnoreCase);

        public IEnumerable<string> Languages(string file) => Files.TryGetValue(file, out var l) ? l.Keys : [];

        public IEnumerable<string> Keys(string file) => Files.TryGetValue(file, out var langs)
            ? langs.Values.SelectMany(k => k.Keys).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)
            : [];

        public Entry? Get(string file, string language, string key) =>
            Files.TryGetValue(file, out var langs) && langs.TryGetValue(language, out var keys)
            && keys.TryGetValue(key, out var e) ? e : null;
    }

    /// <summary>
    /// The model's name and folder: <paramref name="path"/> when given, else the folder called
    /// <paramref name="model"/> under the configured packages roots.
    /// </summary>
    public static (string? Name, string? Root, ToolResult<object>? Failure) ResolveModel(string? model, string? path)
    {
        if (string.IsNullOrWhiteSpace(model) && string.IsNullOrWhiteSpace(path))
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "A model is required.",
                "Pass --model <MODEL>, or --path <MODEL FOLDER>."));
        }

        var root = path;
        if (string.IsNullOrWhiteSpace(root))
        {
            var cfg = D365FoSettings.FromEnvironment();
            var roots = new List<string?>(cfg.CustomPackagesPaths) { cfg.PackagesPath };
            root = IndexSync.FindModelDir(roots, model!);
            if (root is null)
            {
                return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound,
                    $"No model folder called '{model}' under the configured packages roots.",
                    "Check the name with `d365fo models list`, or pass --path <MODEL FOLDER>."));
            }
        }
        else if (!Directory.Exists(root))
        {
            return (null, null, ToolResult<object>.Fail(D365FoErrorCodes.ModelNotFound, $"No model folder at {root}."));
        }

        var name = string.IsNullOrWhiteSpace(model) ? Path.GetFileName(Path.TrimEndingDirectorySeparator(root!)) : model!;
        return (name, root, null);
    }

    /// <summary>Parse <c>csv</c> or <c>xliff</c> (also <c>xlf</c>); null when it is neither.</summary>
    public static Format? ParseFormat(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "csv" => Format.Csv,
        "xliff" or "xlf" => Format.Xliff,
        _ => null,
    };

    /// <summary>The format a file name says, by its extension.</summary>
    public static Format? FormatOfPath(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".csv" => Format.Csv,
        ".xlf" or ".xliff" => Format.Xliff,
        _ => null,
    };

    /// <summary>Every label file of the model, read from disk with the comments under each key.</summary>
    internal static Texts Read(string modelRoot)
    {
        var texts = new Texts();
        var folder = Path.Combine(modelRoot, "AxLabelFile", "LabelResources");
        if (!Directory.Exists(folder)) return texts;

        foreach (var path in Directory.EnumerateFiles(folder, "*.label.txt", SearchOption.AllDirectories))
        {
            var language = LabelFileWriter.LanguageOf(path);
            if (language is null) continue;
            var file = LabelFileWriter.LabelFileIdOf(path);
            if (!texts.Files.TryGetValue(file, out var langs))
                texts.Files[file] = langs = new SortedDictionary<string, Dictionary<string, Entry>>(StringComparer.OrdinalIgnoreCase);
            if (!langs.TryGetValue(language, out var keys))
                langs[language] = keys = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);

            string? lastKey = null;
            foreach (var line in File.ReadLines(path))
            {
                if (line.Length == 0) continue;
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith(';'))
                {
                    // A comment line under a key belongs to that key.
                    if (lastKey is not null && keys.TryGetValue(lastKey, out var e))
                    {
                        var note = trimmed[1..].Trim();
                        keys[lastKey] = e with { Comment = e.Comment is null ? note : e.Comment + "\n" + note };
                    }
                    continue;
                }
                if (char.IsWhiteSpace(line[0])) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var key = line[..eq].Trim().TrimStart('\uFEFF');
                if (key.Length == 0) continue;
                lastKey = keys.ContainsKey(key) ? null : key; // a key defined twice: the first text is kept
                if (lastKey is not null) keys[key] = new Entry(line[(eq + 1)..], null);
            }
        }
        return texts;
    }

    // ------------------------------------------------------------------ export

    /// <summary>Write the model's labels to <paramref name="outPath"/>.</summary>
    /// <param name="modelRoot">The model folder.</param>
    /// <param name="model">Its name, for the answer.</param>
    /// <param name="outPath">The file written.</param>
    /// <param name="format">CSV or XLIFF.</param>
    /// <param name="labelFile">Only this label file, or null for all.</param>
    /// <param name="languages">CSV: the language columns, all when empty.</param>
    /// <param name="sourceLanguage">XLIFF: the source; default <c>en-US</c> when the model has it, else the first language.</param>
    /// <param name="targetLanguage">XLIFF: the target. Required.</param>
    /// <param name="untranslatedOnly">Only keys with no text in the target (XLIFF) or in some language column (CSV).</param>
    /// <param name="force">Replace an existing <paramref name="outPath"/>.</param>
    public static ToolResult<object> Export(
        string modelRoot, string model, string outPath, Format format, string? labelFile,
        IReadOnlyCollection<string>? languages, string? sourceLanguage, string? targetLanguage,
        bool untranslatedOnly, bool force)
    {
        if (File.Exists(outPath) && !force)
        {
            return ToolResult<object>.Fail("FILE_EXISTS", $"{outPath} already exists.",
                "Pass --force to replace it, or choose another --out.");
        }

        var texts = Read(modelRoot);
        var files = texts.Files.Keys.Where(f => labelFile is null || string.Equals(f, labelFile, StringComparison.OrdinalIgnoreCase)).ToList();
        if (files.Count == 0)
        {
            return ToolResult<object>.Fail("FILE_NOT_FOUND",
                labelFile is null ? $"Model '{model}' has no label files." : $"Model '{model}' has no label file '{labelFile}'.",
                texts.Files.Count == 0 ? "`d365fo generate label-file` creates one." : $"Its label files: {string.Join(", ", texts.Files.Keys)}.");
        }

        var all = files.SelectMany(texts.Languages).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
        string content;
        int units;
        object shape;
        if (format == Format.Csv)
        {
            var columns = languages is { Count: > 0 } ? CanonicalLanguages(languages, all) : all;
            var unknown = columns.Where(c => !all.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            if (unknown.Count > 0)
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The model's label files have no language {string.Join(", ", unknown)}.",
                    $"Its languages: {string.Join(", ", all)}.");
            }
            (content, units) = WriteCsv(texts, files, columns, untranslatedOnly);
            shape = new { languages = columns };
        }
        else
        {
            if (string.IsNullOrWhiteSpace(targetLanguage))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "XLIFF needs a target language.",
                    $"Pass --target-lang <LANG>. The model's languages: {string.Join(", ", all)}.");
            }
            var source = string.IsNullOrWhiteSpace(sourceLanguage)
                ? all.FirstOrDefault(l => string.Equals(l, "en-US", StringComparison.OrdinalIgnoreCase)) ?? all[0]
                : CanonicalLanguages([sourceLanguage!], all)[0];
            if (!all.Contains(source, StringComparer.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                    $"The model's label files have no language {source}.", $"Its languages: {string.Join(", ", all)}.");
            }
            var target = CanonicalLanguages([targetLanguage!], all)[0];
            if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase))
            {
                return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, "The source and target language are the same.",
                    "Pass --source-lang and --target-lang with two different languages.");
            }
            (content, units) = WriteXliff(texts, files, source, target, untranslatedOnly);
            shape = new { sourceLanguage = source, targetLanguage = target };
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(outPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: format == Format.Csv));

        return ToolResult<object>.Success(new
        {
            model,
            format = format.ToString().ToLowerInvariant(),
            file = Path.GetFullPath(outPath),
            labelFiles = files,
            shape,
            keys = units,
            untranslatedOnly = untranslatedOnly ? true : (bool?)null,
            next = $"After translation: d365fo labels import --model {model} --in \"{outPath}\" --dry-run",
        });
    }

    /// <summary>Each requested language in the casing the model's files use, when they have it.</summary>
    private static List<string> CanonicalLanguages(IEnumerable<string> requested, IReadOnlyList<string> onDisk) =>
        requested.Select(r => r.Trim())
            .Where(r => r.Length > 0)
            .Select(r => onDisk.FirstOrDefault(l => string.Equals(l, r, StringComparison.OrdinalIgnoreCase)) ?? r)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static (string Content, int Rows) WriteCsv(Texts texts, IReadOnlyList<string> files, IReadOnlyList<string> languages, bool untranslatedOnly)
    {
        var sb = new StringBuilder();
        AppendCsvRow(sb, new[] { "File", "Key", "Comment" }.Concat(languages));
        var rows = 0;
        foreach (var file in files)
        {
            var fileLanguages = texts.Languages(file).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var key in texts.Keys(file))
            {
                var cells = languages.Select(l => texts.Get(file, l, key)?.Text).ToList();
                // Only a language the file has can be missing a key.
                if (untranslatedOnly && !languages.Where((l, i) => fileLanguages.Contains(l) && cells[i] is null).Any()) continue;
                var comment = languages.Select(l => texts.Get(file, l, key)?.Comment).FirstOrDefault(c => c is not null);
                AppendCsvRow(sb, new[] { file, key, comment ?? "" }.Concat(cells.Select(c => c ?? "")));
                rows++;
            }
        }
        return (sb.ToString(), rows);
    }

    private static void AppendCsvRow(StringBuilder sb, IEnumerable<string> cells)
    {
        sb.AppendJoin(',', cells.Select(Quote));
        sb.Append("\r\n");

        static string Quote(string cell) =>
            cell.IndexOfAny([',', '"', '\r', '\n']) >= 0 || (cell.Length > 0 && (cell[0] == ' ' || cell[^1] == ' '))
                ? "\"" + cell.Replace("\"", "\"\"") + "\""
                : cell;
    }

    private static (string Content, int Units) WriteXliff(Texts texts, IReadOnlyList<string> files, string source, string target, bool untranslatedOnly)
    {
        XNamespace ns = XliffNs;
        var root = new XElement(ns + "xliff", new XAttribute("version", "1.2"));
        var units = 0;
        foreach (var file in files)
        {
            var body = new XElement(ns + "body");
            foreach (var key in texts.Keys(file))
            {
                var src = texts.Get(file, source, key);
                if (src is null) continue; // nothing to translate from
                var tgt = texts.Get(file, target, key);
                if (untranslatedOnly && tgt is not null) continue;
                var unit = new XElement(ns + "trans-unit",
                    new XAttribute("id", $"{file}:{key}"),
                    new XAttribute(XNamespace.Xml + "space", "preserve"),
                    new XElement(ns + "source", src.Text),
                    new XElement(ns + "target",
                        new XAttribute("state", tgt is null ? "needs-translation" : "translated"),
                        tgt?.Text ?? ""));
                if (src.Comment is not null) unit.Add(new XElement(ns + "note", src.Comment));
                body.Add(unit);
                units++;
            }
            root.Add(new XElement(ns + "file",
                new XAttribute("original", file),
                new XAttribute("source-language", source),
                new XAttribute("target-language", target),
                new XAttribute("datatype", "plaintext"),
                body));
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        using var writer = new Utf8StringWriter();
        doc.Save(writer);
        return (writer.ToString(), units);
    }

    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }

    // ------------------------------------------------------------------ import

    /// <summary>One text read from an import file.</summary>
    internal sealed record Incoming(string File, string Key, string Language, string Text, int Line);

    /// <summary>Read <paramref name="inPath"/> and write its texts into the model's label files.</summary>
    /// <param name="modelRoot">The model folder.</param>
    /// <param name="model">Its name, for the answer.</param>
    /// <param name="inPath">The CSV or XLIFF file.</param>
    /// <param name="format">Its format; by extension when null.</param>
    /// <param name="labelFile">Only rows of this label file, or null.</param>
    /// <param name="languages">Only these languages, all when empty.</param>
    /// <param name="overwrite">Replace a text that differs. Without it, that is a conflict.</param>
    /// <param name="dryRun">Report what would change; write nothing.</param>
    /// <param name="limit">Entries listed per outcome; counts are complete.</param>
    /// <param name="command">The command recorded in the journal.</param>
    public static ToolResult<object> Import(
        string modelRoot, string model, string inPath, Format? format, string? labelFile,
        IReadOnlyCollection<string>? languages, bool overwrite, bool dryRun, int limit, string command = "labels import")
    {
        if (!File.Exists(inPath))
            return ToolResult<object>.Fail("FILE_NOT_FOUND", $"No file at {inPath}.");
        format ??= FormatOfPath(inPath);
        if (format is null)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"Cannot tell the format of {Path.GetFileName(inPath)}.",
                "Pass --format csv or --format xliff, or name the file .csv, .xlf or .xliff.");
        }
        if (LabelDeletion.IsForeignModel(modelRoot, null))
        {
            return ToolResult<object>.Fail("FOREIGN_MODEL",
                $"Model '{model}' is not one of your custom models, so its labels are not written.",
                "If the model is yours, add it to D365FO_CUSTOM_MODELS.");
        }
        limit = Math.Clamp(limit, 1, 1000);

        List<Incoming> incoming;
        try
        {
            incoming = format == Format.Csv ? ReadCsv(inPath) : ReadXliff(inPath);
        }
        catch (Exception ex) when (ex is FormatException or XmlException or InvalidDataException)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.BadInput, $"{Path.GetFileName(inPath)} could not be read: {ex.Message}");
        }

        var wanted = languages is { Count: > 0 } ? languages.ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        incoming = incoming
            .Where(i => labelFile is null || string.Equals(i.File, labelFile, StringComparison.OrdinalIgnoreCase))
            .Where(i => wanted is null || wanted.Contains(i.Language))
            .ToList();

        var texts = Read(modelRoot);
        var created = new List<object>();
        var updated = new List<object>();
        var conflicts = new List<object>();
        var invalid = new List<object>();
        var missingFiles = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        int createdCount = 0, updatedCount = 0, unchanged = 0, conflictCount = 0, invalidCount = 0, skipped = 0;
        var writes = 0;
        var failed = new List<string>();

        foreach (var row in incoming
                     .GroupBy(i => (i.File.ToLowerInvariant(), i.Key.ToLowerInvariant(), i.Language.ToLowerInvariant()))
                     .Select(g => g.Last()))
        {
            var label = $"@{row.File}:{row.Key}";
            if (row.Key.Contains('=') || row.Key.Any(char.IsWhiteSpace) || row.File.Any(char.IsWhiteSpace))
            {
                invalidCount++;
                if (invalid.Count < limit) invalid.Add(new { label, language = row.Language, line = row.Line, reason = "not a label key" });
                continue;
            }
            if (row.Text.Length == 0) { skipped++; continue; }

            var path = LabelDeletion.FilesOf(modelRoot, row.File, [row.Language]).FirstOrDefault();
            if (path is null)
            {
                missingFiles.Add($"{row.File}.{row.Language}");
                skipped++;
                continue;
            }
            if (LabelFileWriter.IsExtensionLabelFile(row.File))
            {
                missingFiles.Add($"{row.File}.{row.Language} (a label file extension)");
                skipped++;
                continue;
            }

            var language = LabelFileWriter.LanguageOf(path)!;
            var text = Escape(row.Text);
            var existing = texts.Get(row.File, language, row.Key)?.Text;
            if (existing == text) { unchanged++; continue; }
            if (existing is not null && !overwrite)
            {
                conflictCount++;
                if (conflicts.Count < limit) conflicts.Add(new { label, language, current = existing, incoming = text });
                continue;
            }

            if (!dryRun)
            {
                try
                {
                    var res = LabelFileWriter.CreateOrUpdate(path, row.Key, row.Text, overwrite: true);
                    LabelJournalRecorder.RecordCreateOrUpdate(res, command);
                    writes++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    failed.Add($"{label} ({language}): {ex.Message}");
                    continue;
                }
            }

            if (existing is null)
            {
                createdCount++;
                if (created.Count < limit) created.Add(new { label, language, text });
            }
            else
            {
                updatedCount++;
                if (updated.Count < limit) updated.Add(new { label, language, from = existing, to = text });
            }
        }

        if (failed.Count > 0)
        {
            return ToolResult<object>.Fail(D365FoErrorCodes.WriteFailed,
                $"{writes} entries were written, {failed.Count} failed: {string.Join("; ", failed.Take(10))}",
                writes == 0 ? null : $"`d365fo undo --steps {writes}` restores the entries that were written.");
        }

        var warnings = new List<string>();
        if (missingFiles.Count > 0)
        {
            warnings.Add($"No label file for {string.Join(", ", missingFiles)}: those texts were skipped. "
                + "`d365fo generate label-file` creates a language's file and its descriptor.");
        }
        if (conflictCount > 0)
            warnings.Add($"{conflictCount} key(s) already have a different text and were left alone. Pass --overwrite to replace them.");
        // One journal entry per text: past the journal's cap the first ones are dropped as the last ones are written.
        var changes = createdCount + updatedCount;
        var journalCap = ModificationJournal.ForIndex().MaxEntries;
        if (changes > journalCap)
        {
            warnings.Add($"{changes} texts {(dryRun ? "would be" : "were")} written and the undo journal keeps {journalCap}, so undo cannot bring all of them back. "
                + (dryRun ? "Import one --label-file or --lang at a time, raise D365FO_JOURNAL_MAX_ENTRIES, or commit the label files first."
                    : "Use version control for the rest."));
        }

        return ToolResult<object>.Success(new
        {
            model,
            format = format.ToString()!.ToLowerInvariant(),
            dryRun = dryRun ? true : (bool?)null,
            counts = new { read = incoming.Count, created = createdCount, updated = updatedCount, unchanged, conflicts = conflictCount, invalid = invalidCount, skipped },
            created,
            updated,
            conflicts,
            invalid = invalid.Count > 0 ? invalid : null,
            truncated = createdCount > created.Count || updatedCount > updated.Count || conflictCount > conflicts.Count
                || invalidCount > invalid.Count ? true : (bool?)null,
            undo = writes == 0 ? null : $"d365fo undo --steps {Math.Min(writes, journalCap)}",
            next = dryRun ? "Run again without --dry-run to write." : writes == 0 ? null : $"Build the model (`d365fo build --model {model}`) so the compiled labels follow.",
        }, warnings.Count > 0 ? warnings : null);
    }

    /// <summary>A text as the label file stores it: a line break becomes <c>\n</c>.</summary>
    private static string Escape(string text) => text.Replace("\r\n", "\\n").Replace("\n", "\\n").Replace("\r", "\\n");

    internal static List<Incoming> ReadCsv(string path)
    {
        var rows = ParseCsv(File.ReadAllText(path));
        if (rows.Count == 0) throw new InvalidDataException("the file is empty");
        var header = rows[0].Select(h => h.Trim().TrimStart('\uFEFF')).ToList();
        int fileCol = header.FindIndex(h => h.Equals("File", StringComparison.OrdinalIgnoreCase));
        int keyCol = header.FindIndex(h => h.Equals("Key", StringComparison.OrdinalIgnoreCase));
        if (fileCol < 0 || keyCol < 0)
            throw new InvalidDataException("the header needs a File and a Key column, then a column per language");
        var languageCols = header.Select((h, i) => (h, i))
            .Where(c => c.i != fileCol && c.i != keyCol && !c.h.Equals("Comment", StringComparison.OrdinalIgnoreCase) && c.h.Length > 0)
            .ToList();
        if (languageCols.Count == 0) throw new InvalidDataException("the header names no language column");

        var result = new List<Incoming>();
        for (var r = 1; r < rows.Count; r++)
        {
            var row = rows[r];
            if (row.All(string.IsNullOrWhiteSpace)) continue;
            string Cell(int i) => i < row.Count ? row[i] : "";
            var file = Cell(fileCol).Trim();
            var key = Cell(keyCol).Trim();
            if (file.Length == 0 || key.Length == 0) continue;
            foreach (var (language, i) in languageCols)
                result.Add(new Incoming(file, key, language, Cell(i), r + 1));
        }
        return result;
    }

    /// <summary>RFC 4180: quoted fields may hold commas, quotes (doubled) and line breaks.</summary>
    internal static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = false;
                }
                else cell.Append(c);
                continue;
            }
            switch (c)
            {
                case '"' when cell.Length == 0: quoted = true; break;
                case ',': row.Add(cell.ToString()); cell.Clear(); break;
                case '\r': break;
                case '\n': row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); break;
                default: cell.Append(c); break;
            }
        }
        if (quoted) throw new FormatException("a quoted field is not closed");
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }

    internal static List<Incoming> ReadXliff(string path)
    {
        var doc = XDocument.Load(path, LoadOptions.SetLineInfo | LoadOptions.PreserveWhitespace);
        var root = doc.Root ?? throw new InvalidDataException("no root element");
        var version = (string?)root.Attribute("version");
        if (root.Name.LocalName != "xliff" || !(version?.StartsWith("1.", StringComparison.Ordinal) ?? false))
            throw new InvalidDataException($"only XLIFF 1.2 is read (found {root.Name.LocalName} {version})");

        var result = new List<Incoming>();
        foreach (var file in root.Elements().Where(e => e.Name.LocalName == "file"))
        {
            var target = (string?)file.Attribute("target-language");
            if (string.IsNullOrWhiteSpace(target))
                throw new InvalidDataException("a <file> has no target-language");
            foreach (var unit in file.Descendants().Where(e => e.Name.LocalName == "trans-unit"))
            {
                var id = (string?)unit.Attribute("id") ?? "";
                var colon = id.IndexOf(':');
                var labelFile = colon > 0 ? id[..colon] : (string?)file.Attribute("original") ?? "";
                var key = colon > 0 ? id[(colon + 1)..] : id;
                var tgt = unit.Elements().FirstOrDefault(e => e.Name.LocalName == "target");
                if (tgt is null) continue;
                result.Add(new Incoming(labelFile, key, target!, tgt.Value, ((IXmlLineInfo)unit).LineNumber));
            }
        }
        return result;
    }
}
