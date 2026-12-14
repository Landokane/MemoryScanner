using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Iced.Intel;
using Decoder = Iced.Intel.Decoder;

namespace MemoryScanner.Core.Disassembly;

public enum XrefKind { Call, Jump, Data }
public enum RowKind { Separator, Label, Instruction, Data }

public sealed record CodeXref(ulong From, ulong To, XrefKind Kind, string FromName)
{
    public string FromText => $"0x{From:X}";
    public string KindText => Kind switch { XrefKind.Call => "Call", XrefKind.Jump => "Jump", _ => "Data" };
}

public sealed record FunctionRow(ulong Address, string Name, int Size, int Instructions, int Calls, int CalledBy)
{
    public string AddressText => $"0x{Address:X}";
}

public sealed record StringRow(ulong Address, string Text, string Encoding, int References)
{
    public string AddressText => $"0x{Address:X}";
}

public sealed record ListingRow(ulong Address, string AddressText, string Bytes, string Text, string Comment, RowKind Kind,
    ulong? Target, string Mnemonic)
{
    public bool IsLabel => Kind == RowKind.Label;
    public bool IsSeparator => Kind == RowKind.Separator;
    public string? Explanation => Kind == RowKind.Separator ? null : InstructionGuide.Explain(this);
}

public sealed record AnalysisNote(string Address, string Text);

/// <summary>Static analysis of a PE file: functions, cross-references, strings, names, and a disassembly listing.</summary>
public sealed partial class CodeAnalysis
{
    public const int MaxInstructions = 4_000_000;
    public const int MaxStrings = 200_000;
    public const int MaxNameLength = 100;
    public const int MaxCommentLength = 300;
    private readonly HashSet<ulong> _instructionStarts = [];
    private readonly Dictionary<ulong, FunctionInfo> _functions = [];
    private readonly HashSet<ulong> _branchTargets = [];
    private readonly Dictionary<ulong, List<CodeXref>> _xrefsTo = [];
    private readonly Dictionary<ulong, List<CodeXref>> _xrefsFrom = [];
    private readonly Dictionary<ulong, StringRow> _strings = [];
    private readonly Dictionary<ulong, string> _builtInNames = [];
    private readonly Dictionary<ulong, string> _userNames = [];
    private readonly Dictionary<ulong, string> _comments = [];
    private readonly Dictionary<ulong, string> _bookmarks = [];
    private string _freeNotes = "";
    private readonly Dictionary<ulong, PeImport> _importSlots = [];
    private ulong[] _sortedStarts = [];
    private ulong[] _sortedFunctions = [];

    private CodeAnalysis(PeImage image) => Image = image;

    public PeImage Image { get; }
    public int InstructionCount => _instructionStarts.Count;
    public int FunctionCount => _functions.Count;
    public int StringCount => _strings.Count;
    public bool Truncated { get; private set; }
    public IReadOnlyDictionary<ulong, string> UserNames => _userNames;
    public IReadOnlyDictionary<ulong, string> Comments => _comments;
    public IReadOnlyDictionary<ulong, string> Bookmarks => _bookmarks;

    /// <summary>Goes up by one on every change to names, comments, bookmarks, or notes, so the database knows when to save.</summary>
    public int Revision { get; private set; }

    public static Task<CodeAnalysis> AnalyzeAsync(PeImage image, CancellationToken cancellation = default) =>
        Task.Run(() => Analyze(image, cancellation), cancellation);

    public static CodeAnalysis Analyze(PeImage image, CancellationToken cancellation = default)
    {
        var analysis = new CodeAnalysis(image);
        analysis.Run(cancellation);
        return analysis;
    }

