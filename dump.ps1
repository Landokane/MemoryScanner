# Dumps this project's text source into numbered .txt chunks plus tree.txt,
# for uploading to an AI whose uploader filters by extension.
# Run from the project root:  powershell -ExecutionPolicy Bypass -File dump.ps1
# Output goes to .\dump\ : attach tree.txt and every dump_*.txt.

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
if (-not $root) { $root = (Get-Location).Path }
$outDir = Join-Path $root 'dump'
$maxChunkBytes = 40KB           # small chunks: easy to upload one at a time, or paste by hand

# Folders and files that are noise, never uploaded.
$skipDirs  = @('bin','obj','.vs','.git','packages','TestResults','publish','dump','node_modules')
# Extensions we treat as readable text source.
$textExt   = @('.cs','.xaml','.csproj','.sln','.props','.targets','.json','.md','.txt',
               '.ps1','.psm1','.bat','.cmd','.cpp','.h','.hpp','.c','.cc','.rc','.def',
               '.config','.xml','.yml','.yaml','.editorconfig','.gitignore','.manifest','.resx',
               '.py','.lua','.js','.cjs','.mjs','.ts')
# Known binaries: listed in the tree so the reader knows they exist, but not dumped.
$binExt    = @('.sys','.ico','.lib','.dll','.exe','.pdb','.png','.jpg','.jpeg','.gif',
               '.bmp','.zip','.7z','.mp4','.obj','.res','.cache','.snk','.pfx')

if (Test-Path $outDir) { Remove-Item $outDir -Recurse -Force }
New-Item -ItemType Directory -Path $outDir | Out-Null

function Test-Skip($relPath) {
    foreach ($d in $skipDirs) {
        if ($relPath -like "$d\*" -or $relPath -like "*\$d\*") { return $true }
    }
    return $false
}

# ---- Build tree.txt (every file, with size; marks skipped and binary) ----
$all = Get-ChildItem $root -Recurse -File | Sort-Object FullName
$treeLines = @("Project tree for: $root", "Generated: $(Get-Date -Format s)", "")
$dumpFiles = @()
foreach ($f in $all) {
    $rel = $f.FullName.Substring($root.Length).TrimStart('\')
    if ($rel -like 'dump\*') { continue }
    if (Test-Skip $rel) { continue }   # bin/obj/.git/etc: pure noise, left out entirely
    $kb  = [math]::Round($f.Length / 1KB, 1)
    $ext = $f.Extension.ToLower()
    $tag = ''
    if ($binExt -contains $ext) { $tag = '[binary, not dumped]' }
    elseif ($textExt -notcontains $ext) { $tag = '[unknown ext, not dumped]' }
    else { $dumpFiles += $f }
    $treeLines += ('{0,8} KB  {1}  {2}' -f $kb, $rel, $tag).TrimEnd()
}
$treeLines | Set-Content (Join-Path $outDir 'tree.txt') -Encoding UTF8

# ---- Write the text files into size-bounded chunks ----
$chunk = 1
$sb = [System.Text.StringBuilder]::new()
function Flush {
    if ($sb.Length -eq 0) { return }
    $name = 'dump_{0:D2}.txt' -f $script:chunk
    $sb.ToString() | Set-Content (Join-Path $outDir $name) -Encoding UTF8
    $script:chunk++
    $sb.Clear() | Out-Null
}

foreach ($f in $dumpFiles) {
    $rel = $f.FullName.Substring($root.Length).TrimStart('\')
    $text = Get-Content $f.FullName -Raw -ErrorAction SilentlyContinue
    if ($null -eq $text) { $text = '' }
    $header = "`r`n===== FILE: $rel ($([math]::Round($f.Length/1KB,1)) KB) =====`r`n"
    $block  = $header + $text + "`r`n"
    $blockBytes = [System.Text.Encoding]::UTF8.GetByteCount($block)

    if ($sb.Length -gt 0 -and ([System.Text.Encoding]::UTF8.GetByteCount($sb.ToString()) + $blockBytes) -gt $maxChunkBytes) {
        Flush
    }
    if ($blockBytes -gt $maxChunkBytes) {
        # A single huge file: split its body across chunks.
        Flush
        $lines = $block -split "`n"
        foreach ($line in $lines) {
            if (([System.Text.Encoding]::UTF8.GetByteCount($sb.ToString()) + [System.Text.Encoding]::UTF8.GetByteCount($line) + 1) -gt $maxChunkBytes) { Flush }
            [void]$sb.AppendLine($line.TrimEnd("`r"))
        }
    } else {
        [void]$sb.Append($block)
    }
}
Flush

# ---- README that travels with the chunks (regenerated each run) ----
$readme = @'
README FOR UPLOAD — MemoryScanner
=================================

How to read these files
-----------------------
- tree.txt          : the full source file list with sizes (bin/obj/.git/publish left out).
- dump_01..NN.txt   : every source file concatenated as plain text. Each file starts with a
                      header line:  ===== FILE: <relative\path> (<size>) =====
Read tree.txt first, then the dump_*.txt chunks in order.

Stack
-----
- Language / runtime : C# on .NET 10 (SDK-style projects).
- UI                 : WPF (Windows desktop).
- Also ships         : a .NET console CLI.
- Tests              : MSTest.
- Build/test/publish all require:  -p:ScannerFramework=net10.0

Projects (see MemoryScanner.sln)
--------------------------------
- Scanner.Core     : all logic, no UI (scanning, capture tools, AI prompt building,
                     and the static PE disassembler under Disassembly/).
- Scanner.Sources  : snapshot file loaders + demo data.
- Scanner.App      : the WPF app (MainWindow, CaptureToolsWindow, DisassemblerWindow,
                     InspectorWindow, AddonWindow, SettingsWindow, AiConnection).
- Scanner.Cli      : command-line scanner.
- Scanner.Tests    : MSTest suite.
See HANDOFF.md (in the dump) for the fuller tour and version history.

Naming — important for a rename pass
------------------------------------
The product / assembly / namespace root is "MemoryScanner":
  - Assemblies and namespaces are MemoryScanner.* (e.g. MemoryScanner.Core, MemoryScanner.App).
  - The executable is MemoryScanner.exe; the CLI is MemoryScanner.Cli.exe.
  - The WPF main window's on-screen Title is the string "Toys", but that is only the window
    caption. It is NOT the exe name, the namespace root, or an identifier prefix.
There is no "toy1" here: no toy1 exe, no toy1 types, no t1_ prefix, no toy1.lock, no toy1svc
service. If you were given a toy1-style template, ignore it and treat "MemoryScanner" as the
root for any rename.

Scope (so suggestions stay in bounds)
-------------------------------------
This tool is static and file-only: it reads saved snapshot files and Windows .exe/.dll files
on disk. It does not attach to, read, or write a running process. There is intentionally no
live debugger, breakpoints, memory writing, value freezing, or game overlay. API keys stay in
memory only; AI prompts never send snapshot bytes, values, addresses, or file names.
'@
$readme | Set-Content (Join-Path $outDir 'README-for-upload.txt') -Encoding UTF8

$chunks = (Get-ChildItem $outDir -Filter 'dump_*.txt' | Measure-Object).Count
Write-Host "Dumped $($dumpFiles.Count) text files into $chunks chunk(s) in $outDir"
Write-Host "Attach README-for-upload.txt, tree.txt and all dump_*.txt"
