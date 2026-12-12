using System.Text.RegularExpressions;

namespace D365FO.Core.Validation;

/// <summary>
/// BP007 — a local variable declared in an outer block but used only inside one inner block.
/// </summary>
/// <remarks>
/// <para>
/// X++ before D365FO allowed declarations only at the top of a method, so most X++ ever written
/// declares every local there, and code generated from it does the same. The language now
/// allows a declaration anywhere, and the variable belongs in the smallest block that covers
/// every use: a reader then sees its type where it is used, and it cannot be read by mistake
/// outside the place it has a meaning. A code review asked for exactly this, after generated
/// code kept declaring at the top.
/// </para>
/// <para>
/// The check is kept conservative, because a finding should always be safe to act on:
/// </para>
/// <list type="bullet">
///   <item>It never suggests moving a variable into a loop body (<c>while</c>, <c>for</c>,
///   <c>do</c>, <c>while select</c>). A value carried from one iteration to the next would be
///   lost, and the check cannot tell whether it is.</item>
///   <item>It never suggests a <c>switch</c> body, where cases share one block.</item>
///   <item>A declaration whose initializer calls something (<c>(</c> or <c>new</c>) is skipped:
///   moving it changes when, or whether, the call runs.</item>
///   <item>A use in a block's header (<c>if (x)</c>) is a use in the enclosing block, so a
///   variable tested by an <c>if</c> and used inside it stays where it is.</item>
///   <item>Members of a class body and statements outside any method are not checked.</item>
/// </list>
/// <para>
/// It reads the comment- and string-masked source (<see cref="XppLexer"/>), so a name inside a
/// literal is not a use. Source whose braces do not balance is skipped.
/// </para>
/// </remarks>
public static class LocalScopeRules
{
    /// <summary>A local declared in an outer block and used only in one inner block.</summary>
    public const string Rule = "BP007";

    private enum BlockKind { File, Type, Loop, Switch, Other }

    private sealed class Block
    {
        public int Open;
        public int Close;
        public int HeaderAt;
        public BlockKind Kind;
        public string Word = "";
        public Block? Parent;
        public readonly List<Block> Children = new();
    }