    private void Run(CancellationToken cancellation)
    {
        foreach (var import in Image.Imports)
        {
            _importSlots.TryAdd(import.SlotAddress, import);
            _builtInNames.TryAdd(import.SlotAddress, import.Display);
        }
        foreach (var export in Image.Exports.Where(export => export.Forwarder is null))
            _builtInNames.TryAdd(export.Address, Clean(export.Name));
        if (Image.EntryPoint != 0) _builtInNames[Image.EntryPoint] = Image.IsDll ? "DllEntryPoint" : "start";

        var queue = new Queue<ulong>();
        void Seed(ulong address) { if (Image.IsCode(address) && !_functions.ContainsKey(address)) { _functions[address] = new(); queue.Enqueue(address); } }
        if (Image.EntryPoint != 0) Seed(Image.EntryPoint);
        foreach (var export in Image.Exports.Where(export => export.Forwarder is null)) Seed(export.Address);
        foreach (var start in Image.UnwindStarts) Seed(start);

        while (queue.Count > 0 && !Truncated)
        {
            cancellation.ThrowIfCancellationRequested();
            var start = queue.Dequeue();
            Trace(start, _functions[start], Seed, cancellation);
        }

        foreach (var (address, _) in _functions) _builtInNames.TryAdd(address, $"sub_{address:X}");
        FindStrings(cancellation);
        _sortedStarts = [.. _instructionStarts.Order()];
        _sortedFunctions = [.. _functions.Keys.Order()];
    }

    private void Trace(ulong start, FunctionInfo info, Action<ulong> seed, CancellationToken cancellation)
    {
        var pending = new Stack<ulong>();
        pending.Push(start);
        info.End = start;
        while (pending.Count > 0)
        {
            var address = pending.Pop();
            var available = Image.Available(address);
            var offset = Image.FileOffset(address);
            if (available <= 0 || offset < 0 || !Image.IsCode(address)) continue;
            var decoder = Decoder.Create(Image.Bitness, new ByteArrayCodeReader(Image.Raw, offset, available), address);
            while (true)
            {
                if (decoder.IP >= address + (ulong)available || !_instructionStarts.Add(decoder.IP)) break;
                if (_instructionStarts.Count > MaxInstructions) { Truncated = true; return; }
                if ((_instructionStarts.Count & 0xFFFF) == 0) cancellation.ThrowIfCancellationRequested();
                decoder.Decode(out var instruction);
                if (instruction.IsInvalid) { _instructionStarts.Remove(instruction.IP); break; }
                info.Instructions++;
                info.End = Math.Max(info.End, instruction.NextIP);
                RecordData(instruction);
                var stop = false;
                switch (instruction.FlowControl)
                {
                    case FlowControl.Call:
                        if (NearTarget(instruction) is ulong callee && Image.IsCode(callee))
                        {
                            AddXref(instruction.IP, callee, XrefKind.Call);
                            info.Calls++;
                            seed(callee);
                        }
                        break;
                    case FlowControl.IndirectCall:
                        info.Calls++;
                        break;
                    case FlowControl.ConditionalBranch:
                        if (NearTarget(instruction) is ulong branch && Image.IsCode(branch))
                        {
                            AddXref(instruction.IP, branch, XrefKind.Jump);
                            _branchTargets.Add(branch);
                            pending.Push(branch);
                        }
                        break;
                    case FlowControl.UnconditionalBranch:
                        if (NearTarget(instruction) is ulong jump && Image.IsCode(jump))
                        {
                            AddXref(instruction.IP, jump, XrefKind.Jump);
                            if (_functions.ContainsKey(jump)) { /* tail call into a known function */ }
                            else { _branchTargets.Add(jump); pending.Push(jump); }
                        }
                        stop = true;
                        break;
                    case FlowControl.IndirectBranch:
                    case FlowControl.Return:
                    case FlowControl.Exception:
                        stop = true;
                        break;
                    case FlowControl.Interrupt:
                        stop = instruction.Mnemonic is Mnemonic.Int3 or Mnemonic.Int1 || (instruction.Mnemonic == Mnemonic.Int && instruction.Immediate8 == 0x29);
                        break;
                }
                if (stop) break;
            }
        }
    }

    private static ulong? NearTarget(in Instruction instruction) =>
        instruction.Op0Kind is OpKind.NearBranch16 or OpKind.NearBranch32 or OpKind.NearBranch64 ? instruction.NearBranchTarget : null;

