using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MemoryScanner.Core.Disassembly;

public sealed record OverviewFact(string Label, string Value, string Meaning);

public sealed record SecurityFlag(string Name, bool Enabled, string Meaning)
{
    public string State => Enabled ? "✓ On" : "✗ Off";
}

public sealed record SectionReport(string Name, ulong Address, uint VirtualSize, uint RawSize, string Permissions, double Entropy, string Note)
{
    public string AddressText => $"0x{Address:X}";
    public string VirtualSizeText => $"0x{VirtualSize:X}";
    public string RawSizeText => $"0x{RawSize:X}";
    public string EntropyText => RawSize == 0 ? "—" : Entropy.ToString("0.00", CultureInfo.InvariantCulture);
    /// <summary>A plain word for the entropy: how random the bytes look, from 0 (all the same) to 8 (random).</summary>
    public string Level => RawSize == 0 ? "empty" : Entropy >= PeOverview.HighEntropy ? "very high" : Entropy >= 6.0 ? "high" : Entropy >= 3.5 ? "normal" : "low";
}

public sealed record DirectoryReport(string Name, uint Rva, uint Size, string Meaning)
{
    public string AddressText => $"0x{Rva:X}";
    public string SizeText => $"0x{Size:X}";
}

public sealed record ImportHint(string Capability, string Evidence, string Meaning);

public sealed record HashRow(string Name, string Value, string Meaning);

public sealed record FileHashes(string Md5, string Sha1, string Sha256, string ImpHash)
{
    public IReadOnlyList<HashRow> Rows =>
    [
        new("SHA-256", Sha256, "The standard fingerprint of the whole file. Search it on a malware database or compare it with a publisher's published hash. Any change to the file changes it completely."),
        new("SHA-1", Sha1, "An older fingerprint of the whole file. Still used by some catalogs."),
        new("MD5", Md5, "The oldest common fingerprint. Fine for matching files, but it can be forged, so don't rely on it for trust."),
        new("imphash", ImpHash, "A fingerprint of the import table only. Different builds of the same program often share it, so it helps group related files. Empty when the file has no imports.")
    ];
}

/// <summary>
/// A plain-language summary of a PE file's headers: what kind of program it is, how it was built,
/// which protections it opts into, how its sections look, and fingerprints. Everything is read from
/// the file on disk.
/// </summary>
public sealed class PeOverview
{
    /// <summary>Sections above this entropy look compressed or encrypted.</summary>
    public const double HighEntropy = 7.2;

    private static readonly string[] DirectoryNames =
    [
        "Export table", "Import table", "Resources", "Exception (unwind) table", "Certificate (signature)",
        "Base relocations", "Debug info", "Architecture", "Global pointer", "Thread-local storage (TLS)",
        "Load configuration", "Bound imports", "Import address table", "Delay-load imports", ".NET runtime header", "Reserved"
    ];

    private static readonly string[] DirectoryMeanings =
    [
        "Functions this file offers to other programs. Usually present in DLLs.",
        "Functions this file uses from other DLLs.",
        "Icons, dialogs, version info, manifests, and other embedded data.",
        "Unwind data for x64 functions. This app uses it to find function starts.",
        "An embedded Authenticode digital signature. This app shows that it exists but doesn't verify it.",
        "Fix-ups that let Windows load the file at a different address (needed for ASLR).",
        "Pointers to debug information, such as the PDB file name used when it was built.",
        "Unused on x86 and x64.",
        "Unused on x86 and x64.",
        "Thread-local data. Can also list TLS callbacks, which run before the entry point.",
        "Extra loader settings, including Control Flow Guard and security cookie details.",
        "Pre-resolved import addresses (an old optimization).",
        "The table Windows fills with the real addresses of imported functions at load time.",
        "Imports that load only when first used.",
        "Present in .NET programs. Their real code is .NET bytecode rather than x86 machine code.",
        "Unused."
    ];

    private PeOverview() { }