    // Types that are keywords too; any other keyword in the type position is a statement.
    private static readonly HashSet<string> PrimitiveTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "str", "int", "int64", "real", "boolean", "date", "utcdatetime", "timeofday", "guid",
        "container", "anytype", "var",
    };

    private static readonly Regex Declaration = new(
        @"\G\s*(?:(?:const|readonly)\s+)?(?<type>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)(?:\s+\d+)?\s+(?<name>[A-Za-z_]\w*)\s*(?<tail>[;=,])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex Word = new(@"[A-Za-z_]\w*", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Appends BP007 findings for <paramref name="code"/>, whose masked copy is <paramref name="masked"/>.</summary>
    public static void Check(string code, string masked, List<XppViolation> violations)
    {
        var root = BuildBlocks(masked);
        if (root is null) return;
        var lines = code.Split('\n');
        foreach (var block in Descendants(root))
        {
            if (block.Kind is BlockKind.File or BlockKind.Type) continue;
            foreach (var (name, at, end) in DeclarationsIn(block, masked))
            {
                var uses = UsesOf(name, masked, end, block.Close);
                if (uses.Count == 0) continue;
                var target = InnermostCovering(block, uses);
                if (ReferenceEquals(target, block)) continue;

                var line = LineNumber(masked, at);
                var targetLine = LineNumber(masked, target.HeaderAt);
                violations.Add(new XppViolation(Rule, "warning", line,
                    line - 1 < lines.Length ? lines[line - 1].Trim() : name,
                    $"'{name}' is used only inside the {Describe(target)} block at line {targetLine}. Declare it in that " +
                    "block, just before its first use: the smallest scope that covers every use. Top-of-method " +
                    "declarations are the pre-D365FO style."));
            }
        }
    }

    private static string Describe(Block block) => block.Word.Length > 0 ? $"'{block.Word}'" : "inner";

    private static IEnumerable<Block> Descendants(Block block)
    {
        foreach (var child in block.Children)
        {
            yield return child;
            foreach (var grandchild in Descendants(child)) yield return grandchild;
        }
    }

    /// <summary>The innermost block under <paramref name="from"/> that holds every use, never entering a loop or switch body.</summary>
    private static Block InnermostCovering(Block from, IReadOnlyList<int> uses)
    {
        var current = from;
        while (true)
        {
            var child = current.Children.FirstOrDefault(c => uses.All(u => u > c.Open && u < c.Close));
            if (child is null || child.Kind is BlockKind.Loop or BlockKind.Switch or BlockKind.Type) return current;
            current = child;
        }
    }

    /// <summary>Positions after <paramref name="from"/> and before <paramref name="to"/> where <paramref name="name"/> is read or written.</summary>
    private static List<int> UsesOf(string name, string masked, int from, int to)
    {
        var uses = new List<int>();
        // Not a member (`x.name`), a static (`X::name`) or a macro (`#name`).
        var re = new Regex($@"(?<![\w.:#$@]){Regex.Escape(name)}\b(?!\s*::)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (Match m in re.Matches(masked[..to], from)) uses.Add(m.Index);
        return uses;
    }

    /// <summary>The locals declared by statements directly in <paramref name="block"/>, with where each statement starts and ends.</summary>
    private static IEnumerable<(string Name, int At, int End)> DeclarationsIn(Block block, string masked)
    {
        var childAt = block.Children.ToDictionary(c => c.Open);
        var start = block.Open + 1;
        var parens = 0;
        for (var i = block.Open + 1; i < block.Close; i++)
        {
            if (childAt.TryGetValue(i, out var child))
            {
                i = child.Close;
                start = i + 1;
                parens = 0;
                continue;
            }
            var ch = masked[i];
            if (ch == '(') parens++;
            else if (ch == ')') parens = Math.Max(0, parens - 1);
            else if (ch == ';' && parens == 0)
            {
                foreach (var d in Declared(masked, start, i)) yield return d;
                start = i + 1;
            }
        }
    }

    /// <summary>The names one statement (<paramref name="start"/> to the <c>;</c> at <paramref name="end"/>) declares, if it is a declaration.</summary>
    private static IEnumerable<(string Name, int At, int End)> Declared(string masked, int start, int end)
    {
        var m = Declaration.Match(masked, start);
        if (!m.Success || m.Index != start || m.Index + m.Length - 1 > end) yield break;
        var type = m.Groups["type"].Value;
        if (!PrimitiveTypes.Contains(type) && CompilerFacts.IsReservedKeyword(type)) yield break;

        var at = m.Groups["type"].Index;
        var body = masked[m.Groups["name"].Index..end];
        foreach (var part in SplitTopLevel(body))
        {
            var eq = part.IndexOf('=');
            var name = (eq < 0 ? part : part[..eq]).Trim();
            if (!Regex.IsMatch(name, @"^[A-Za-z_]\w*$") || CompilerFacts.IsReservedKeyword(name)) continue;
            var init = eq < 0 ? "" : part[(eq + 1)..];
            if (init.Contains('(') || Regex.IsMatch(init, @"\bnew\b", RegexOptions.IgnoreCase)) continue;
            yield return (name, at, end);
        }
    }

    private static IEnumerable<string> SplitTopLevel(string text)
    {
        var depth = 0;
        var from = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' or '[') depth++;
            else if (text[i] is ')' or ']') depth--;
            else if (text[i] == ',' && depth == 0)
            {
                yield return text[from..i];
                from = i + 1;
            }
        }
        yield return text[from..];
    }

    /// <summary>The block tree of <paramref name="masked"/>, or null when its braces do not balance.</summary>
    private static Block? BuildBlocks(string masked)
    {
        var root = new Block { Open = -1, Close = masked.Length, Kind = BlockKind.File };
        var stack = new Stack<Block>();
        stack.Push(root);
        for (var i = 0; i < masked.Length; i++)
        {
            if (masked[i] == '{')
            {
                var (kind, word, headerAt) = KindOf(masked, i);
                var block = new Block { Open = i, HeaderAt = headerAt, Kind = kind, Word = word, Parent = stack.Peek() };
                stack.Peek().Children.Add(block);
                stack.Push(block);
            }
            else if (masked[i] == '}')
            {
                if (stack.Count == 1) return null;
                stack.Pop().Close = i;
            }
        }
        return stack.Count == 1 ? root : null;
    }

    /// <summary>What the <c>{</c> at <paramref name="open"/> opens, read from the text in front of it.</summary>
    private static (BlockKind Kind, string Word, int HeaderAt) KindOf(string masked, int open)
    {
        var j = open - 1;
        while (j >= 0 && char.IsWhiteSpace(masked[j])) j--;

        var headerEnd = j + 1;
        string? beforeParen = null;
        if (j >= 0 && masked[j] == ')')
        {
            var depth = 0;
            for (; j >= 0; j--)
            {
                if (masked[j] == ')') depth++;
                else if (masked[j] == '(' && --depth == 0) break;
            }
            if (j < 0) return (BlockKind.Other, "", open);
            headerEnd = j;
            var words = Word.Matches(masked[Math.Max(0, j - 64)..j]);
            beforeParen = words.Count > 0 ? words[^1].Value : null;
        }

        var boundary = masked.LastIndexOfAny([';', '{', '}'], Math.Max(0, headerEnd - 1));
        var header = masked[(boundary + 1)..headerEnd];
        var headerAt = boundary + 1;
        while (headerAt < open && char.IsWhiteSpace(masked[headerAt])) headerAt++;
        var headerWords = Word.Matches(header).Select(w => w.Value.ToLowerInvariant()).ToList();
        var first = headerWords.FirstOrDefault() ?? "";
        var last = beforeParen?.ToLowerInvariant() ?? headerWords.LastOrDefault() ?? "";

        if (headerWords.Contains("class") || headerWords.Contains("interface")) return (BlockKind.Type, "", headerAt);
        if (first is "while" or "for" or "do" || last is "while" or "for" or "do") return (BlockKind.Loop, first, headerAt);
        if (first == "switch" || last == "switch") return (BlockKind.Switch, "switch", headerAt);
        var word = first is "if" or "else" or "try" or "catch" or "finally" or "using" or "changecompany" ? first : "";
        if (first == "else" && last == "if") word = "else if";
        return (BlockKind.Other, word, headerAt);
    }

    private static int LineNumber(string text, int index)
        => text.AsSpan(0, Math.Min(index, text.Length)).Count('\n') + 1;
}