    private void RecordData(in Instruction instruction)
    {
        for (var operand = 0; operand < instruction.OpCount; operand++)
        {
            ulong? target = null;
            var kind = instruction.GetOpKind(operand);
            if (kind == OpKind.Memory)
            {
                if (instruction.IsIPRelativeMemoryOperand) target = instruction.IPRelativeMemoryAddress;
                else if (!Image.Is64Bit && instruction.MemoryBase == Register.None && instruction.MemoryIndex == Register.None)
                    target = instruction.MemoryDisplacement64;
            }
            else if (!Image.Is64Bit && kind is OpKind.Immediate32)
                target = instruction.GetImmediate(operand);
            if (target is not ulong address || !InImage(address)) continue;
            var xref = instruction.FlowControl is FlowControl.IndirectCall or FlowControl.IndirectBranch && _importSlots.ContainsKey(address)
                ? XrefKind.Call : XrefKind.Data;
            AddXref(instruction.IP, address, xref);
        }
    }

    private bool InImage(ulong address) => address >= Image.ImageBase && address - Image.ImageBase < Math.Max(Image.ImageSize, 1);

    private void AddXref(ulong from, ulong to, XrefKind kind)
    {
        var xref = new CodeXref(from, to, kind, "");
        if (!_xrefsTo.TryGetValue(to, out var into)) _xrefsTo[to] = into = [];
        if (into.Count < 5_000) into.Add(xref);
        if (!_xrefsFrom.TryGetValue(from, out var outOf)) _xrefsFrom[from] = outOf = [];
        outOf.Add(xref);
    }

    private void FindStrings(CancellationToken cancellation)
    {
        var raw = Image.Raw;
        foreach (var section in Image.Sections)
        {
            cancellation.ThrowIfCancellationRequested();
            var minimum = section.IsExecutable ? 8 : 5;
            var end = section.FileOffset + section.RawSize;
            var run = -1;
            for (var at = section.FileOffset; at <= end && _strings.Count < MaxStrings; at++)
            {
                var printable = at < end && IsText(raw[at]);
                if (printable) { if (run < 0) run = at; continue; }
                if (run >= 0 && at - run >= minimum)
                    AddString(section, run, Encoding.ASCII.GetString(raw, run, Math.Min(at - run, 400)), "ASCII");
                run = -1;
            }
            run = -1;
            for (var at = section.FileOffset; at + 1 <= end && _strings.Count < MaxStrings; at += 2)
            {
                var printable = at + 1 < end && raw[at + 1] == 0 && IsText(raw[at]);
                if (printable) { if (run < 0) run = at; continue; }
                if (run >= 0 && (at - run) / 2 >= minimum)
                    AddString(section, run, Encoding.Unicode.GetString(raw, run, Math.Min(at - run, 800)), "UTF-16");
                run = -1;
            }
        }
    }

    private void AddString(PeSection section, int fileOffset, string text, string encoding)
    {
        var address = section.Address + (ulong)(fileOffset - section.FileOffset);
        if (_strings.ContainsKey(address)) return;
        var references = _xrefsTo.TryGetValue(address, out var xrefs) ? xrefs.Count : 0;
        _strings[address] = new(address, text, encoding, references);
    }

    private static bool IsText(byte value) => value is >= 0x20 and <= 0x7E or (byte)'\t';

    // ---------- Names, comments, and lookups ----------

    public string? NameOf(ulong address)
    {
        if (_userNames.TryGetValue(address, out var user)) return user;
        if (_builtInNames.TryGetValue(address, out var name)) return name;
        if (_branchTargets.Contains(address)) return $"loc_{address:X}";
        if (_strings.ContainsKey(address)) return $"str_{address:X}";
        return null;
    }

    public string Describe(ulong address)
    {
        if (NameOf(address) is string exact) return exact;
        if (FunctionContaining(address) is ulong function) return $"{NameOf(function)}+0x{address - function:X}";
        return $"0x{address:X}";
    }

