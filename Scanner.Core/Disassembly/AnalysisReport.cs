using System.Globalization;
using System.Net;
using System.Text;

namespace MemoryScanner.Core.Disassembly;

public enum ReportFormat { Markdown, Html }

/// <summary>
/// A shareable write-up of everything the Disassembly window knows about a file: overview, fingerprints,
/// sections, imports, exports, notable functions and strings, and your own names, comments, and notes.
/// </summary>
public static class AnalysisReport
{
    public const int TopFunctions = 40;
    public const int TopStrings = 300;
    public const int MaxExports = 2000;

    private abstract record Block;
    private sealed record Paragraph(string Text) : Block;
    private sealed record Bullets(IReadOnlyList<string> Items) : Block;
    private sealed record Table(string[] Headers, IReadOnlyList<string[]> Rows, bool Code = false) : Block;
    private sealed record Preformatted(string Text) : Block;
    private sealed record Section(string Heading, IReadOnlyList<Block> Blocks);

    public static string Create(CodeAnalysis analysis, PeOverview overview, ReportFormat format, DateTime? generated = null)
    {
        var sections = Outline(analysis, overview);
        var title = $"{analysis.Image.Name}: static analysis report";
        var stamp = (generated ?? DateTime.UtcNow).ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
        var subtitle = $"Generated {stamp}. The file was read from disk, never run.";
        return format == ReportFormat.Html ? Html(title, subtitle, sections) : Markdown(title, subtitle, sections);
    }

