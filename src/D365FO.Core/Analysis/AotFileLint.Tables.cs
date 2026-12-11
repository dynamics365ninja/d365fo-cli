using System.Xml.Linq;
using D365FO.Core.Index;
using D365FO.Core.Validation;

namespace D365FO.Core.Analysis;

public static partial class AotFileLint
{
    /// <summary>Lint category: an <c>AxTable</c>, not a staging table, without a declaration (TBL001).</summary>
    public const string TableNoDeclaration = "table-no-declaration";

    /// <summary>
    /// <c>table-no-declaration</c>: every <c>AxTable</c> file of the models that is not a staging
    /// table and has no <c>SourceCode/Declaration</c>. See <see cref="TableShapeRules"/>.
    /// </summary>
    public static IReadOnlyList<LintHit> TablesWithoutDeclaration(IEnumerable<(string Model, string ModelDir)> models)
    {
        var hits = new List<LintHit>();
        foreach (var (model, dir) in models)
        {
            var folder = Path.Combine(dir, "AxTable");
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.xml"))
            {
                XElement root;
                try { root = XElement.Load(file); }
                catch { continue; }
                if (!TableShapeRules.IsMissingDeclaration(root)) continue;
                var table = root.Elements().FirstOrDefault(e => e.Name.LocalName == "Name")?.Value.Trim()
                            ?? Path.GetFileNameWithoutExtension(file);
                hits.Add(new LintHit(table, model, TableShapeRules.MissingDeclarationFix(table)));
            }
        }
        return hits;
    }
}