    public ulong? FunctionContaining(ulong address)
    {
        var index = Array.BinarySearch(_sortedFunctions, address);
        if (index < 0) index = ~index - 1;
        if (index < 0) return null;
        var start = _sortedFunctions[index];
        return address < Math.Max(_functions[start].End, start + 1) ? start : null;
    }

    public bool IsFunction(ulong address) => _functions.ContainsKey(address);

    public ulong? FunctionEnd(ulong start) => _functions.TryGetValue(start, out var info) ? Math.Max(info.End, start + 1) : null;

    /// <summary>Free-form notes about the whole file, saved alongside names and comments.</summary>
    public string FreeNotes
    {
        get => _freeNotes;
        set { if (value != _freeNotes) { _freeNotes = value; Revision++; } }
    }

    public const int MaxBookmarks = 10_000;

    /// <summary>Adds a bookmark at the address, or removes the one that is there. Returns true when the address is now bookmarked.</summary>
    public bool ToggleBookmark(ulong address, string label = "")
    {
        if (!InImage(address)) throw new ArgumentException($"0x{address:X} is outside this file’s image.");
        Revision++;
        if (_bookmarks.Remove(address)) return false;
        if (_bookmarks.Count >= MaxBookmarks) throw new ArgumentException($"You can keep up to {MaxBookmarks:N0} bookmarks.");
        label = label.Trim();
        _bookmarks[address] = label.Length > MaxCommentLength ? label[..MaxCommentLength] : label;
        return true;
    }

    public sealed record BookmarkRow(ulong Address, string Where, string Note)
    {
        public string AddressText => $"0x{Address:X}";
    }

    /// <summary>Bookmarks in address order, each with its name or position and its comment or label.</summary>
    public IReadOnlyList<BookmarkRow> BookmarkRows() => [.. _bookmarks.OrderBy(pair => pair.Key).Select(pair =>
        new BookmarkRow(pair.Key, NameOf(pair.Key) ?? Describe(pair.Key),
            pair.Value.Length > 0 ? pair.Value : _comments.GetValueOrDefault(pair.Key, "")))];

    /// <summary>Removes every name, comment, bookmark, and note you added. The file's own names stay.</summary>
    public void ClearNotes()
    {
        _userNames.Clear();
        _comments.Clear();
        _bookmarks.Clear();
        _freeNotes = "";
        Revision++;
    }

    /// <summary>All named locations: your names, functions, labels, imports, exports, and commented addresses.</summary>
    public IReadOnlyList<SymbolRow> Symbols(string? filter = null)
    {
        var rows = new Dictionary<ulong, SymbolRow>();
        void Add(ulong address, string name, string kind)
        {
            if (!rows.ContainsKey(address)) rows[address] = new(address, name, kind);
        }
        foreach (var (address, name) in _userNames) Add(address, name, "Your name");
        foreach (var function in _sortedFunctions) Add(function, NameOf(function) ?? $"sub_{function:X}", "Function");
        foreach (var export in Image.Exports.Where(e => e.Forwarder is null)) Add(export.Address, NameOf(export.Address) ?? export.Name, "Export");
        foreach (var import in Image.Imports) Add(import.SlotAddress, import.Display, "Import");
        foreach (var (address, _) in _comments) Add(address, NameOf(address) ?? Describe(address), "Comment");
        foreach (var (address, _) in _bookmarks) Add(address, NameOf(address) ?? Describe(address), "Bookmark");
        return [.. rows.Values
            .Where(row => string.IsNullOrWhiteSpace(filter) || row.Name.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) || row.AddressText.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(row => row.Address).Take(50_000)];
    }

    /// <summary>Names that start with the given prefix, for command-bar and Go-to completion.</summary>
    public IReadOnlyList<string> CompleteName(string prefix)
    {
        prefix = prefix.Trim();
        if (prefix.Length == 0) return [];
        return [.. _userNames.Values.Concat(_builtInNames.Values)
            .Where(name => name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.OrdinalIgnoreCase).Take(20)];
    }

