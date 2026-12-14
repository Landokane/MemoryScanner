using System.Text;
using System.Text.RegularExpressions;

namespace MemoryScanner.Core.Disassembly;

public enum DisassemblyQuestion { Function, Instruction, Name, File, Custom }

/// <summary>Builds AI prompts from static analysis and reads structured parts of the replies.</summary>
public static partial class DisassemblyAdvice
{
    public const int MaxPromptChars = 18_000;
    public const int MaxQuestionChars = 600;
    public const int MaxFunctionRows = 260;

    public const string Instructions =
        "You are a patient reverse-engineering tutor inside a read-only static disassembler. " +
        "The user is learning to read compiled x86/x64 Windows code from a file on disk. " +
        "Explain in plain language for a beginner: what the code does, the likely purpose, and how the important instructions get there. " +
        "Use names, strings, and imports as evidence and say when you are guessing. Keep answers under 250 words unless asked for more. " +
        "Never invent addresses that are not in the listing. " +
        "Do not help bypass anti-cheat, DRM, licensing, or other protections, or help build cheats or malware; briefly say so if asked.";

    public static string Label(DisassemblyQuestion question) => question switch
    {
        DisassemblyQuestion.Function => "Explain this function",
        DisassemblyQuestion.Instruction => "Explain the selected instruction",
        DisassemblyQuestion.Name => "Suggest a name for this function",
        DisassemblyQuestion.File => "Summarize this file",
        _ => "Ask your own question"
    };

    public static int MaxTokens(DisassemblyQuestion question) => question switch
    {
        DisassemblyQuestion.Name => 300,
        DisassemblyQuestion.Instruction => 400,
        _ => 900
    };

    public static string Prompt(CodeAnalysis analysis, ulong address, DisassemblyQuestion question, string? custom = null, PeOverview? overview = null)
    {
        var image = analysis.Image;
        var text = new StringBuilder();
        text.AppendLine($"File: {image.Name} · {image.Machine} {(image.IsDll ? "DLL" : "program")} · image base 0x{image.ImageBase:X} · entry {analysis.Describe(image.EntryPoint)}");
        text.AppendLine($"Analysis: {analysis.FunctionCount:N0} functions, {image.Imports.Count:N0} imports, {image.Exports.Count:N0} exports, {analysis.StringCount:N0} strings.");
        text.AppendLine();
        switch (question)
        {
            case DisassemblyQuestion.Function:
                text.AppendLine("Task: Explain what this function does, step by step, then give a one-sentence summary.");
                AppendFunction(analysis, address, text);
                break;
            case DisassemblyQuestion.Name:
                text.AppendLine("Task: Suggest a short, descriptive function name in PascalCase (letters and digits only).");
                text.AppendLine("Reply with the first line exactly in the form NAME: SuggestedName, then up to three sentences explaining why.");
                AppendFunction(analysis, address, text);
                break;
            case DisassemblyQuestion.Instruction:
                text.AppendLine($"Task: Explain the instruction at 0x{address:X} and how it fits into the lines around it.");
                text.AppendLine();
                text.AppendLine("Nearby lines (the selected one is marked with >>):");
                var start = analysis.FunctionContaining(address) is ulong owner && address - owner < 0x400 ? owner : analysis.PreviousStart(address, 12);
                var nearby = analysis.Listing(start, 800).Where(r => r.Kind != RowKind.Separator).ToArray();
                var selected = Array.FindIndex(nearby, r => r.Address == address && r.Kind != RowKind.Label);
                if (selected < 0) { nearby = analysis.Listing(address, 12).Where(r => r.Kind != RowKind.Separator).ToArray(); selected = 0; }
                foreach (var row in nearby.Skip(Math.Max(0, selected - 10)).Take(22))
                    text.AppendLine($"{(row.Address == address && row.Kind != RowKind.Label ? ">>" : "  ")} {Line(row)}");
                break;
            case DisassemblyQuestion.File:
                text.AppendLine("Task: Summarize what this file probably does, based on its sections, imports, exports, and strings. Suggest three good starting points to read.");
                if (overview is not null)
                {
                    text.AppendLine();
                    text.AppendLine("Header overview:");
                    foreach (var note in overview.Highlights) text.AppendLine($"- {note}");
                    text.AppendLine("Sections (name, RWX, entropy of 8): " + string.Join("; ", overview.Sections.Select(s => $"{s.Name} {s.Permissions} {s.EntropyText}")));
                }
                AppendFile(analysis, text);
                break;
            default:
                var question2 = (custom ?? "").Trim();
                if (question2.Length == 0) throw new ArgumentException("Type a question first.");
                if (question2.Length > MaxQuestionChars) throw new ArgumentException($"Questions can be up to {MaxQuestionChars} characters.");
                text.AppendLine($"Question: {question2}");
                AppendFunction(analysis, address, text);
                break;
        }
        var prompt = text.ToString();
        return prompt.Length <= MaxPromptChars ? prompt : prompt[..MaxPromptChars] + "\n[listing shortened to fit]";
    }

