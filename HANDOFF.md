# Toys handoff

Read this first. It explains what the project is, how it's laid out, and how to build and test it.

## What it is
A Windows reverse-engineering and file-inspection multi-tool in C# / WPF, inspired by the static parts of Cheat Engine, x64dbg, and IDA.

Its scan and PE analysis operate on files on disk:
- Saved snapshot files, from 1 byte to 1 GB.
- Windows `.exe` and `.dll` files, up to 256 MB.

The Attach debug workflow reads a .msnap file exported by a cooperating development build. System Inspection can query standard Windows counters and driver metadata.

## Attaching to a running process

`Toys.Core/Live/` holds the live attacher:
| File | What's in it |
|---|---|
| `Native.cs` | The Windows calls: OpenProcess, ReadProcessMemory, WriteProcessMemory, VirtualProtectEx, VirtualQueryEx, EnumProcessModulesEx, GetModuleInformation, GetModuleBaseNameW. Uses `LibraryImport`, so the project needs `AllowUnsafeBlocks`. |
| `ProcessSession.cs` | The handle on a target: modules, regions, reading, writing. `ListProcesses` and `Find` pick the target. |
| `MemoryMap.cs` | Maps a position in the captured buffer back to the address it had in the process, and to the module that held it. |
| `ProcessWriter.cs` | Turns a typed value into the bytes to write, and writes them. |

`Toys.Sources/LiveProcessSource.cs` reads a target's memory as an `ISnapshotSource`, so the scanner cannot tell it apart from a saved file.

**A live capture holds several separate regions, not one flat run of bytes.** `Snapshot` therefore carries an optional `MemoryMap`, and every place that turns an offset into an address goes through `Snapshot.AddressAt` and `Snapshot.ModuleBaseAt` instead of adding to `Start`. `Snapshot.Map` is null for a saved file, so file captures behave exactly as before.

**The capture layout is decided once and reused.** A running process keeps growing, so a fresh choice each time would move every position and the comparison between two readings would mean nothing. `ProcessSession.PlanCapture` picks the regions once; `Capture(layout)` reads them again and fills any region that cannot be read this time with zeros, so the buffer keeps its size. `LiveProcessSource` holds the layout and only re-plans when `Replan()` is called.

**Region order in the plan:** modules first, then the heap, then mapped files. A process keeps more memory than the app will hold at once, and the low addresses alone would fill the buffer with memory of no interest while leaving the heap out. `CaptureResult` reports what was left out.

**Reads are done in 64 KiB chunks.** A whole-region read fails outright when one page inside it cannot be read, which loses the whole region. Chunking keeps the rest.

Windows notes that cost time to find:
- `GetModuleBaseNameW` is exported by **psapi.dll**, not kernel32.dll. kernel32 only has the `K32GetModuleBaseNameW` alias.
- `LibraryImport` uses the entry point name exactly as written when the parameter is a byte array, so the `W` suffix has to be spelled out.
- `ReadProcessMemory` fills the caller's buffer, so the buffer must be passed as a pointer. Passing `buffer.AsSpan(offset).ToArray()` hands the call a copy and the bytes land in the copy and are thrown away.

## Projects
| Project | What's in it |
|---|---|
| `Scanner.Core` | All the logic, with no UI. Scanning (`ScanSession.cs`, `ScanLayout`, `ScanFormula`), saved addresses, capture tools (`CaptureTools.cs`), AI prompt building (`ScanAdvice.cs`, `ScriptWriter`), the live attacher (`Live/`), and the static disassembler in `Disassembly/`: `PeImage`, `CodeAnalysis`, `FunctionGraph`, `PeOverview`, `ExpressionCalculator`, `NotesDatabase`, and `DisasmCommand`. |
| `Scanner.Sources` | Snapshot loaders: `RawFileSource`, `LiveProcessSource`, and the `DemoSource` demo data. |
| `Scanner.App` | The WPF app. Windows: `MainWindow` (the scanner), `CaptureToolsWindow`, `DisassemblerWindow`, `InspectorWindow`, `AddonWindow`, `ProcessPickerWindow`, `WriteValueWindow`, and `SettingsWindow`. `AiConnection` handles Ollama, OpenAI, and Anthropic. `HelpBubble` shows the pop-up help for the **?** buttons. |
| `Scanner.Cli` | A command-line scanner. `--help` exits 1 on purpose. `--attach <pid\|name>`, `--recapture`, and `--write <address>=<value>` work on a running process. |
| `Scanner.Tests` | MSTest suite. |

