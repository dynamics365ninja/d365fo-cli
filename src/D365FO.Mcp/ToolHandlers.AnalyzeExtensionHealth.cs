using D365FO.Core;

namespace D365FO.Mcp;

public sealed partial class ToolHandlers
{
    /// <summary><c>analyze mode=extension-health</c>: the model's extensions checked against what they extend.</summary>
    public ToolResult<object> AnalyzeExtensionHealth(string? model, int limit)
        => D365FO.Core.Analysis.ExtensionHealthAnalysis.Run(_repo, model, limit);
}
