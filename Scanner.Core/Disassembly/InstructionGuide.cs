namespace MemoryScanner.Core.Disassembly;

public sealed record TutorialStep(string Title, string Body, string Focus);

/// <summary>Plain-language explanations for instructions, panels, and the Disassembly tutorial.</summary>
public static class InstructionGuide
{
    private static readonly Dictionary<string, string> Mnemonics = new(StringComparer.OrdinalIgnoreCase)
    {
        ["mov"] = "Copies a value. The left operand receives a copy of the right operand. Nothing is calculated.",
        ["movzx"] = "Copies a smaller value into a bigger register and fills the extra high bits with zeros.",
        ["movsx"] = "Copies a smaller signed value into a bigger register and keeps its sign, so −1 stays −1.",
        ["movsxd"] = "Copies a signed 32-bit value into a 64-bit register and keeps its sign.",
        ["lea"] = "Load Effective Address. Calculates an address and stores the address itself, not the memory at it. Compilers also use it for quick arithmetic.",
        ["push"] = "Places a value on top of the stack. The stack pointer (rsp/esp) moves down to make room.",
        ["pop"] = "Takes the value on top of the stack and stores it in the operand. The stack pointer moves back up.",
        ["call"] = "Runs another function. The return address is pushed so execution can come back to the next line when that function returns.",
        ["ret"] = "Returns from the current function to the address saved by the matching call.",
        ["jmp"] = "Jumps to another address unconditionally. Execution does not come back automatically.",
        ["cmp"] = "Compares two values by subtracting them without saving the result. Only the flags change. A conditional jump usually follows.",
        ["test"] = "Performs a bitwise AND without saving the result. Only the flags change. test eax, eax is a common way to check for zero.",
        ["je"] = "Jump if equal. Taken when the previous cmp or test found the values equal (the zero flag is set). Also written jz.",
        ["jz"] = "Jump if zero. Taken when the zero flag is set, for example after test eax, eax when eax is 0.",
        ["jne"] = "Jump if not equal. Taken when the previous cmp or test found the values different (the zero flag is clear). Also written jnz.",
        ["jnz"] = "Jump if not zero. Taken when the zero flag is clear.",
        ["jg"] = "Jump if greater, for signed numbers.",
        ["jge"] = "Jump if greater or equal, for signed numbers.",
        ["jl"] = "Jump if less, for signed numbers.",
        ["jle"] = "Jump if less or equal, for signed numbers.",
        ["ja"] = "Jump if above, for unsigned numbers.",
        ["jae"] = "Jump if above or equal, for unsigned numbers.",
        ["jb"] = "Jump if below, for unsigned numbers.",
        ["jbe"] = "Jump if below or equal, for unsigned numbers.",
        ["add"] = "Adds the right operand to the left operand and stores the sum in the left operand.",
        ["sub"] = "Subtracts the right operand from the left operand. sub rsp, N at the start of a function reserves stack space.",
        ["inc"] = "Adds 1 to the operand.",
        ["dec"] = "Subtracts 1 from the operand.",
        ["imul"] = "Multiplies signed numbers.",
        ["mul"] = "Multiplies unsigned numbers.",
        ["idiv"] = "Divides signed numbers. The quotient and remainder go into fixed registers.",
        ["div"] = "Divides unsigned numbers. The quotient and remainder go into fixed registers.",
        ["xor"] = "Bitwise exclusive OR. xor eax, eax is the usual way to set a register to 0.",
        ["and"] = "Bitwise AND. Keeps only the bits set in both operands. Often used to mask bits.",
        ["or"] = "Bitwise OR. Sets bits that are set in either operand.",
        ["not"] = "Flips every bit of the operand.",
        ["neg"] = "Changes the sign of the operand, so 5 becomes −5.",
        ["shl"] = "Shifts bits left. Each step multiplies an unsigned value by 2.",
        ["shr"] = "Shifts bits right, filling with zeros. Each step divides an unsigned value by 2.",
        ["sar"] = "Shifts bits right and keeps the sign. Each step divides a signed value by 2.",
        ["nop"] = "No operation. Does nothing. Compilers use it as padding to line up code.",
        ["int3"] = "Breakpoint trap. Compilers also fill the gaps between functions with it.",
        ["cmovz"] = "Copies the value only if the zero flag is set. A branch-free if statement.",
        ["cmovnz"] = "Copies the value only if the zero flag is clear.",
        ["sete"] = "Sets a byte to 1 if the last comparison was equal, otherwise 0.",
        ["setne"] = "Sets a byte to 1 if the last comparison was not equal, otherwise 0.",
        ["leave"] = "Restores the stack and frame pointer before a function returns.",
        ["movaps"] = "Copies 16 bytes between SSE registers or aligned memory. Often used to save registers or copy data.",
        ["movups"] = "Copies 16 bytes between SSE registers or memory that may be unaligned.",
        ["movss"] = "Copies one 32-bit float.",
        ["movsd"] = "Copies one 64-bit double (for SSE registers) or moves strings (with a rep prefix).",
        ["xorps"] = "Bitwise XOR on SSE registers. xorps xmm0, xmm0 sets the register to zero.",
        ["cvtsi2sd"] = "Converts a whole number to a double.",
        ["db"] = "These bytes don't decode as a valid instruction here. They're probably data or padding inside a code section.",
    };