    private static List<Section> Outline(CodeAnalysis analysis, PeOverview overview)
    {
        var image = analysis.Image;
        var sections = new List<Section>
        {
            new("Summary", [new Bullets(overview.Highlights)]),
            new("File facts", [new Table(["Fact", "Value"], overview.Facts.Select(f => new[] { f.Label, f.Value }).ToList())]),
            new("Fingerprints", [new Table(["Hash", "Value"], overview.Hashes.Rows.Select(h => new[] { h.Name, h.Value }).ToList(), Code: true)]),
            new("Security features", [new Table(["Feature", "State", "What it means"], overview.Security.Select(s => new[] { s.Name, s.Enabled ? "On" : "Off", s.Meaning }).ToList())]),
            new("Sections", [new Table(["Name", "Address", "Size in memory", "Size on disk", "RWX", "Entropy", "Notes"],
                overview.Sections.Select(s => new[] { s.Name, s.AddressText, s.VirtualSizeText, s.RawSizeText, s.Permissions, s.EntropyText, s.Note }).ToList())]),
        };
        if (overview.Directories.Count > 0)
            sections.Add(new("Data directories", [new Table(["Directory", "Address (RVA)", "Size"],
                overview.Directories.Select(d => new[] { d.Name, d.AddressText, d.SizeText }).ToList())]));
        if (overview.ImportHints.Count > 0)
            sections.Add(new("What the imports suggest", [
                new Paragraph("Hints only: legitimate programs use most of these too."),
                new Table(["It may", "Because it imports"], overview.ImportHints.Select(h => new[] { h.Capability, h.Evidence }).ToList())]));

        var libraries = image.Imports.GroupBy(i => i.Library, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .Select(g => new[] { g.Key, g.Count().ToString(CultureInfo.InvariantCulture), string.Join(", ", g.Select(i => i.Function)) })
            .ToList();
        sections.Add(new($"Imports ({image.Imports.Count:N0} from {libraries.Count:N0} libraries)",
            libraries.Count == 0 ? [new Paragraph("No imports.")] : [new Table(["Library", "Count", "Functions"], libraries)]));

        if (image.Exports.Count > 0)
        {
            var exports = image.Exports.Take(MaxExports)
                .Select(e => new[] { e.Name, e.Ordinal.ToString(CultureInfo.InvariantCulture), e.Forwarder is null ? e.AddressText : $"forwarded to {e.Forwarder}" }).ToList();
            var blocks = new List<Block> { new Table(["Name", "Ordinal", "Address"], exports) };
            if (image.Exports.Count > MaxExports) blocks.Add(new Paragraph($"…and {image.Exports.Count - MaxExports:N0} more."));
            sections.Add(new($"Exports ({image.Exports.Count:N0})", blocks));
        }

        var functions = analysis.FunctionRows();
        string[] FunctionCells(FunctionRow f) =>
            [f.Name, f.AddressText, f.Size.ToString("N0", CultureInfo.InvariantCulture), f.Instructions.ToString("N0", CultureInfo.InvariantCulture),
             f.Calls.ToString("N0", CultureInfo.InvariantCulture), f.CalledBy.ToString("N0", CultureInfo.InvariantCulture)];
        string[] functionHeaders = ["Name", "Address", "Bytes", "Instructions", "Calls", "Called by"];
        var functionBlocks = new List<Block>
        {
            new Paragraph($"{analysis.FunctionCount:N0} functions and {analysis.InstructionCount:N0} instructions found." +
                (analysis.Truncated ? $" Analysis stopped at {CodeAnalysis.MaxInstructions:N0} instructions." : ""))
        };
        var named = functions.Where(f => analysis.UserNames.ContainsKey(f.Address)).ToList();
        if (named.Count > 0) { functionBlocks.Add(new Paragraph("Functions you named:")); functionBlocks.Add(new Table(functionHeaders, named.Select(FunctionCells).ToList())); }
        functionBlocks.Add(new Paragraph($"Most called (top {Math.Min(TopFunctions, functions.Count)}):"));
        functionBlocks.Add(new Table(functionHeaders, functions.OrderByDescending(f => f.CalledBy).ThenBy(f => f.Address).Take(TopFunctions).Select(FunctionCells).ToList()));
        functionBlocks.Add(new Paragraph($"Largest (top {Math.Min(TopFunctions, functions.Count)}):"));
        functionBlocks.Add(new Table(functionHeaders, functions.OrderByDescending(f => f.Size).ThenBy(f => f.Address).Take(TopFunctions).Select(FunctionCells).ToList()));
        sections.Add(new("Functions", functionBlocks));

        var strings = analysis.StringRows().OrderByDescending(s => s.References).ThenBy(s => s.Address).Take(TopStrings).ToList();
        sections.Add(new($"Strings ({analysis.StringCount:N0}, showing the {strings.Count:N0} most referenced)",
            strings.Count == 0 ? [new Paragraph("No strings found.")] :
            [new Table(["Address", "Kind", "Uses", "Text"], strings.Select(s => new[] { s.AddressText, s.Encoding, s.References.ToString(CultureInfo.InvariantCulture), s.Text }).ToList())]));

        var notes = new List<Block>();
        if (analysis.UserNames.Count > 0)
            notes.Add(new Table(["Address", "Your name"], analysis.UserNames.OrderBy(n => n.Key).Select(n => new[] { $"0x{n.Key:X}", n.Value }).ToList()));
        if (analysis.Comments.Count > 0)
            notes.Add(new Table(["Address", "Your comment"], analysis.Comments.OrderBy(c => c.Key).Select(c => new[] { $"0x{c.Key:X}", c.Value }).ToList()));
        if (!string.IsNullOrWhiteSpace(analysis.FreeNotes)) notes.Add(new Preformatted(analysis.FreeNotes.Trim()));
        sections.Add(new("Your notes", notes.Count == 0 ? [new Paragraph("No names, comments, or notes yet.")] : notes));
        return sections;
    }

    private static string Markdown(string title, string subtitle, List<Section> sections)
    {
        var text = new StringBuilder();
        text.Append("# ").AppendLine(Inline(title)).AppendLine().Append('_').Append(Inline(subtitle)).AppendLine("_").AppendLine();
        foreach (var section in sections)
        {
            text.Append("## ").AppendLine(Inline(section.Heading)).AppendLine();
            foreach (var block in section.Blocks)
            {
                switch (block)
                {
                    case Paragraph p: text.AppendLine(Inline(p.Text)); break;
                    case Bullets b: foreach (var item in b.Items) text.Append("- ").AppendLine(Inline(item)); break;
                    case Preformatted pre: text.AppendLine("```text").AppendLine(pre.Text.Replace("```", "'''")).AppendLine("```"); break;
                    case Table t:
                        text.Append("| ").AppendJoin(" | ", t.Headers.Select(Cell)).AppendLine(" |");
                        text.Append('|').AppendJoin("", t.Headers.Select(_ => " --- |")).AppendLine();
                        foreach (var row in t.Rows)
                            text.Append("| ").AppendJoin(" | ", row.Select(cell => t.Code && cell.Length > 0 ? $"`{Cell(cell)}`" : Cell(cell))).AppendLine(" |");
                        break;
                }
                text.AppendLine();
            }
        }
        return text.ToString();

        static string Inline(string value) => value.Replace("\r", " ").Replace("\n", " ");
        static string Cell(string value) => Inline(value).Replace("|", "\\|").Replace("`", "'");
    }

    private static string Html(string title, string subtitle, List<Section> sections)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder();
        html.AppendLine("<!DOCTYPE html>").AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\">")
            .Append("<title>").Append(E(title)).AppendLine("</title>")
            .AppendLine("<style>")
            .AppendLine("body{font:15px/1.5 'Segoe UI',system-ui,sans-serif;max-width:1100px;margin:32px auto;padding:0 20px;color:#16231f;background:#fbfdfc}")
            .AppendLine("h1{font-size:26px;margin-bottom:2px}h2{font-size:19px;margin-top:34px;border-bottom:2px solid #b3f387;padding-bottom:4px}")
            .AppendLine(".sub{color:#55685f;margin-top:0}table{border-collapse:collapse;width:100%;margin:8px 0 14px;font-size:13px}")
            .AppendLine("th,td{border:1px solid #d2ddd8;padding:5px 8px;text-align:left;vertical-align:top;overflow-wrap:anywhere}")
            .AppendLine("th{background:#eef5f1}tr:nth-child(even) td{background:#f6faf8}code,pre,.code{font-family:Consolas,monospace}")
            .AppendLine("pre{background:#f1f5f3;border:1px solid #d2ddd8;padding:10px;white-space:pre-wrap}")
            .AppendLine("</style></head><body>")
            .Append("<h1>").Append(E(title)).AppendLine("</h1>")
            .Append("<p class=\"sub\">").Append(E(subtitle)).AppendLine("</p>");
        foreach (var section in sections)
        {
            html.Append("<h2>").Append(E(section.Heading)).AppendLine("</h2>");
            foreach (var block in section.Blocks)
            {
                switch (block)
                {
                    case Paragraph p: html.Append("<p>").Append(E(p.Text)).AppendLine("</p>"); break;
                    case Bullets b:
                        html.AppendLine("<ul>");
                        foreach (var item in b.Items) html.Append("<li>").Append(E(item)).AppendLine("</li>");
                        html.AppendLine("</ul>");
                        break;
                    case Preformatted pre: html.Append("<pre>").Append(E(pre.Text)).AppendLine("</pre>"); break;
                    case Table t:
                        html.Append("<table><thead><tr>");
                        foreach (var header in t.Headers) html.Append("<th>").Append(E(header)).Append("</th>");
                        html.AppendLine("</tr></thead><tbody>");
                        foreach (var row in t.Rows)
                        {
                            html.Append("<tr>");
                            foreach (var cell in row) html.Append(t.Code ? "<td class=\"code\">" : "<td>").Append(E(cell)).Append("</td>");
                            html.AppendLine("</tr>");
                        }
                        html.AppendLine("</tbody></table>");
                        break;
                }
            }
        }
        return html.AppendLine("</body></html>").ToString();
    }
}