    public string Name { get; private init; } = "";
    public IReadOnlyList<string> Highlights { get; private init; } = [];
    public IReadOnlyList<OverviewFact> Facts { get; private init; } = [];
    public IReadOnlyList<SecurityFlag> Security { get; private init; } = [];
    public IReadOnlyList<SectionReport> Sections { get; private init; } = [];
    public IReadOnlyList<DirectoryReport> Directories { get; private init; } = [];
    public IReadOnlyList<ImportHint> ImportHints { get; private init; } = [];
    public FileHashes Hashes { get; private init; } = new("", "", "", "");
    public DateTime? BuildTime { get; private init; }
    public string? PdbPath { get; private init; }
    public bool IsDotNet { get; private init; }
    public bool IsSigned { get; private init; }
    public long OverlaySize { get; private init; }
    public double FileEntropy { get; private init; }
    public int TlsCallbacks { get; private init; }

    public static Task<PeOverview> BuildAsync(PeImage image, CancellationToken cancellation = default) =>
        Task.Run(() => Build(image, cancellation), cancellation);

    public static PeOverview Build(PeImage image, CancellationToken cancellation = default)
    {
        var bytes = image.Raw;
        var span = bytes.AsSpan();
        var pe = BinaryPrimitives.ReadInt32LittleEndian(span[0x3C..]);
        var coff = pe + 4;
        var sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 2)..]);
        var stamp = BinaryPrimitives.ReadUInt32LittleEndian(span[(coff + 4)..]);
        var optionalSize = BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 16)..]);
        var characteristics = BinaryPrimitives.ReadUInt16LittleEndian(span[(coff + 18)..]);
        var optional = coff + 20;
        var o = span[optional..];
        var linker = $"{o[2]}.{o[3]:00}";
        var sectionAlignment = BinaryPrimitives.ReadUInt32LittleEndian(o[32..]);
        var fileAlignment = BinaryPrimitives.ReadUInt32LittleEndian(o[36..]);
        var osVersion = $"{BinaryPrimitives.ReadUInt16LittleEndian(o[40..])}.{BinaryPrimitives.ReadUInt16LittleEndian(o[42..])}";
        var subsystemVersion = $"{BinaryPrimitives.ReadUInt16LittleEndian(o[48..])}.{BinaryPrimitives.ReadUInt16LittleEndian(o[50..])}";
        var headerSum = BinaryPrimitives.ReadUInt32LittleEndian(o[64..]);
        var subsystem = BinaryPrimitives.ReadUInt16LittleEndian(o[68..]);
        var dll = BinaryPrimitives.ReadUInt16LittleEndian(o[70..]);
        var directoryStart = optional + (image.Is64Bit ? 112 : 96);
        var directoryCount = (int)Math.Min(16, BinaryPrimitives.ReadUInt32LittleEndian(o[(image.Is64Bit ? 108 : 92)..]));
        var directories = new (uint Rva, uint Size)[16];
        for (var index = 0; index < directoryCount && directoryStart + index * 8 + 8 <= optional + optionalSize; index++)
            directories[index] = (BinaryPrimitives.ReadUInt32LittleEndian(span[(directoryStart + index * 8)..]),
                BinaryPrimitives.ReadUInt32LittleEndian(span[(directoryStart + index * 8 + 4)..]));

        cancellation.ThrowIfCancellationRequested();
        var (pdb, reproducible, cetCompatible) = ReadDebug(image, directories[6]);
        var tls = CountTlsCallbacks(image, directories[9]);
        var isDotNet = directories[14].Rva != 0 && directories[14].Size != 0;
        var signed = directories[4].Rva != 0 && directories[4].Size != 0;

        // Sections: true raw sizes come from the section table, so read it here rather than the clipped view.
        var table = optional + optionalSize;
        var sections = new List<SectionReport>();
        long dataEnd = BinaryPrimitives.ReadUInt32LittleEndian(o[60..]);
        for (var index = 0; index < sectionCount && index < image.Sections.Count; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var at = table + index * 40;
            var rawSize = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 16)..]);
            var rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(span[(at + 20)..]);
            var section = image.Sections[index];
            var start = (int)Math.Min(rawPointer, (uint)bytes.Length);
            var length = (int)Math.Min(rawSize, (uint)(bytes.Length - start));
            if (length > 0) dataEnd = Math.Max(dataEnd, (long)start + length);
            var entropy = Entropy(span.Slice(start, length));
            sections.Add(new(section.Name, section.Address, section.VirtualSize, (uint)length, section.Permissions, entropy,
                SectionNote(section, (uint)length, entropy, image.EntryPoint)));
        }

        var overlay = Math.Max(0, bytes.Length - dataEnd);
        if (signed && directories[4].Rva >= dataEnd) overlay = Math.Max(0, overlay - directories[4].Size);

        var hashes = new FileHashes(
            Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant(),
            Convert.ToHexString(SHA1.HashData(bytes)).ToLowerInvariant(),
            image.Fingerprint.ToLowerInvariant(),
            ImpHash(image.Imports));
        cancellation.ThrowIfCancellationRequested();
        var fileEntropy = Entropy(span);
        var actualSum = Checksum(span, optional + 64);

        var build = reproducible || stamp == 0 ? (DateTime?)null : DateTime.UnixEpoch.AddSeconds(stamp);
        if (build is DateTime when && (when.Year < 1995 || when > DateTime.UtcNow.AddYears(1))) build = null;
        var kind = $"{image.Bitness}-bit {SubsystemName(subsystem)} {(image.IsDll ? "DLL" : (characteristics & 0x1000) != 0 ? "system file" : "program")}";

        var security = new List<SecurityFlag>
        {
            new("ASLR", (dll & 0x0040) != 0, "Address Space Layout Randomization: Windows loads the file at a random address each run, so attackers can't rely on fixed addresses."),
            new("DEP", (dll & 0x0100) != 0, "Data Execution Prevention: memory holding data can't be run as code."),
            new("Control Flow Guard", (dll & 0x4000) != 0, "Checks that indirect calls only go to known function starts."),
            new("Embedded signature", signed, "The file carries an Authenticode signature inside it. This app doesn't check whether it's valid or trusted; use the file's Properties > Digital Signatures in Windows for that. Windows' own files are usually signed through a separate catalog instead, which doesn't show up here."),
        };
        if (image.Is64Bit)
            security.Insert(1, new("High-entropy ASLR", (dll & 0x0020) != 0, "Uses the full 64-bit address range for ASLR, making addresses much harder to guess."));
        security.Add(new("CET shadow stack", cetCompatible, "Compatible with hardware shadow stacks, which protect return addresses on supported CPUs."));
        if ((dll & 0x0080) != 0) security.Add(new("Force integrity", true, "Windows requires a valid signature before loading it."));
        if ((dll & 0x1000) != 0) security.Add(new("AppContainer", true, "Must run in an AppContainer sandbox."));

        var facts = new List<OverviewFact>
        {
            new("Kind", kind, "Bitness, how it presents itself (window, console, driver), and whether it's a program or a library (DLL)."),
            new("Machine", image.Machine, "The CPU instruction set the code is written for."),
            new("Built", build is DateTime time ? time.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
                : reproducible ? "Not recorded (reproducible build)" : stamp == 0 ? "Not recorded" : $"0x{stamp:X8} (not a real date)",
                "From the header's timestamp. Tools can set or fake it, and reproducible builds store a hash here instead."),
            new("Linker version", linker, "The version of the linker that produced the file. 14.x is Visual Studio 2015 or later."),
            new("Minimum Windows", $"{osVersion} (subsystem {subsystemVersion})", "The oldest Windows version the file says it supports. 6.0 = Vista, 6.1 = 7, 10.0 = 10/11."),
            new("Image base", $"0x{image.ImageBase:X}", "The address the file prefers to load at. With ASLR, Windows usually picks another."),
            new("Entry point", image.EntryPoint == 0 ? "None" : $"0x{image.EntryPoint:X}{(image.SectionAt(image.EntryPoint) is PeSection s ? $" in {s.Name}" : "")}",
                "Where Windows starts running the program, after any TLS callbacks."),
            new("Size in memory", $"0x{image.ImageSize:X} ({image.ImageSize:N0} bytes)", "How much address space the file takes once loaded."),
            new("File size", $"{bytes.Length:N0} bytes", "The size of the file on disk."),
            new("Alignment", $"sections 0x{sectionAlignment:X} · file 0x{fileAlignment:X}", "How the loader and the file pad each section."),
            new("Header checksum", headerSum == 0 ? "0 (not set)" : headerSum == actualSum ? $"0x{headerSum:X8} (matches)" : $"0x{headerSum:X8} (file is 0x{actualSum:X8})",
                "Only drivers and some system files must have a correct checksum. A mismatch usually means the file was changed after it was built."),
            new("Whole-file entropy", $"{fileEntropy:0.00} of 8", "How random the bytes look overall. Compressed or encrypted files are close to 8."),
        };
        if (pdb is not null) facts.Add(new("Debug file (PDB)", pdb, "The path of the debug symbol file when it was built. It often reveals the project name and the build machine's folders."));
        if (overlay > 0) facts.Add(new("Overlay", $"{overlay:N0} bytes after the last section", "Extra data appended to the end of the file. Installers and self-extracting archives keep their payload here."));
        if (tls > 0) facts.Add(new("TLS callbacks", tls.ToString(CultureInfo.InvariantCulture), "Functions Windows runs before the entry point. Legitimate in some runtimes, and also used to run code early."));

        var present = Enumerable.Range(0, 16)
            .Where(index => directories[index].Rva != 0 && directories[index].Size != 0)
            .Select(index => new DirectoryReport(DirectoryNames[index], directories[index].Rva, directories[index].Size, DirectoryMeanings[index]))
            .ToArray();

        var hints = FindImportHints(image.Imports);
        return new PeOverview
        {
            Name = image.Name,
            Facts = facts,
            Security = security,
            Sections = sections,
            Directories = present,
            ImportHints = hints,
            Hashes = hashes,
            BuildTime = build,
            PdbPath = pdb,
            IsDotNet = isDotNet,
            IsSigned = signed,
            OverlaySize = overlay,
            FileEntropy = fileEntropy,
            TlsCallbacks = tls,
            Highlights = Highlight(image, kind, build, isDotNet, signed, sections, overlay, tls, hints, security),
        };
    }

    private static List<string> Highlight(PeImage image, string kind, DateTime? build, bool isDotNet, bool signed,
        List<SectionReport> sections, long overlay, int tls, IReadOnlyList<ImportHint> hints, List<SecurityFlag> security)
    {
        var notes = new List<string> { $"A {kind} for {image.Machine}" + (build is DateTime b ? $", built {b:yyyy-MM-dd}." : ".") };
        if (isDotNet)
            notes.Add(".NET program: most of its code is .NET bytecode, so this x86 listing only shows a small native part. A .NET decompiler such as ILSpy shows the real code.");
        var packer = PackerHint(sections);
        if (packer is not null) notes.Add(packer);
        foreach (var section in sections.Where(s => s.Entropy >= HighEntropy && s.RawSize >= 1024))
            notes.Add($"Section {section.Name} has very high entropy ({section.EntropyText} of 8), so it's probably compressed or encrypted. That's normal for resources and installers, and common in packed programs.");
        if (sections.Any(s => s.Permissions.Contains('W') && s.Permissions.Contains('X')))
            notes.Add("A section is both writable and executable. That's unusual for compiler output and often means packed or self-modifying code.");
        if (image.SectionAt(image.EntryPoint) is PeSection entry && !entry.IsExecutable)
            notes.Add($"The entry point is in {entry.Name}, which isn't marked as code. That's unusual.");
        if (overlay > 0) notes.Add($"{overlay:N0} bytes are appended after the last section (an overlay). Installers often store their payload this way.");
        if (tls > 0) notes.Add($"{tls} TLS callback{(tls == 1 ? "" : "s")} run before the entry point.");
        if (!image.IsDll && !isDotNet && image.Imports.Count is > 0 and < 10)
            notes.Add($"Only {image.Imports.Count} import{(image.Imports.Count == 1 ? "" : "s")}. Packed programs often import very little and look up the rest at run time.");
        var off = security.Where(flag => !flag.Enabled && flag.Name is "ASLR" or "DEP").Select(flag => flag.Name).ToArray();
        if (off.Length > 0) notes.Add($"{string.Join(" and ", off)} {(off.Length == 1 ? "is" : "are")} off. Modern compilers turn these on by default, so this is an older or unusually built file.");
        notes.Add(signed ? "It carries an embedded digital signature (not verified here)."
            : "It has no embedded digital signature. Windows' own files are usually signed through a separate catalog instead, which this check can't see.");
        if (hints.Count > 0) notes.Add("Its imports suggest it may: " + string.Join("; ", hints.Select(h => h.Capability.ToLowerInvariant())) + ".");
        return notes;
    }

    private static string? PackerHint(IEnumerable<SectionReport> sections)
    {
        var names = sections.Select(s => s.Name.ToUpperInvariant()).ToArray();
        string? tool = names.Any(n => n.StartsWith("UPX")) ? "UPX"
            : names.Any(n => n.StartsWith(".VMP")) ? "VMProtect"
            : names.Any(n => n is ".THEMIDA" or ".WINLICE") ? "Themida / WinLicense"
            : names.Any(n => n is ".ASPACK" or ".ADATA") ? "ASPack"
            : names.Any(n => n.Contains("MPRESS")) ? "MPRESS"
            : names.Any(n => n.StartsWith(".ENIGMA")) ? "Enigma Protector"
            : names.Any(n => n.StartsWith(".NSP")) ? "NsPack"
            : names.Any(n => n == ".PETITE") ? "Petite"
            : null;
        return tool is null ? null
            : $"Section names suggest the file was packed or protected with {tool}. The code on disk is then mostly compressed or scrambled, so the listing shows mainly the unpacking stub.";
    }

    private static string SectionNote(PeSection section, uint rawSize, double entropy, ulong entry)
    {
        var notes = new List<string>();
        if (entry != 0 && entry >= section.Address && entry < section.End) notes.Add("contains the entry point");
        if (rawSize == 0 && section.VirtualSize > 0) notes.Add(section.IsExecutable ? "code with no bytes in the file: filled in at run time" : "no bytes in the file: zeroed at load (uninitialized data)");
        if (section.IsWritable && section.IsExecutable) notes.Add("writable and executable");
        if (rawSize > 0 && entropy >= HighEntropy) notes.Add("very high entropy: compressed or encrypted?");
        return string.Join("; ", notes);
    }

    private static readonly (string Capability, string Meaning, string[] Libraries, string[] Functions)[] Capabilities =
    [
        ("Use the network", "Calls Windows networking libraries to talk to other computers.",
            ["ws2_32.dll", "wsock32.dll", "wininet.dll", "winhttp.dll", "urlmon.dll", "dnsapi.dll", "iphlpapi.dll"], []),
        ("Read or change the registry", "Uses the Windows registry, where programs keep settings.",
            [], ["RegOpenKey", "RegCreateKey", "RegSetValue", "RegQueryValue", "RegDeleteKey", "RegDeleteValue"]),
        ("Start other programs", "Can launch other programs or open files and links with their default app.",
            [], ["CreateProcess", "ShellExecute", "WinExec"]),
        ("Access another program's memory", "Can open another process and read or write its memory, or run code in it. Debuggers, game trainers, and malware use these.",
            [], ["ReadProcessMemory", "WriteProcessMemory", "VirtualAllocEx", "CreateRemoteThread"]),
        ("Check for a debugger in detail", "Uses debugger checks beyond IsDebuggerPresent (which almost every compiled program imports), often to behave differently while being analyzed.",
            [], ["CheckRemoteDebuggerPresent", "NtQueryInformationProcess", "NtSetInformationThread"]),
        ("Use encryption or hashing", "Calls Windows cryptography APIs.",
            ["bcrypt.dll", "crypt32.dll", "ncrypt.dll"], ["CryptEncrypt", "CryptDecrypt", "CryptAcquireContext", "CryptHashData"]),
        ("Install or control services", "Works with Windows services, which run in the background.",
            [], ["OpenSCManager", "CreateService", "StartService", "ControlService"]),
        ("Watch keyboard or mouse input", "Can hook input or poll key states globally. Hotkey tools, accessibility apps, games, and keyloggers use these.",
            [], ["SetWindowsHookEx", "GetAsyncKeyState", "RegisterRawInputDevices"]),
    ];

    private static IReadOnlyList<ImportHint> FindImportHints(IReadOnlyList<PeImport> imports)
    {
        var hints = new List<ImportHint>();
        foreach (var (capability, meaning, libraries, functions) in Capabilities)
        {
            var evidence = imports.Where(import =>
                    libraries.Contains(import.Library, StringComparer.OrdinalIgnoreCase) ||
                    functions.Any(name => import.Function.StartsWith(name, StringComparison.Ordinal) ||
                                          import.Function.StartsWith("Nt" + name, StringComparison.Ordinal)))
                .Select(import => libraries.Contains(import.Library, StringComparer.OrdinalIgnoreCase) ? import.Library.ToLowerInvariant() : import.Function)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToArray();
            if (evidence.Length > 0) hints.Add(new(capability, string.Join(", ", evidence), meaning));
        }
        return hints;
    }

    /// <summary>Import hash as computed by pefile: md5 of "library.function" pairs, lowercase, in table order.</summary>
    public static string ImpHash(IReadOnlyList<PeImport> imports)
    {
        if (imports.Count == 0) return "";
        var parts = imports.Select(import =>
        {
            var library = import.Library.ToLowerInvariant();
            var dot = library.LastIndexOf('.');
            if (dot > 0 && library[(dot + 1)..] is "dll" or "ocx" or "sys") library = library[..dot];
            var function = import.Function.StartsWith('#') ? "ord" + import.Function[1..] : import.Function;
            return $"{library}.{function.ToLowerInvariant()}";
        });
        return Convert.ToHexString(MD5.HashData(Encoding.ASCII.GetBytes(string.Join(',', parts)))).ToLowerInvariant();
    }

    /// <summary>Shannon entropy in bits per byte: 0 when every byte is the same, 8 when bytes look random.</summary>
    public static double Entropy(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return 0;
        Span<long> counts = stackalloc long[256];
        counts.Clear();
        foreach (var value in data) counts[value]++;
        double entropy = 0, total = data.Length;
        foreach (var count in counts)
        {
            if (count == 0) continue;
            var p = count / total;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    /// <summary>The PE checksum algorithm used by Windows (CheckSumMappedFile).</summary>
    public static uint Checksum(ReadOnlySpan<byte> file, int checksumOffset)
    {
        ulong sum = 0;
        for (var index = 0; index < file.Length; index += 2)
        {
            if (index == checksumOffset || index == checksumOffset + 2) continue;
            uint word = file[index];
            if (index + 1 < file.Length) word |= (uint)file[index + 1] << 8;
            sum += word;
            sum = (sum & 0xFFFF) + (sum >> 16);
        }
        sum = (sum & 0xFFFF) + (sum >> 16);
        return (uint)(sum + (ulong)file.Length);
    }

    private static (string? Pdb, bool Reproducible, bool Cet) ReadDebug(PeImage image, (uint Rva, uint Size) directory)
    {
        string? pdb = null;
        bool reproducible = false, cet = false;
        if (directory.Rva == 0) return (pdb, reproducible, cet);
        var raw = image.Raw;
        for (uint at = 0; at + 28 <= directory.Size && at < 28 * 32; at += 28)
        {
            var entry = image.Read(image.ImageBase + directory.Rva + at, 28);
            if (entry.Length < 28) break;
            var type = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
            var size = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(entry[16..]), 4096u);
            var pointer = BinaryPrimitives.ReadUInt32LittleEndian(entry[24..]);
            if (pointer >= raw.Length) continue;
            var data = raw.AsSpan((int)pointer, Math.Min(size, raw.Length - (int)pointer));
            switch (type)
            {
                case 2 when data.Length > 24 && data[..4].SequenceEqual("RSDS"u8):
                    var path = data[24..];
                    var end = path.IndexOf((byte)0);
                    pdb = Encoding.UTF8.GetString(end < 0 ? path : path[..end]).Trim();
                    if (pdb.Length == 0) pdb = null;
                    break;
                case 16:
                    reproducible = true;
                    break;
                case 20 when data.Length >= 4:
                    cet = (BinaryPrimitives.ReadUInt32LittleEndian(data) & 1) != 0;
                    break;
            }
        }
        return (pdb, reproducible, cet);
    }

    private static int CountTlsCallbacks(PeImage image, (uint Rva, uint Size) directory)
    {
        if (directory.Rva == 0) return 0;
        var pointerOffset = image.Is64Bit ? 24 : 12;
        var list = image.ReadPointer(image.ImageBase + directory.Rva + (ulong)pointerOffset);
        if (list is not ulong address || address == 0) return 0;
        var count = 0;
        while (count < 64 && image.ReadPointer(address + (ulong)(count * (image.Is64Bit ? 8 : 4))) is ulong callback && callback != 0) count++;
        return count;
    }

    private static string SubsystemName(ushort subsystem) => subsystem switch
    {
        1 => "native (driver or boot)",
        2 => "Windows GUI",
        3 => "console",
        9 => "Windows CE",
        10 => "EFI application",
        11 or 12 => "EFI driver",
        13 => "EFI ROM",
        14 => "Xbox",
        16 => "boot application",
        _ => $"subsystem-{subsystem}"
    };
}