## Build, test, publish
Every command needs `-p:ScannerFramework=net10.0`, because only the .NET 10 SDK is installed.

```
dotnet build Toys.sln -c Release -p:ScannerFramework=net10.0
dotnet test Scanner.Tests/Scanner.Tests.csproj -c Release -p:ScannerFramework=net10.0 --no-build
dotnet publish Scanner.App/Scanner.App.csproj -c Release -r win-x64 --self-contained -p:ScannerFramework=net10.0 -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/app
```

Publish `Scanner.Cli` the same way, with `-o publish/cli`.

## Feature history
**v8: Cheat Engine–style static features**
- Value types: Text, UTF-16, Byte array (with `??` wildcards), and All.
- Comparisons: Hex input, Not, Formula, offset range, last digits, and compare-to-first.
- Saved table: groups, colors, Watch ▲/▼, and notes.
- Settings window and hotkeys F5/F6/F7/F8.
- Scan assistant with "Ask your own question".

**v9: capture tools and AI scripts**
- Capture tools window: hex view, change heatmap, value timeline, and structure view.
- Add-ons window: an AI script writer, and an option to run the script again after each scan.

**v9 fixes**
- Ask uses the chosen model in Simple mode too.
- Local AI calls time out after 5 minutes.
- AI errors stay visible.
- **?** buttons open pop-up bubbles.
- The question box is always shown.
- The main window scrolls instead of squashing the Scan assistant.

**v10**
- Snapshot limit raised from 16 MB to 1 GB (`Snapshot.MaxBytes`).
- Big captures keep fewer undo steps (`ScanSession.HistoryFor`).
- The value timeline holds at most 4 GB of captures.
- Disassembly window gains:
  - **Database**: auto-saves names, comments, bookmarks, and notes per file SHA-256 to `%LOCALAPPDATA%\Toys\Databases`. Each save keeps the previous copy as a backup, and the menu has save, reload, restore, clear, import, and export. Notes JSON is now v3; v1 and v2 still load.
  - **Bookmarks**: Ctrl+D, a Bookmarks tab, and the `bm` command.
  - **Calculator**: `? expr` in the command bar. It does 64-bit math with names, `base`, and `here`, and shows the value's RVA, section, and file offset.

## Privacy rules in the code
- API keys stay in memory only and are never written to disk.
- AI prompts send scan totals and the user's question, never snapshot bytes, values, addresses, or file names.
- The AI system prompts decline cheating in online games, anti-cheat or DRM bypass, and malware.
- The live attacher reads and writes only the target process. Nothing is written to any file in the target's folder, and no code is injected into the target.
- The CLI's `--write` needs the same rights as an elevated session, and refuses to open a process it cannot open.

## Not verified
The newest windows were checked with off-screen WPF tests, not clicked through on screen.

## System Inspection telemetry
The Kernel telemetry tab uses ISystemTelemetryProvider from Scanner.Core/SystemTelemetry.cs.
Register additional provider instances in the InitializeTelemetry call in SystemInspectionWindow.xaml.cs.
Keep each provider ID and its metric IDs and units stable so comparisons remain valid when labels change.
WindowsKernelTelemetry.cs supplies Windows system-wide counters. The JSON report uses schema version 1 and includes the current sample and optional baseline.

## Attach to an opt-in debug feed
Run `Toys.Cli.exe --debug-feed-demo`. Open the printed .msnap file with **Attach debug**. Run a First Scan for Int32 value 100. Press Enter in the demo, click **Capture again**, and run Next Scan. **Detach** keeps the last capture available.

For a .NET debug build, instantiate `DebugSnapshotFeed` once with a diagnostics directory and call `PublishAsync` with an immutable buffer of fields the game chooses to expose. Keep the binary layout stable during a session. Publish updates serially.

Other engines may write the same format. Write a temporary file and atomically replace the feed. Its little-endian header is 8 magic bytes (MSNAP01 followed by NUL), 16 bytes for a session GUID in .NET byte order, a signed 32-bit payload length, and a signed 32-bit publisher PID for display. Append exactly the stated number of bytes, from 1 byte to 16 MiB. A new session or size requires reattaching.
