using D365FO.Core;

namespace D365FO.Mcp;

public sealed partial class ToolHandlers
{
    /// <summary><c>analyze mode=obsolete</c>: where <paramref name="model"/> still uses [SysObsolete] classes and methods.</summary>
    public ToolResult<object> AnalyzeObsolete(string? model, int limit, int sites, bool includeNameOnly)
        => D365FO.Core.Analysis.ObsoleteAnalysis.Run(_repo, model, limit, sites, includeNameOnly);
}