    private static readonly Dictionary<string, string> Registers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["rax"] = "rax/eax: holds a function's return value. Also a general scratch register.",
        ["rcx"] = "rcx/ecx: the first argument in the Windows x64 calling convention.",
        ["rdx"] = "rdx/edx: the second argument on Windows x64.",
        ["r8"] = "r8: the third argument on Windows x64.",
        ["r9"] = "r9: the fourth argument on Windows x64. More arguments go on the stack.",
        ["rsp"] = "rsp/esp: the stack pointer, the top of the stack.",
        ["rbp"] = "rbp/ebp: often a frame pointer for the current function, or a general register.",
        ["rip"] = "rip: the instruction pointer. [rip+X] means an address relative to the next instruction, which is how x64 code reaches global data.",
    };

    public static string Explain(ListingRow row)
    {
        if (row.Kind == RowKind.Label)
            return row.Text.EndsWith(" proc") ? "This is the start of a function. CODE XREF shows where it's called from. Double-click a reference in the References panel to go there."
                : "This label marks a place other code jumps to or reads. The name was generated from its address. Rename it to remember what it is.";
        if (row.Kind == RowKind.Data)
            return row.Text.Contains(" db \"") || row.Text.Contains(" du \"")
                ? "This is a text string stored in the file. db marks single-byte (ASCII) text and du marks two-byte (UTF-16) text."
                : row.Text.TrimStart().StartsWith("dq") || row.Text.TrimStart().StartsWith("dd")
                    ? "This slot is filled with a function's address when Windows loads the program. Calls through it run the imported function."
                    : "Raw data bytes. db means define byte. The comment shows the same bytes as readable text where possible.";
        var text = Mnemonics.TryGetValue(row.Mnemonic, out var meaning) ? meaning
            : row.Mnemonic.StartsWith('j') ? "A conditional jump. It's taken only if the flags set by the previous cmp or test match its condition."
            : row.Mnemonic.StartsWith("cmov") ? "A conditional move. It copies only when its condition matches the flags."
            : $"{row.Mnemonic}: no plain-language note yet. Look it up in an x86 instruction reference.";
        var registers = Registers.Where(pair => ContainsRegister(row.Text, pair.Key)).Select(pair => pair.Value).Take(3).ToArray();
        if (registers.Length > 0) text += "\n\n" + string.Join("\n", registers);
        if (row.Target is ulong target) text += $"\n\nThis instruction refers to 0x{target:X}. Double-click the row to follow it.";
        return text;
    }

    private static bool ContainsRegister(string text, string register)
    {
        var index = text.IndexOf(register, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            var short32 = register.StartsWith('r') && register.Length == 3 && register != "rip" ? "e" + register[1..] : null;
            index = short32 is null ? -1 : text.IndexOf(short32, StringComparison.OrdinalIgnoreCase);
            register = short32 ?? register;
        }
        if (index < 0) return false;
        var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
        var after = index + register.Length >= text.Length || !char.IsLetterOrDigit(text[index + register.Length]);
        return before && after;
    }

    public static (string Title, string Body) Help(string topic) => topic switch
    {
        "Open" => ("Opening a file", "Open reads a Windows .exe or .dll from disk. Nothing runs and nothing is attached. The file is only read. Load demo opens a tiny built-in program made for learning."),
        "Goto" => ("Go to an address", "Type a full address such as 0x140001040, an offset from the image base such as 0x1040, or a name such as start or AddNumbers. Press Enter or Ctrl+G. Back and Forward retrace your steps, like a web browser.\n\nAn offset from the image base is the same idea as Module offset in the scanner."),
        "Listing" => ("Disassembly listing", "Each row is one machine instruction translated to assembly text.\n\nAddress is where the instruction sits when the program is loaded. Bytes are the raw machine code. Instruction is the readable form: the mnemonic, then its operands, with the destination first.\n\nDouble-click a row with a target to follow a call or jump. Press N to rename and ; to comment. Hover a row for a short explanation."),
        "Functions" => ("Functions", "The analyzer finds functions by starting at the entry point, the exports, and the x64 unwind table, then following every call it can decode.\n\nsub_ names are generated from the address. Called by counts the calls that were found. Double-click to open a function."),
        "Imports" => ("Imports", "Imports are functions the program uses from other DLLs, such as kernel32.dll. Windows fills in their addresses at load time. A program's imports hint at what it does, for example file, network, or window functions."),
        "Exports" => ("Exports", "Exports are functions this file offers to other programs by name. DLLs usually have many. Most .exe files have none."),
        "Strings" => ("Strings", "Readable text found in the file. Refs counts the instructions that load the string's address. Strings with references are a quick way to find the code that uses them: open one, then double-click a reference."),
        "Sections" => ("Sections (memory map)", "A program is split into sections. .text usually holds code (X = executable), .rdata holds read-only data such as strings, and .data holds writable globals.\n\nThis is like x64dbg's Memory Map, but it comes from the file on disk rather than a running process."),
        "Xrefs" => ("References (xrefs)", "References to here lists the code that calls, jumps to, or reads the selected address. References from here lists what the selected instruction points at.\n\nThis answers “who uses this?” Double-click a row to go there."),
        "Notes" => ("Names and comments", "Rename gives an address a meaningful name that appears everywhere it's used. Comments appear at the end of the row.\n\nSave notes writes them to a JSON file tied to this file's SHA-256 fingerprint, so they only load on the same file."),
        "Explain" => ("Explanations", "This panel describes the selected row in plain language: what the instruction does and what the registers usually mean on Windows x64. It's a learning aid, not a full reference."),
        "AI" => ("AI assistant", "Pick a question and select Ask AI, or right-click any row or function. The answer appears in the Explanation panel.\n\n" +
            "Suggest a name gives you an Apply name button. Add as comment saves the answer's first line next to the function.\n\n" +
            "Setup is shared with the main window: choose Ollama (runs on this PC) or an OpenAI or Anthropic API key once, and both windows use it. " +
            "Cloud providers receive the selected function's disassembly, its strings, and import names. The key is kept for this session only.\n\n" +
            "No key? Copy brief puts the exact prompt on the clipboard for any AI chat. AI can be wrong, so check its claims against the listing."),
        "Command" => ("Command bar", DisasmCommand.HelpText),
        "Dumps" => ("Dump views", "Five independent hex views, like x64dbg's Dump 1–5. Point each at any address with the box above, or tick Follow selection to keep one tracking the row you click in the listing.\n\nUse them to watch several places at once, for example a function and the data it reads."),
        "Search" => ("Search", "Find a byte pattern, ASCII or UTF-16 text, or a number, across every section of the file.\n\nA byte pattern is hex with ?? for any byte, for example 48 8B ?? ?? for a mov with any register. Double-click a result to go there. Up to 5,000 matches are listed."),
        "Symbols" => ("Symbols", "A searchable list of every named location: your names, the functions found, imports, exports, and addresses you've commented. Double-click to jump. It updates as you rename things."),
        "Log" => ("Log", "A running history of what you did here: files opened, searches, renames, and AI answers, each with the time. Double-click a line that names an address to jump back to it."),
        "FileNotes" => ("Notes", "A free-text scratchpad for this file, for whatever you're working out. It's saved automatically in this file's database with your names, comments, and bookmarks, and only loads back on the same file."),
        "Database" => ("Database", "Like a debugger's database, this keeps everything you add to a file: names, comments, bookmarks, and notes. It's saved automatically a moment after each change and when you close the window, and loads by itself the next time you open the same file (matched by its SHA-256 fingerprint, so a changed file starts fresh).\n\n• Save database saves right now (Ctrl+S).\n• Reload database throws away unsaved changes and loads the last save.\n• Restore backup database goes back to the save before the last one. Restoring again undoes the restore.\n• Clear database removes everything you added. The old copy stays as the backup.\n• Import and Export use a JSON file you choose, to share notes or keep a copy.\n\nOnly your notes are stored, in your user folder. The program file is never copied or changed."),
        "Bookmarks" => ("Bookmarks", "Mark places you want to come back to. Select a row in the listing and press Ctrl+D (or right-click › Toggle bookmark, or type bm). Press Ctrl+D again to remove it.\n\nThe Bookmarks tab lists them with their name and comment. Double-click one to go there; select one and press Delete to remove it. Bookmarks are saved in the database with your names and comments."),
        "Calc" => ("Calculator", "Type ? followed by a sum in the command bar, for example ? start + 0x20, ? 0x140001040 - 0x140001000, or ? 1Ah * 4.\n\nNumbers are decimal unless you write 0x1A or 1Ah. You can use names and addresses, + - * / %, << >>, & | ^, ~, and brackets. Math wraps at 64 bits like a CPU register.\n\nThe answer shows hex, decimal, signed, any readable text, and where that address is in the file: its offset from the image base (RVA), its section, and its file offset."),
"Graph" => ("Graph view", "The selected function drawn as boxes and arrows, like IDA's graph view. Each box is a basic block: instructions that always run together, top to bottom.\n\nArrows show where control goes next:\n• Green: the jump is taken (its condition is true).\n• Red: the condition is false, so execution falls through.\n• Blue: always goes there.\n• Dashed arrows going back up are loops.\n\nPress Space to switch between the listing and the graph at the same address. Click a box to select it, double-click to open it in the listing, drag the background to move around, and Ctrl+mouse wheel to zoom."),
        "FileOverview" => ("File overview", "A plain-language summary of the file's headers: what kind of program it is, when it says it was built, which protections it opts into, how its sections look, and its fingerprints.\n\nAt a glance points out anything unusual, such as signs of packing, an overlay, or a .NET program. Hover any row for an explanation. Export report saves all of it, plus your notes, as a Markdown or HTML file."),
        "Security" => ("Security features", "Protections a program opts into when it's built. Windows enforces them when it runs.\n\nASLR loads the program at a random address. DEP stops data from running as code. Control Flow Guard checks indirect calls. An embedded signature shows who published the file (this app shows that one exists but doesn't verify it; Windows' own files are usually signed through a separate catalog, which doesn't appear here).\n\nModern compilers turn most of these on by default, so missing ones point to an older or unusually built file."),
        "Hashes" => ("Fingerprints", "A hash is a short fingerprint computed from the file's bytes. Change one byte and the hash changes completely, so matching hashes mean identical files.\n\nUse SHA-256 to look the file up on a malware database or compare it with a publisher's download page. imphash fingerprints only the import table, so different builds of the same program often share it. Select Copy to put a hash on the clipboard."),
        "Entropy" => ("Section entropy", "Entropy measures how random a section's bytes look, from 0 (every byte the same) to 8 (completely random).\n\nCode is usually 5–6.5 and text or tables are lower. Above about 7.2 the data is almost certainly compressed or encrypted. That's normal for images and installers, but in a program's code it usually means the file is packed, so the real code only appears in memory when it runs."),
        "ImportHints" => ("What the imports suggest", "Imports name the Windows functions a program calls, so they hint at what it can do: use the network, start programs, read other programs' memory, and so on.\n\nThese are hints, not verdicts. Ordinary programs use many of these functions for good reasons, and a program can also look functions up while it runs so they never appear here."),
        "Report" => ("Export report", "Saves everything this window knows about the file to a single document: the overview, fingerprints, security features, sections, imports, exports, the most-called and largest functions, the most-used strings, and your names, comments, and notes.\n\nChoose Markdown (.md) to paste into notes or a chat, or a web page (.html) to open in a browser and print. The report only describes the file; it never includes the file itself."),
        "Hex" => ("Inspect bytes", "Opens the selected address in the Snapshot Inspector. There you can see the raw hex and decode values at that spot. The Inspector shows the section that contains the address."),
        _ => ("Disassembly", "This window reads a program file and shows its machine code as assembly, with functions, imports, strings, and references.\n\nThe center has three views: Listing (the code as text), Graph (the current function as boxes and arrows; press Space to switch), and Overview (what kind of file it is, its protections, sections, and fingerprints). Export report saves it all to a document.\n\nIt works on files only. It doesn't run, attach to, or change any program. Select Tutorial for a guided tour using the built-in demo.")
    };

    public static IReadOnlyList<TutorialStep> Tutorial { get; } =
    [
        new("1 · Open the demo", "Select Load demo. It opens a tiny program built into this app, so you can practise on a file you know is harmless.\n\nThe header shows x64, the image base, and the entry point, which is where Windows starts running the program.", "Open"),
        new("2 · Read the first function", "The listing jumped to start, the entry point. Read down:\n\nsub rsp, 28h reserves stack space.\ncall AddNumbers runs another function.\nlea rcx, [str_…] loads the address of a string into rcx, the first argument.\ncall [kernel32.dll!ExitProcess] calls Windows to end the program.\n\nClick any row and read the Explanation panel.", "Listing"),
        new("3 · Follow a call", "Double-click the row call AddNumbers. The listing moves to that function.\n\nmov eax, ecx and add eax, edx add the first two arguments together. The result is in eax, the return value. Select Back to return.", "Listing"),
        new("4 · See who calls a function", "Open the Functions tab and double-click sub_140001040. The sub_ name means nobody has named it yet. Its References panel shows a call from start. That's how you answer “where is this used?”\n\nInside, cmp ecx, 64h compares the argument with 100, and jne jumps to loc_… when they differ.", "Functions"),
        new("5 · Find code from a string", "Open the Strings tab and double-click “Hello from the demo program”. The References panel lists the lea instruction in start that loads it. Double-click that reference to jump to the code.", "Strings"),
        new("6 · Name what you learn", "Select the sub_140001040 proc row. Type IsHundred in the Name box and select Rename, or press N. Every call now shows the new name.\n\nAdd a comment the same way. Save notes keeps your names for this exact file.", "Notes"),
        new("7 · Check imports and sections", "The Imports tab lists kernel32.dll!ExitProcess. The Sections tab shows .text as R-X (code) and .rdata as R-- (read-only data).", "Sections"),
        new("8 · See the flow as a graph", "Open sub_140001040 from the Functions tab, then press Space (or open the Graph tab). The function becomes three boxes.\n\nThe top box ends with jne. The green arrow is where it goes when the value isn't 100; the red arrow is where it falls through when it is. Both lower boxes end in ret. Press Space again to return to the listing.", "Graph"),
        new("9 · Read the file overview", "Open the Overview tab. At a glance summarizes the file in plain words. This demo is so minimal that ASLR and DEP are off, which real programs rarely are.\n\nFingerprints lists the file's hashes with Copy buttons. Export report saves the overview, your names, and your notes as a Markdown or HTML document.", "FileOverview"),
        new("10 · Ask AI (optional)", "Right-click the start proc row and choose Explain this function with AI, or pick a question in the AI assistant panel and select Ask AI.\n\nNo model connected? Select Set up to choose one, or use Copy brief and paste it into any AI chat.\n\nYou're done. Open your own program the same way and start from start or from an interesting string.", "AI"),
    ];
}