    public sealed record SymbolRow(ulong Address, string Name, string Kind)
    {
        public string AddressText => $"0x{Address:X}";
    }

    /// <summary>Formats a block of bytes as hex and ASCII rows, for a dump view.</summary>
    public IReadOnlyList<ByteRow> HexDump(ulong address, int rows = 16)
    {
        var section = Image.SectionAt(address);
        var result = new List<ByteRow>();
        if (section is null) return result;
        var start = address - (address % 16);
        for (var row = 0; row < rows; row++)
        {
            var at = start + (ulong)(row * 16);
            if (at < section.Address || at >= section.End) break;
            var bytes = Image.Read(at, 16);
            if (bytes.Length == 0) break;
            var hex = string.Join(' ', bytes.ToArray().Select(b => b.ToString("X2")));
            var ascii = new string(bytes.ToArray().Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray());
            result.Add(new($"0x{at:X}", $"0x{at:X}", hex, ascii, 0));
        }
        return result;
    }

    public IReadOnlyList<CodeXref> XrefsTo(ulong address) =>
        _xrefsTo.TryGetValue(address, out var list) ? list.Select(x => x with { FromName = Describe(x.From) }).ToArray() : [];

    public IReadOnlyList<CodeXref> XrefsFrom(ulong address) =>
        _xrefsFrom.TryGetValue(address, out var list) ? list.Select(x => x with { FromName = Describe(x.To) }).ToArray() : [];

    public IReadOnlyList<FunctionRow> FunctionRows(string? filter = null)
    {
        var rows = new List<FunctionRow>(_functions.Count);
        foreach (var address in _sortedFunctions)
        {
            var name = NameOf(address) ?? $"sub_{address:X}";
            if (!Matches(filter, name, address)) continue;
            var info = _functions[address];
            var calledBy = _xrefsTo.TryGetValue(address, out var xrefs) ? xrefs.Count(x => x.Kind == XrefKind.Call) : 0;
            rows.Add(new(address, name, (int)Math.Min(info.End - address, int.MaxValue), info.Instructions, info.Calls, calledBy));
        }
        return rows;
    }

    public IReadOnlyList<StringRow> StringRows(string? filter = null) =>
        [.. _strings.Values.Where(row => Matches(filter, row.Text, row.Address)).OrderBy(row => row.Address).Take(50_000)];

    public StringRow? StringAt(ulong address) => _strings.GetValueOrDefault(address);

