# Toys

A Windows desktop app and command-line tool for saved raw binary snapshots.

## Simple and Advanced

**Simple** starts with open/demo, scan type, comparison, results, and Smart Scan. **Advanced** reveals byte order, alignment, address fields, jump-to-page controls, add-ons, AI providers, and **Inspect bytes**. Switching modes keeps the current scan and its settings.

Hover over controls for short explanations. Select a **?** for a lesson in the assistant panel. Choose **Explain results**, **Suggest a next filter**, **Teach the selected control**, or **Troubleshoot a scan** for built-in coaching. The same choices work with **Copy brief** or an AI model you connect in Advanced.

## Snapshot Inspector

In Advanced, select **Inspect bytes**. If a result row is selected, the inspector opens at that offset. Enter a file offset or mapped address in decimal or hexadecimal and select **Go**. **Ctrl+G** focuses the position input.

The grid shows hexadecimal and ASCII for the saved bytes. Amber rows contain changed bytes when a previous capture is available. **Values at cursor** interprets bytes at the exact cursor as different numeric types. Its byte-order selector applies to the inspector.

Name a position and add an optional note with **Save mark**. Double-click a bookmark to jump to it. **Save file** writes the labels and offsets as JSON for the same capture, and **Load file** verifies its snapshot fingerprint before importing.

## Run the Windows build

Extract the Windows x64 archive and open `Toys.exe`. Both executables in the archive are self-contained.

Select **Load demo → First Scan → Advance demo → Next Scan**. The first capture contains three Int32 values of 100. The second capture leaves one decreased match at file offset `0x40` and module offset `0x1040`. Its value changes from 100 to 75.

Select **Quick start** to open the walkthrough beside your results. The **?** buttons explain individual controls. **Undo scan** steps back through earlier result sets, up to eight scans, while keeping the open capture ready to compare again. Try it in the demo and switch the next comparison to **Increased**.

## Smart Scan

Use **Smart Scan → Run demo** to watch an entire three-capture scan run. It checks for 100 in the first capture, a decrease in the second, and 62 in the third. The candidate counts go from 3 to 2 to 1. Select **Open results** to see file offset `0x40`, module offset `0x1040`, and the final value of 62.

For your own raw exports, choose **Add captures** and arrange 2 to 32 captures from oldest to newest. Multi-selected filenames enter the list alphabetically. Adjust their order with **Move up** and **Move down**. Use a known value, a range, or **Unknown** in the first row. In later rows, enter known values or **Changed**, **Unchanged**, **Increased**, or **Decreased**. Rows also accept `>10`, `<10`, `between 10 and 20` (or `10..20`), `increased by 5`, and `decreased by 5`. Choose the type, byte order, and alignment before selecting **Run plan**. Only use captures with the same size and byte layout. Each row compares against the preceding capture and keeps candidates that passed every earlier row.

Opening Smart Scan results puts the last capture and its candidate set in the main scanner. You can page or export the results, undo the final comparison, or compare another capture to confirm an offset. The scan engine runs the plan. The optional AI explanation receives aggregate counts, including how many candidates remained after each step.

## Scan your files

1. Open a raw binary snapshot between 1 byte and 1 GB. Files over 64 MB keep fewer undo steps to save memory.
2. Choose the value type and byte order. Uncheck the alignment option to inspect every byte offset.
3. Run **First Scan** with **Exact value**, **Bigger than…**, **Smaller than…**, or **Between…** (two boxes, both ends included). Choose **Unknown initial value** to start with every valid offset.
4. Open a second capture with the same byte length and layout. Run **Next Scan** with any of the above, or **Changed**, **Unchanged**, **Increased**, **Decreased**, **Increased by…**, or **Decreased by…** (the exact amount, such as "lost 25 health"). Subsequent comparisons use the most recent successful scan as the baseline.

The line under **Comparison** says what the selected comparison keeps. The results area has three tabs:

- **Results** pages through the matches. Double-click a row, or right-click it, to add it to your saved addresses, inspect its bytes, write a value into an attached process, or copy its offset or address.
- **Saved addresses** keeps offsets you want to watch. Give each one a description (you can edit it in the table). **Value now** reads the open capture, so it updates as you open each snapshot. **Save list** and **Load list** store the list as JSON. Saved addresses only read the capture; only **Write value…** changes a live process.
- **History** lists each scan step: the comparison, the capture, and how many matches it left. Select a step and choose **Go back to this step** (or double-click it) to return to that point. Later steps are removed.

## Attach to a running process

**Attach process** opens a running program and reads its memory, so the scanner works on a live target as well as on a saved file.

1. Click **Attach process** and pick a program from the list. Type part of its name to narrow the list. **Allow writing to the process memory** is off by default; turn it on to change values in the target.
2. The app reads the target's readable memory and shows it as a capture, with the real virtual address and the module offset for every match.
3. Run **First Scan** as usual, then click **Capture again** to read the process again, and **Next Scan** to compare the two readings.

A process owned by another user, or one running elevated, can only be opened by an administrator. Writing needs the same rights.

The parts of memory that are read are chosen the first time and reused after that, so two readings line up even though the process keeps growing. The program's own modules are read first, then the heap, then mapped files. When the target holds more memory than the app will hold at once, the status line says how much was left out.

**Write value…** on a result row or a saved address asks for the new value and puts it in the attached process, in that row's own type and byte order. If the page refuses the write, **Lift the page protection if the write is refused** changes the protection for the write and puts it back afterwards. Only the running process is changed; nothing is written to any file, and no code is injected into the target.

### Scan options and value types

- **Value types**: whole numbers (Int8 to Int64, signed or unsigned), Float32 and Float64, **Text** (one byte per letter), **Text (UTF-16)**, **Byte array** (hex such as `48 8B 05`, with `??` for any byte), and **All**, which scans several number types at once and shows the matching type in each row. Choose the types All searches in **Settings**.
- **Hex** reads typed whole numbers as hexadecimal. **Not** keeps the opposite of the comparison (Not Exact 0 keeps every non-zero value). **Case sensitive** appears for text.
- **Formula…** keeps values that make an expression true, such as `value % 10 == 0` or, in Next Scan, `value == previous * 2`. It supports `+ - * / %`, comparisons, `and`/`or`/`not`, and `abs`, `min`, `max`, `round`, `floor`, `ceil`, `sqrt`.
- **More scan options** (Advanced): limit the scan to a file-offset range, keep addresses ending in certain hex digits, or make Next Scan compare to the first scan's capture.
- **Export all** writes every match, not just the visible page, to CSV.

### Saved-address table

Add rows from results or with **Add address manually**. Each row can have a **group** (rows with the same group are listed together), a **color**, a **Show as** format (hex, signed, unsigned), and **Watch**, which marks ▲ or ▼ when the value changes between captures you open. **Table notes** are saved with the list. Saved addresses read the capture; only **Write value…** changes an attached process.

### Settings and hotkeys

**Settings** (top right) sets the starting value type, comparison, byte order, alignment, Hex, and case; what All searches; whether to start in Advanced; and whether to keep your saved-address list between sessions. Hotkeys default to **F5** First Scan, **F6** Next Scan, **F7** Undo, and **F8** Add to saved, and can be changed. Settings and the kept list are stored in `%LOCALAPPDATA%\Toys`. API keys are never saved.

Address = snapshot start address + file offset. Module offset = address − module base. If you leave the module base blank, the module-offset column stays blank. A live capture holds several separate regions, so each row shows the address that region's bytes really had, and the module offset comes from the module that holds it. The grid shows 500 matches per page. Use the page buttons or enter a page number to jump to it. Next Scan retains candidates across all pages. CSV exports the visible page; **Export all** (Advanced) exports every match.

## Capture tools

Click **Capture tools** (top right), or right-click a result and choose **Show in hex view** or **Structure view from here**. The window has five tabs, and all of them only read the open capture:

- **Hex view** shows the whole capture, 16 bytes per line. Amber lines changed since the previous capture; green lines hold a saved address, named on the right. **Ctrl+G** goes to a file offset or address. **Find** looks for text, UTF-16 text, or bytes such as `48 ?? 05`; **F3** finds the next match.
- **Change heatmap** compares the open capture with the previous one (or any capture file). The strip is the whole file from left to right; brighter means more bytes changed. Click it, or double-click a changed region, to jump there in the hex view.
- **Value timeline** reads every saved address in a list of captures (oldest first), shows a table and a chart for the selected row, and exports CSV.
- **Structure view** reads the bytes at an offset as fields. **Guess fields** suggests text, whole numbers, decimals, and 8-byte values that point back into the capture. Rename and retype fields, **Save layout** to reuse it at any offset, and **Add to saved addresses** to follow a field.
- **Pointer paths** finds chains of pointers inside the capture that reach a target address, the way Cheat Engine's pointer scanner works. Set a **target address** (or **Use hex view line**), pick a pointer size, max offset, depth, and alignment, and optionally limit the **static** base region. Results list shortest, smallest-offset chains first as `[[base]+off]+off = target`. Double-click a row to jump to its base; right-click to copy the expression.

## Scan assistant

**Summary** explains the actual match count, how widely the matches are spread, and a reasonable next step. It works without any model. **Ask AI** can request another explanation from the provider and model that you select.

