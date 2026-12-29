using System.Xml.Linq;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The access level a privilege grants on an entry point, and the permissions it stands for.
/// </summary>
/// <remarks>
/// A level nobody recognised used to be written as Read. <c>NoAccess</c>, which the help offered,
/// was one of them, so asking for no access granted some, and so did any typo. Visual Studio
/// writes No Access as all six permissions set to Deny, not as an empty grant.
/// </remarks>
public static class EntryPointAccess
{
    /// <summary>The level written when the caller names none.</summary>
    public const string Default = "Read";

    /// <summary>The levels, for help and error text.</summary>
    public static IReadOnlyList<string> Levels { get; } =
        ["NoAccess", "Read", "Update", "Create", "Correct", "Delete", "Invoke"];

    /// <summary>What a refusal tells the caller to use.</summary>
    public static string Hint { get; } =
        $"Use one of: {string.Join(", ", Levels)}. Aliases: view (Read), edit (Update), full or maintain (Delete). " +
        "Name one level, not a list: Update includes Read, and Delete includes every level but Invoke.";

    /// <summary>All permissions of an <c>AccessGrant</c>, in contract order.</summary>
    private static readonly string[] Permissions = ["Correct", "Create", "Delete", "Invoke", "Read", "Update"];

    /// <summary>
    /// Refuse a level that is not one, before anything is written. A level that is not given
    /// (null) is <see cref="Default"/>; an empty one is refused.
    /// </summary>
    /// <param name="access">The level as the caller wrote it.</param>
    /// <param name="option">The option or parameter it came from, for the message.</param>
    /// <returns>The refusal, or null.</returns>
    public static ToolResult<object>? Validate(string? access, string option) =>
        TryGrant(access) is not null
            ? null
            : ToolResult<object>.Fail(D365FoErrorCodes.BadInput,
                $"{option} '{access}' is not an access level of an entry point.", Hint);

    /// <summary>The <c>&lt;Grant&gt;</c> of a level, or null when it is not a level.</summary>
    internal static XElement? TryGrant(string? access)
    {
        // Contract order: Correct, Create, Delete, Invoke, Read, Update.
        string[]? allow = (access ?? Default).Trim().ToLowerInvariant() switch
        {
            "noaccess" or "no access"        => [],
            "read" or "view"                 => ["Read"],
            "update" or "edit"               => ["Read", "Update"],
            "create"                         => ["Create", "Read", "Update"],
            "correct"                        => ["Correct", "Read", "Update"],
            "delete" or "full" or "maintain" => ["Correct", "Create", "Delete", "Read", "Update"],
            "invoke"                         => ["Invoke"],
            _                                => null,
        };

        if (allow is null) return null;
        return new XElement("Grant", allow.Length == 0
            ? Permissions.Select(p => new XElement(p, "Deny"))
            : allow.Select(p => new XElement(p, "Allow")));
    }
}