    private static bool Matches(string? filter, string text, ulong address) =>
        string.IsNullOrWhiteSpace(filter) || text.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase) ||
        $"0x{address:X}".Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts a virtual address, an offset from the image base (RVA), or a known name.</summary>
    public ulong Resolve(string input)
    {
        var text = input.Trim();
        if (text.Length == 0) throw new ArgumentException("Enter an address, an offset from the image base, or a name.");
        ulong number;
        try { number = NumericText.Address(text); }
        catch (ArgumentException)
        {
            foreach (var (address, name) in _userNames.Concat(_builtInNames))
                if (string.Equals(name, text, StringComparison.OrdinalIgnoreCase)) return address;
            foreach (var import in Image.Imports)
                if (string.Equals(import.Function, text, StringComparison.OrdinalIgnoreCase)) return import.SlotAddress;
            throw new ArgumentException($"No address or name matches “{text}”.");
        }
        if (!InImage(number) && number < Image.ImageSize) number += Image.ImageBase;
        if (!InImage(number)) throw new ArgumentException($"0x{number:X} is outside this file’s image (0x{Image.ImageBase:X}–0x{Image.ImageBase + Image.ImageSize:X}).");
        return number;
    }

    public void Rename(ulong address, string name)
    {
        name = name.Trim();
        if (name.Length == 0) { if (_userNames.Remove(address)) Revision++; return; }
        if (name.Length > MaxNameLength || !NamePattern().IsMatch(name))
            throw new ArgumentException($"Names use letters, digits, and _ @ $ ? . : < > ~, up to {MaxNameLength} characters, with no spaces.");
        var clash = _userNames.Concat(_builtInNames).FirstOrDefault(pair => pair.Key != address && string.Equals(pair.Value, name, StringComparison.Ordinal));
        if (clash.Value is not null) throw new ArgumentException($"“{name}” is already used at 0x{clash.Key:X}.");
        _userNames[address] = name;
        Revision++;
    }

    public void SetComment(ulong address, string comment)
    {
        comment = comment.Trim();
        if (comment.Length > MaxCommentLength) throw new ArgumentException($"Comments can be up to {MaxCommentLength} characters.");
        if (comment.Length == 0) _comments.Remove(address);
        else _comments[address] = comment;
        Revision++;
    }

    public const int MaxFreeNotes = 20_000;

    public string SaveNotes() => JsonSerializer.Serialize(new NotesFile(3, Image.Fingerprint,
        [.. _userNames.OrderBy(p => p.Key).Select(p => new AnalysisNote($"0x{p.Key:X}", p.Value))],
        [.. _comments.OrderBy(p => p.Key).Select(p => new AnalysisNote($"0x{p.Key:X}", p.Value))],
        FreeNotes.Length == 0 ? null : FreeNotes,
        _bookmarks.Count == 0 ? null : [.. _bookmarks.OrderBy(p => p.Key).Select(p => new AnalysisNote($"0x{p.Key:X}", p.Value))]),
        new JsonSerializerOptions { WriteIndented = true });

    /// <summary>Adds the names, comments, bookmarks, and notes from a saved file. With replace, what you had is cleared first, after the file checks out.</summary>
    public int LoadNotes(string json, bool replace = false)
    {
        var file = JsonSerializer.Deserialize<NotesFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (file is null || file.Version is not (1 or 2 or 3) || file.Names is null || file.Comments is null)
            throw new ArgumentException("Choose a Memory Scanner disassembly notes or database file (version 1 to 3).");
        if (!string.Equals(file.Sha256, Image.Fingerprint, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("These notes belong to a different file.");
        if (file.Names.Count + file.Comments.Count + (file.Bookmarks?.Count ?? 0) > 60_000) throw new ArgumentException("The notes file has too many entries.");
        if (file.Notes is { Length: > MaxFreeNotes }) throw new ArgumentException("The notes text in the file is too long.");
        var names = file.Names.Select(n => (NumericText.Address(n.Address), n.Text)).ToArray();
        var comments = file.Comments.Select(n => (NumericText.Address(n.Address), n.Text)).ToArray();
        if (replace) ClearNotes();
        foreach (var (address, text) in names) Rename(address, text);
        foreach (var (address, text) in comments) SetComment(address, text);
        var bookmarks = (file.Bookmarks ?? []).Select(n => (NumericText.Address(n.Address), n.Text ?? "")).ToArray();
        foreach (var (address, text) in bookmarks)
            if (!_bookmarks.ContainsKey(address) && InImage(address)) ToggleBookmark(address, text);
        if (!string.IsNullOrEmpty(file.Notes)) FreeNotes = file.Notes;
        return names.Length + comments.Length + bookmarks.Length;
    }

    private sealed record NotesFile(int Version, string Sha256, IReadOnlyList<AnalysisNote> Names,
        IReadOnlyList<AnalysisNote> Comments, string? Notes = null, IReadOnlyList<AnalysisNote>? Bookmarks = null);

    [GeneratedRegex(@"^[A-Za-z0-9_@$?.:<>~!]+$")]
    private static partial Regex NamePattern();

    private static string Clean(string name) => name.Length > MaxNameLength ? name[..MaxNameLength] : name;

    // ---------- Listing ----------

    /// <summary>Builds listing rows starting at an address: code is decoded, data is shown as bytes or strings.</summary>
    public IReadOnlyList<ListingRow> Listing(ulong start, int maxRows = 400)
    {
        var rows = new List<ListingRow>();
        var section = Image.SectionAt(start);
        if (section is null) return rows;
        var available = Image.Available(start);
        if (available <= 0)
        {
            rows.Add(new(start, $"0x{start:X}", "", "; no file bytes here (uninitialized data)", "", RowKind.Data, null, ""));
            return rows;
        }
        return section.IsExecutable ? CodeRows(start, available, maxRows, rows) : DataRows(start, available, maxRows, rows);
    }

    private List<ListingRow> CodeRows(ulong start, int available, int maxRows, List<ListingRow> rows)
    {
        var formatter = new IntelFormatter(new NameResolver(this));
        formatter.Options.UppercaseHex = true;
        formatter.Options.FirstOperandCharIndex = 8;
        formatter.Options.SpaceAfterOperandSeparator = true;
        var output = new StringOutput();
        var decoder = Decoder.Create(Image.Bitness, new ByteArrayCodeReader(Image.Raw, Image.FileOffset(start), available), start);
        var end = start + (ulong)available;
        while (rows.Count < maxRows && decoder.IP < end)
        {
            decoder.Decode(out var instruction);
            var address = instruction.IP;
            AddLabels(address, rows);
            var length = instruction.IsInvalid ? 1 : instruction.Length;
            var bytes = Image.Read(address, length);
            var hex = Convert.ToHexString(bytes[..Math.Min(bytes.Length, 8)]);
            hex = string.Join(' ', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2))) + (bytes.Length > 8 ? " …" : "");
            string text;
            if (instruction.IsInvalid) text = $"db      {bytes[0]:X2}h";
            else { formatter.Format(instruction, output); text = output.ToStringAndReset(); }
            ulong? target = NearTarget(instruction);
            if (target is null && _xrefsFrom.TryGetValue(address, out var outgoing)) target = outgoing[0].To;
            rows.Add(new(address, $"0x{address:X}", hex, text, AutoComment(address, instruction), RowKind.Instruction, target,
                instruction.IsInvalid ? "db" : instruction.Mnemonic.ToString().ToLowerInvariant()));
            if (instruction.IsInvalid && address + 1 < end)
            {
                var next = address + 1;
                decoder = Decoder.Create(Image.Bitness, new ByteArrayCodeReader(Image.Raw, Image.FileOffset(next), (int)(end - next)), next);
            }
        }
        return rows;
    }

    private void AddLabels(ulong address, List<ListingRow> rows)
    {
        var isFunction = _functions.ContainsKey(address) || address == Image.EntryPoint;
        var name = NameOf(address);
        if (!isFunction && (name is null || _strings.ContainsKey(address))) return;
        if (isFunction) rows.Add(new(address, "", "", "", "", RowKind.Separator, null, ""));
        var xrefs = _xrefsTo.TryGetValue(address, out var list) ? list : [];
        var summary = xrefs.Count == 0 ? "" :
            $"{(xrefs[0].Kind == XrefKind.Data ? "DATA" : "CODE")} XREF: {Describe(xrefs[0].From)}{(xrefs.Count > 1 ? $" (+{xrefs.Count - 1} more)" : "")}";
        rows.Add(new(address, $"0x{address:X}", "", isFunction ? $"{name ?? $"sub_{address:X}"} proc" : $"{name}:", summary, RowKind.Label, null, ""));
    }

    private string AutoComment(ulong address, in Instruction instruction)
    {
        if (_comments.TryGetValue(address, out var user)) return user;
        if (!_xrefsFrom.TryGetValue(address, out var outgoing)) return "";
        foreach (var xref in outgoing)
        {
            if (_strings.TryGetValue(xref.To, out var text)) return $"\"{Shorten(text.Text, 60)}\"";
            if (_importSlots.TryGetValue(xref.To, out var import)) return import.Display;
        }
        return "";
    }

    private List<ListingRow> DataRows(ulong start, int available, int maxRows, List<ListingRow> rows)
    {
        var width = Image.Is64Bit ? 8 : 4;
        var address = start;
        var end = start + (ulong)available;
        while (rows.Count < maxRows && address < end)
        {
            var left = (int)(end - address);
            if (NameOf(address) is string name && !_strings.ContainsKey(address) && !_importSlots.ContainsKey(address))
                rows.Add(new(address, $"0x{address:X}", "", $"{name}:", XrefSummary(address), RowKind.Label, null, ""));
            var comment = _comments.GetValueOrDefault(address) ?? XrefSummary(address);
            if (_strings.TryGetValue(address, out var text))
            {
                var size = text.Encoding == "ASCII" ? text.Text.Length + 1 : text.Text.Length * 2 + 2;
                rows.Add(new(address, $"0x{address:X}", "", $"{NameOf(address)} {(text.Encoding == "ASCII" ? "db" : "du")} \"{Shorten(text.Text, 80)}\", 0",
                    comment, RowKind.Data, null, ""));
                address += (ulong)Math.Min(size, left);
                continue;
            }
            if (_importSlots.TryGetValue(address, out var import))
            {
                rows.Add(new(address, $"0x{address:X}", "", $"{(width == 8 ? "dq" : "dd")}      {import.Display}", comment, RowKind.Data, null, ""));
                address += (ulong)Math.Min(width, left);
                continue;
            }
            var count = Math.Min(Math.Min(16, left), NextInteresting(address, end));
            var bytes = Image.Read(address, count);
            var hex = string.Join(' ', bytes.ToArray().Select(b => b.ToString("X2")));
            var ascii = new string(bytes.ToArray().Select(b => b is >= 32 and <= 126 ? (char)b : '.').ToArray());
            rows.Add(new(address, $"0x{address:X}", hex, $"db      {string.Join(", ", bytes.ToArray().Select(b => $"{b:X2}h"))}",
                string.IsNullOrEmpty(comment) ? ascii : comment, RowKind.Data, null, ""));
            address += (ulong)Math.Max(1, bytes.Length);
        }
        return rows;
    }

    private int NextInteresting(ulong address, ulong end)
    {
        for (var step = 1; step < 16 && address + (ulong)step < end; step++)
        {
            var next = address + (ulong)step;
            if (_strings.ContainsKey(next) || _importSlots.ContainsKey(next) || _xrefsTo.ContainsKey(next) || _userNames.ContainsKey(next)) return step;
        }
        return 16;
    }

    private string XrefSummary(ulong address) =>
        _xrefsTo.TryGetValue(address, out var list) && list.Count > 0
            ? $"XREF: {Describe(list[0].From)}{(list.Count > 1 ? $" (+{list.Count - 1} more)" : "")}" : "";

    private static string Shorten(string text, int limit) =>
        (text.Length > limit ? text[..limit] + "…" : text).Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t");

    /// <summary>Finds a listing start about <paramref name="rows"/> instructions before the address.</summary>
    public ulong PreviousStart(ulong address, int rows = 200)
    {
        var section = Image.SectionAt(address);
        if (section is null) return address;
        if (section.IsExecutable)
        {
            var index = Array.BinarySearch(_sortedStarts, address);
            if (index < 0) index = ~index;
            var target = Math.Max(0, index - rows);
            if (index > 0 && _sortedStarts[target] >= section.Address) return _sortedStarts[target];
        }
        var back = (ulong)rows * (section.IsExecutable ? 4UL : 16UL);
        return address - section.Address > back ? address - back : section.Address;
    }

    private sealed class FunctionInfo
    {
        public ulong End;
        public int Instructions;
        public int Calls;
    }

    private sealed class NameResolver(CodeAnalysis analysis) : ISymbolResolver
    {
        public bool TryGetSymbol(in Instruction instruction, int operand, int instructionOperand, ulong address, int addressSize, out SymbolResult symbol)
        {
            if (analysis.InImage(address) && analysis.NameOf(address) is string name)
            {
                symbol = new SymbolResult(address, name);
                return true;
            }
            symbol = default;
            return false;
        }
    }
}