- **Ollama on this PC** connects to `127.0.0.1:11434`. Start [Ollama](https://ollama.com/download/windows), install a model of your choice, and click **Find models**. Installed choices appear by size. For a local-only Ollama setup, see the [Ollama FAQ](https://docs.ollama.com/faq).
- **OpenAI API** and **Anthropic API** let users bring their own provider API key. Choose a provider, enter an API key, click **Find models**, and choose a text model returned by that account. After a scan, click **Ask AI**. The key is held in the app for the current session and cleared when switching providers. The app sends requests directly to the selected provider. Chat subscriptions and API billing are managed separately. See [OpenAI billing](https://help.openai.com/en/articles/9039756-managing-billing-for-chatgpt-and-the-api-platform) and [Anthropic billing](https://support.claude.com/en/articles/9876003).
- **Copy brief** copies a short prompt and the scan totals to your clipboard. Paste it into the chat app you already use, with your existing subscription if you have one. This button makes no provider request.

An explanation request contains the selected scan type, comparison, and aggregate counts. Snapshot bytes, row values, filenames, and addresses stay out of the request. The app displays the response as text. Cloud requests can incur charges through the selected API account.

To prefill addresses, place a JSON file beside a snapshot and add `.json` to the entire snapshot filename. For example, use `capture.bin.json` for `capture.bin`:

```json
{"start":"0x140001000","moduleBase":"0x140000000"}
```

Both fields are optional. Address values are strings in decimal or hexadecimal so 64-bit addresses retain precision when scripts exchange metadata.

## Disassembly

In **Advanced**, select **Disassembly** to read a Windows `.exe` or `.dll` from disk and browse its machine code as assembly. It's static only: nothing is run, attached to, or changed.

- **Listing** shows addresses, bytes, Intel-syntax instructions, labels, and comments. Double-click a call or jump to follow it. Back and Forward retrace your steps.
- **Functions, Imports, Exports, Strings, Sections** tabs list what the analyzer found. Sections is the file's memory map. Right-click a string for **Go to where it's used (code)** to jump straight to the instruction that loads it.
- **References** shows who calls, jumps to, or reads an address, and what the selected instruction points at. It updates as you select any function, import, export, string, or symbol — not just rows in the listing — so you can see what references a name without opening it first. Press **X** in the listing to focus it.
- **Name and comment** renames addresses and adds comments.
- **Database** works like a debugger's database: your names, comments, bookmarks, and notes are saved automatically a moment after each change (and on close) to `%LOCALAPPDATA%\Toys\Databases`, one file per program matched by its SHA-256, and load by themselves the next time you open the same file. The **Database ▾** menu has Save (Ctrl+S), Reload, Restore backup (each save keeps the previous copy; restoring twice undoes it), Clear, Import, Export, and Open database folder. Only your notes are stored; the program file is never copied or changed.
- **Bookmarks**: select a row and press **Ctrl+D** (or right-click › Toggle bookmark, or `bm`) to mark it. The **Bookmarks** tab lists them; double-click to go there, Delete to remove.
- **Calculator**: type `? <sum>` in the command bar, such as `? start + 0x20`, `? 0x140001040 - base`, or `? 1Ah * 4`. Numbers are decimal unless written `0x1A` or `1Ah`; names, `base`, and `here` work in sums, with `+ - * / % << >> & | ^ ~` and brackets. The answer shows hex, decimal, signed, readable text, and where the address is in the file (RVA, section, file offset). Right-click › Calculate with this address starts one for you.
- **Inspect bytes** opens the selected address in the Snapshot Inspector.
- **Command bar** (bottom) runs quick commands: `g <addr|name>`, `graph [addr|name]`, `overview`, `report`, `find "text"`, `find 48 8B ?? ??`, `findint 100`, `x <addr>`, `rename`, `comment`, `names`, `dump`, `ai <question>`, `? <sum>`, `bm`, `bookmarks`, `db save|reload|restore|clear|import|export`, `help`. Up/Down recall history; Tab completes a name.
- **Dumps** are five independent hex views; each can follow the selected row or stay pinned to an address.
- **Search** finds a byte pattern (with `??` wildcards), ASCII or UTF-16 text, or a number across the file.
- **Symbols** lists every named location to filter and jump to. **Log** records what you did. **Notes** is a free-text scratchpad saved in the database.
- **Graph** (the tab beside Listing, or press **Space**) draws the current function as boxes and arrows, like IDA's graph view. Each box is a run of instructions that always execute together. Green arrows are taken when a condition is true, red when it's false, blue always; dashed arrows loop back. Click a box for an explanation of where it goes and what reaches it. Double-click or **Space** opens it in the listing. Drag to move, Ctrl+wheel or **−/+/Fit** to zoom. Right-click a box for AI and copy actions.
- **Overview** summarizes the file at a glance: what kind of program it is, when it was built, its PDB name, header checksum, overlay and TLS callbacks; which **security features** (ASLR, DEP, Control Flow Guard, CET, embedded signature) it opts into; **fingerprints** (SHA-256, SHA-1, MD5, and imphash, each with a **Copy** button for looking the file up in malware databases); each **section's** permissions and entropy (above 7.2 out of 8 usually means packed or encrypted data); what the imports suggest it **may** do; and the data directories. Hover any row for what it means. Double-click a section to open it in the listing.
- **Export report…** (toolbar or Overview) saves a Markdown or HTML report: summary, file facts, fingerprints, protections, sections, imports, exports, notable functions and strings, and your names, comments, and notes.
- Every control has a hover tip and a **?** button. **Tutorial** is a 10-step tour of a tiny built-in demo program, including the graph and overview.
- **AI assistant** explains a function or instruction, suggests a name (with an **Apply name** button), summarizes the file (using the Overview's findings), or answers your own question. It's also on the right-click menus. It uses the provider and model chosen in the main window's Scan assistant. Cloud providers receive the selected function's disassembly, strings, and import names. **Copy brief** copies the exact prompt for any AI chat.

Go to accepts a full address (`0x140001040`), an offset from the image base (`0x1040`, the same idea as Module offset), or a name (`start`).

## Command line

From the extracted folder in PowerShell:

```powershell
.\Toys.Cli.exe --demo
.\Toys.Cli.exe .\first.bin --type Int32 --value 100 --next .\second.bin --compare Decreased --csv .\decreased.csv
.\Toys.Cli.exe .\first.bin --type Int32 --value 100 --next .\second.bin --compare DecreasedBy --next-value 25
.\Toys.Cli.exe --attach 1234 --type Int32 --value 100
.\Toys.Cli.exe --attach game --type Int32 --value 100 --recapture --compare Decreased
.\Toys.Cli.exe --attach game --type Int32 --write 0x140001040=100
.\Toys.Cli.exe --disasm demo --at start --count 40
.\Toys.Cli.exe --overview C:\Windows\System32\notepad.exe
.\Toys.Cli.exe --report demo --out .\demo-report.html
```

`--attach` takes a process number or a name and scans that process's memory. `--recapture` reads it again and compares the two readings. `--write <address>=<value>` puts a value at an address in the process, in the type given by `--type`.

`--disasm` reads a `.exe` or `.dll` (or the built-in `demo`) and prints JSON with its sections, counts, and a listing starting at `--at`. `--overview` prints the same facts, protections, section entropy, import hints, and hashes as the Overview tab. `--report` writes a Markdown (`.md`) or HTML (`.html`) report to a new file; it won't overwrite an existing one.

The CLI writes JSON to standard output and creates a new CSV if requested. Omit `--value` for an unknown initial value. `--next-value` gives the value for Exact, BiggerThan, and SmallerThan, a range like `10..20` for Between, or the amount for IncreasedBy and DecreasedBy. See `--help` for all options.

## Scripts and add-ons

1. Run a scan, then open **Add-ons → Load script or add-on**.
2. Pick a file from the included `Addons` folder, or load your own `.lua`, `.py`, `.ps1`, `.js`, or `.cjs` script. Install the corresponding runtime on Windows and put it on PATH. Windows PowerShell is also supported.
3. Select **Run add-on**. The app gives the script a temporary CSV with every match, including rows on later pages, as its first argument. It displays standard output and errors in the add-on window. Scripts run only when selected and started by you, under your Windows account. Use scripts you trust.

The data contract is UTF-8 CSV with five columns in this order: `File Offset,Address,Module Offset,Current,Previous`. Missing module offsets and previous values are empty fields. Treat values and addresses as text when integer precision matters. Use the CLI to write the same full CSV for scripts run outside the app:

```powershell
.\Toys.Cli.exe --demo --script-data .\scan-results.csv
lua .\Addons\scan-summary.lua .\scan-results.csv
.\Toys.Cli.exe --demo --addon .\Addons\scan-summary.scanner-addon.json
```

To package a reusable add-on, put a `.scanner-addon.json` file next to its script. For example:

```json
{"version":1,"name":"Match summary","description":"Summarize scan matches","script":"scan-summary.lua"}
```

Share the script and manifest together.

**Write a script with AI** (in the Add-ons window) writes a Python, Lua, PowerShell, or JavaScript add-on from a plain request, such as "list the 20 values that dropped the most". It uses the provider and model picked in the Scan assistant. Only your request and the scan totals are sent, never values, addresses, or file names. The script appears in an editor: read it, edit it if you like, then **Save and load** (saved in `%LOCALAPPDATA%\Toys\Scripts` by default) and **Run add-on**. Nothing runs until you choose Run.

The Add-ons window can stay open while you scan. Tick **Run again after each scan** to rerun the selected add-on whenever a scan finishes, so its output follows your results. Loading a manifest puts it in the current app session's add-on list. The manifest uses a sibling filename and can add a name and description. With `--addon`, the CLI includes exit code, standard output, and standard error in its JSON and returns code 3 if the script reports a failure.

## Build from source

Open `Toys.sln` in Visual Studio with the .NET desktop development workload, or build on Windows with the .NET 8 SDK:

```powershell
dotnet build Toys.sln -c Release
dotnet test Scanner.Tests\Scanner.Tests.csproj -c Release
dotnet publish Scanner.App\Scanner.App.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true
```

The downloadable Windows build uses .NET 10. To reproduce that target with the .NET 10 SDK, add `-p:ScannerFramework=net10.0` to the commands above. To publish the CLI, replace the app project path with `Scanner.Cli\Scanner.Cli.csproj`.

- `Scanner.Core` owns value decoding, comparisons, candidate tracking, and CSV formatting.
- `Scanner.Sources` reads raw snapshot files and provides demo captures.
- `Scanner.App` is the WPF desktop interface.
- `Scanner.Cli` runs the shared engine from scripts.
- `Scanner.Tests` checks numeric precision, address metadata, repeat scans, cancellation, and demo output.
