using System.Text;

namespace D365FO.Core.Scaffolding;

/// <summary>
/// The <c>///</c> comment a scaffolder writes over a generated class (a summary) or method: a summary, one
/// <c>&lt;param&gt;</c> per parameter and, unless the method is void, a <c>&lt;returns&gt;</c>.
/// </summary>
/// <remarks>
/// The tags are separate best-practice checks: a summary alone still leaves
/// <c>BPXmlDocParameterNotDescribed</c> and <c>BPXmlDocNoReturns</c>, and <c>&lt;returns&gt;</c> on a
/// void method is <c>BPXmlDocReturnsVoid</c>. The text is parsed as XML, so it must hold no bare
/// ampersand or less-than sign.
/// </remarks>
internal static class XppDocComment
{
    /// <param name="summary">What the method does; may span lines.</param>
    /// <param name="parameters">Name and description of every parameter, in declaration order.</param>
    /// <param name="returns">What the method returns, or null for a void method.</param>
    /// <param name="indent">The column the declaration starts in.</param>
    /// <returns>The comment lines, each ending in a newline, ready to precede the attributes and declaration.</returns>
    public static string Method(
        string summary, IEnumerable<(string Name, string Text)>? parameters = null, string? returns = null, string indent = "")
    {
        var text = new StringBuilder();
        void Line(string content) => text.Append(indent).Append("/// ").Append(content).Append('\n');

        Line("<summary>");
        foreach (var line in summary.Split('\n')) Line(line);
        Line("</summary>");
        foreach (var (name, description) in parameters ?? []) Line($"<param name=\"{name}\">{description}</param>");
        if (returns is not null) Line($"<returns>{returns}</returns>");
        return text.ToString();
    }

    /// <summary>The comment over a class declaration; it goes above the attributes, as Visual Studio stores it.</summary>
    /// <param name="summary">What the class is for.</param>
    public static string Class(string summary) => Method(summary);

    /// <summary>The comment of a <c>parmXxx</c> accessor over the member <paramref name="member"/>.</summary>
    public static string Parm(string member) => Method(
        $"Gets or sets the value of <c>{member}</c>.",
        [($"_{member}", "The new value; omit it to only read the current one.")],
        $"The current value of <c>{member}</c>.");
}
