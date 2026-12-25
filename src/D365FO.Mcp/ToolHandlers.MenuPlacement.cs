using D365FO.Core;
using D365FO.Core.Index;

namespace D365FO.Mcp;

public sealed partial class ToolHandlers
{
    /// <summary><c>search type=menu-placement</c>: where a menu item, or an object's menu items, sit in the navigation.</summary>
    public ToolResult<object> FindMenuPlacement(string name) => MenuPlacement.Find(_repo, name);
}
