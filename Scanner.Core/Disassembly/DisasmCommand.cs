namespace MemoryScanner.Core.Disassembly;

public enum CommandAction { Goto, FindText, FindBytes, FindInteger, Xref, Rename, Comment, Dump, ListSymbols, Ai, Help, Graph, Overview, Report, Calc, Bookmark, Bookmarks, Database }

/// <summary>One parsed command-bar line. Parsing is pure; the window carries the action out.</summary>
public sealed record DisasmCommand(CommandAction Action, string Argument = "", string Extra = "")
{
    public const int MaxLength = 400;

    /// <summary>
    /// Parses a command-bar line. Examples:
    /// <c>g start</c>, <c>find "Hello"</c>, <c>findu "Wide"</c>, <c>find 48 8B ?? ??</c>,
    /// <c>findint 100</c>, <c>x 0x1040</c>, <c>rename 0x1040 IsHundred</c>, <c>; 0x1040 a note</c>,
    /// <c>dump start</c>, <c>names cmp</c>, <c>ai what does this do</c>, <c>help</c>.
    /// A bare address or name is treated as <c>g</c>.
    /// </summary>
    public static DisasmCommand Parse(string line)
    {
        line = line.Trim();
        if (line.Length == 0) throw new ArgumentException("Type a command. Try help.");
        if (line.Length > MaxLength) throw new ArgumentException($"Commands can be up to {MaxLength} characters.");

        var space = line.IndexOf(' ');
        var verb = (space < 0 ? line : line[..space]).ToLowerInvariant();
        var rest = space < 0 ? "" : line[(space + 1)..].Trim();

        switch (verb)
        {
            case "?" when rest.Length > 0: return new(CommandAction.Calc, rest);
            case "calc" or "eval" or "=": return new(CommandAction.Calc, Require(rest, "something to calculate"));
            case "help" or "?": return new(CommandAction.Help);
            case "bm" or "bookmark": return new(CommandAction.Bookmark, rest);
            case "bookmarks" or "bms": return new(CommandAction.Bookmarks);
            case "db" or "database":
                var what = rest.ToLowerInvariant();
                return what is "save" or "reload" or "restore" or "clear" or "import" or "export" or ""
                    ? new(CommandAction.Database, what.Length == 0 ? "save" : what)
                    : throw new ArgumentException("Use db save, db reload, db restore, db clear, db import, or db export.");
            case "graph" or "gr": return new(CommandAction.Graph, rest);
            case "overview" or "info": return new(CommandAction.Overview);
            case "report" or "export": return new(CommandAction.Report);
            case "g" or "goto": return new(CommandAction.Goto, Require(rest, "an address or name"));
            case "x" or "xref" or "xrefs": return new(CommandAction.Xref, Require(rest, "an address or name"));
            case "dump" or "d": return new(CommandAction.Dump, Require(rest, "an address or name"));
            case "ai" or "ask": return new(CommandAction.Ai, Require(rest, "a question"));
            case "names" or "labels" or "symbols" or "ls": return new(CommandAction.ListSymbols, rest);
            case "findstr" or "finda": return new(CommandAction.FindText, Unquote(Require(rest, "text in quotes")));
            case "findu" or "findw": return new(CommandAction.FindText, Unquote(Require(rest, "text in quotes")), "utf16");
            case "findint" or "findnum": return new(CommandAction.FindInteger, Require(rest, "a number"));
            case "find" or "f":
                var arg = Require(rest, "text in quotes or hex bytes");
                return arg.StartsWith('"') ? new(CommandAction.FindText, Unquote(arg)) : new(CommandAction.FindBytes, arg);
            case "rename" or "label" or "n":
                var (target, name) = SplitTwo(rest, "rename <address> <name>");
                return new(CommandAction.Rename, target, name);
            case "comment" or "//" or ";":
                var (where, text) = SplitTwo(rest, "comment <address> <text>");
                return new(CommandAction.Comment, where, text);
            default:
                // A bare address or name means "go there".
                return new(CommandAction.Goto, line);
        }
    }

    private static string Require(string value, string what) =>
        value.Length > 0 ? value : throw new ArgumentException($"This command needs {what}.");

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') return value[1..^1];
        if (value.StartsWith('"')) return value[1..];
        return value;
    }

    private static (string, string) SplitTwo(string rest, string usage)
    {
        var space = rest.IndexOf(' ');
        if (space < 0) throw new ArgumentException($"Use {usage}.");
        var second = rest[(space + 1)..].Trim();
        return second.Length > 0 ? (rest[..space], second) : throw new ArgumentException($"Use {usage}.");
    }

    public static string HelpText =>
        "Commands (also on the ? button):\n" +
        "  g <address|name>        go to a location (a bare address or name works too)\n" +
        "  x <address|name>        show references to a location\n" +
        "  find \"text\"             find ASCII text    ·  findu \"text\" for UTF-16\n" +
        "  find 48 8B ?? ??        find a byte pattern (?? = any byte)\n" +
        "  findint 100             find a number (8–64 bit)\n" +
        "  rename <addr> <name>    name a location    ·  comment <addr> <text>\n" +
        "  names [filter]          list names, imports, and exports\n" +
        "  dump <address|name>     show bytes in the active Dump tab\n" +
        "  ai <question>           ask the AI about the current function\n" +
        "  graph [address|name]    show a function as a graph (Space toggles)\n" +
        "  overview                show the file overview  ·  report  export a report\n" +
        "  ? <expression>          calculate, e.g. ? start + 0x20, ? 0x1040 - 0x1000, ? 1Ah * 4\n" +
        "  bm [address|name]       add or remove a bookmark (Ctrl+D)  ·  bookmarks  list them\n" +
        "  db save|reload|restore|clear|import|export   work with this file's database\n" +
        "Up and Down arrows recall earlier commands. Tab completes a name.";
}