    private static void AppendFunction(CodeAnalysis analysis, ulong address, StringBuilder text)
    {
        var start = analysis.IsFunction(address) ? address : analysis.FunctionContaining(address) ?? address;
        var end = analysis.FunctionEnd(start) ?? start + 0x200;
        var callers = analysis.XrefsTo(start).Where(x => x.Kind == XrefKind.Call).Select(x => x.FromName).Distinct().Take(6).ToArray();
        text.AppendLine();
        text.AppendLine($"Function {analysis.Describe(start)} at 0x{start:X}, about {end - start} bytes.");
        text.AppendLine(callers.Length == 0 ? "Called from: no direct calls found." : $"Called from: {string.Join(", ", callers)}");
        if (analysis.Comments.Count > 0)
        {
            var notes = analysis.Comments.Where(c => c.Key >= start && c.Key < end).Take(10).Select(c => $"0x{c.Key:X}: {c.Value}").ToArray();
            if (notes.Length > 0) text.AppendLine("User comments: " + string.Join(" | ", notes));
        }
        text.AppendLine();
        text.AppendLine("Disassembly (Intel syntax):");
        var rows = analysis.Listing(start, MaxFunctionRows + 20)
            .Where(r => r.Kind != RowKind.Separator && r.Address < end)
            .Where((r, index) => index == 0 || r.Kind != RowKind.Label || !r.Text.EndsWith(" proc"))
            .Take(MaxFunctionRows).ToArray();
        foreach (var row in rows) text.AppendLine(Line(row));
        var strings = rows.Select(r => r.Comment).Where(c => c.StartsWith('"')).Distinct().Take(15).ToArray();
        if (strings.Length > 0) text.AppendLine().AppendLine("Strings used: " + string.Join(", ", strings));
        var imports = rows.Where(r => r.Comment.Contains('!') && !r.Comment.StartsWith('"')).Select(r => r.Comment).Distinct().Take(20).ToArray();
        if (imports.Length > 0) text.AppendLine("Imports called: " + string.Join(", ", imports));
    }

    private static void AppendFile(CodeAnalysis analysis, StringBuilder text)
    {
        var image = analysis.Image;
        text.AppendLine();
        text.AppendLine("Sections: " + string.Join(", ", image.Sections.Select(s => $"{s.Name} {s.Permissions} {s.SizeText}")));
        foreach (var library in image.Imports.GroupBy(i => i.Library).Take(25))
            text.AppendLine($"Imports from {library.Key}: {string.Join(", ", library.Select(i => i.Function).Take(40))}");
        if (image.Exports.Count > 0)
            text.AppendLine("Exports: " + string.Join(", ", image.Exports.Select(e => e.Name).Take(40)));
        var strings = analysis.StringRows().Where(s => s.References > 0).OrderByDescending(s => s.References).Take(40)
            .Select(s => $"\"{(s.Text.Length > 70 ? s.Text[..70] + "…" : s.Text)}\"").ToArray();
        if (strings.Length > 0) text.AppendLine("Referenced strings: " + string.Join(", ", strings));
        var busiest = analysis.FunctionRows().OrderByDescending(f => f.CalledBy).Take(10).Select(f => $"{f.Name} ({f.CalledBy} callers)");
        text.AppendLine("Most-called functions: " + string.Join(", ", busiest));
    }

    private static string Line(ListingRow row) =>
        row.Kind == RowKind.Label ? row.Text
            : $"{row.AddressText}  {row.Text}{(string.IsNullOrEmpty(row.Comment) ? "" : "   ; " + row.Comment)}";

    /// <summary>Reads a NAME: line from a model reply and returns it when it's a valid function name.</summary>
    public static string? SuggestedName(string answer)
    {
        var match = NameLine().Match(answer);
        if (!match.Success) return null;
        var name = match.Groups[1].Value.Trim('`', '*', ' ');
        return name.Length is > 0 and <= CodeAnalysis.MaxNameLength && ValidName().IsMatch(name) ? name : null;
    }

    /// <summary>A one-line summary of an answer, suitable for a listing comment.</summary>
    public static string CommentFrom(string answer)
    {
        var lines = answer.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !line.StartsWith("NAME:", StringComparison.OrdinalIgnoreCase)).ToArray();
        var first = lines.FirstOrDefault(line => line.Length > 0) ?? "";
        first = first.TrimStart('#', '*', '-', ' ').Replace("**", "");
        return "AI: " + (first.Length > CodeAnalysis.MaxCommentLength - 4 ? first[..(CodeAnalysis.MaxCommentLength - 5)] + "…" : first);
    }

    [GeneratedRegex(@"(?im)^\s*\**NAME\**\s*:[\s*`]*([^\s*`]+)")]
    private static partial Regex NameLine();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex ValidName();
}
