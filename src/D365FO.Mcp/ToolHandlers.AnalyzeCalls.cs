using D365FO.Core;

namespace D365FO.Mcp;

public sealed partial class ToolHandlers
{
    /// <summary><c>analyze mode=calls</c>: the callers and callees of <paramref name="method"/>, as a tree.</summary>
    public ToolResult<object> AnalyzeCalls(string? method, string direction, int depth, int callerDepth,
        string? model, bool allModels, int limit)
        => D365FO.Core.Analysis.CallsAnalysis.Run(_repo, method, direction, depth, callerDepth, model, allModels, limit);
}
