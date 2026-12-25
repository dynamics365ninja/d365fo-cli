using D365FO.Core.Index;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The checks a header-and-lines form gets before it is rendered, shared by
/// <c>generate form</c> and the MCP tool so both refuse the same input.
/// </summary>
public static class FormLines
{
    /// <summary>Whether <paramref name="pattern"/> has a lines datasource and a lines grid.</summary>
    public static bool Has(FormPattern pattern) =>
        pattern is FormPattern.DetailsTransaction or FormPattern.TaskParentChild;

    /// <summary>What is wrong with the input, or null. Nothing the caller asked for is dropped in silence.</summary>
    public static string? Check(FormPattern pattern, string? linesTable, int linesFieldCount, int sectionCount)
    {
        if (linesFieldCount > 0 && !Has(pattern))
            return $"Lines fields need a pattern with a lines grid (DetailsTransaction or TaskParentChild), not {pattern}.";
        if (pattern != FormPattern.TaskParentChild) return null;
        if (string.IsNullOrWhiteSpace(linesTable))
            return "TaskParentChild needs a lines table (--lines-table <TABLE>, MCP linesTable): the pattern is a header grid above a lines grid.";
        return sectionCount > 0
            ? "TaskParentChild takes no --section. Add more tab pages afterwards with `d365fo modify add-control`."
            : null;
    }

    /// <summary>What the caller should know about the generated form, such as a join nothing defines.</summary>
    public static IReadOnlyList<string> Warnings(
        FormPattern pattern, MetadataRepository? repo, string? table, string? linesTable, int fieldCount, int linesFieldCount)
    {
        var warnings = new List<string>();
        if (pattern == FormPattern.TaskParentChild)
        {
            if (fieldCount == 0) warnings.Add("The header grid has no columns: pass --field.");
            if (linesFieldCount == 0) warnings.Add("The lines grid has no columns: pass --lines-field.");
        }

        if (!Has(pattern) || repo is null || string.IsNullOrWhiteSpace(table) || string.IsNullOrWhiteSpace(linesTable))
            return warnings;
        try
        {
            // Only when the index knows both tables: an unknown table is the grounding gate's finding.
            if (repo.GetTableDetails(table!) is null || repo.GetTableDetails(linesTable!) is null) return warnings;
            var related = repo.GetTableRelations(linesTable!).Any(r =>
                (Same(r.FromTable, linesTable) && Same(r.ToTable, table)) || (Same(r.FromTable, table) && Same(r.ToTable, linesTable)));
            if (!related)
                warnings.Add(
                    $"The index has no relation between '{linesTable}' and '{table}'. The form joins the lines to the header through "
                    + "a table relation; without one, the lines grid does not follow the selected header. Add the relation, or link the "
                    + "datasources in X++.");
        }
        catch { /* the index may be empty or old; the form is still valid */ }
        return warnings;
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
