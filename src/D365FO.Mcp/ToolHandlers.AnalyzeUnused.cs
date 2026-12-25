using D365FO.Core;

namespace D365FO.Mcp;

public sealed partial class ToolHandlers
{
    /// <summary><c>analyze mode=unused</c>: classes and methods of <paramref name="model"/> that nothing names.</summary>
    public ToolResult<object> AnalyzeUnused(string? model, bool includeLow, int limit)
        => D365FO.Core.Analysis.UnusedAnalysis.Run(_repo, model, includeLow, limit);
}
