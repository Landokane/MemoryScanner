using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Toys.Core.Live;

/// <summary>A module loaded in a process: its name, where it starts, and how big it is.</summary>
public sealed record LoadedModule(string Name, ulong Base, ulong Size)
{
    /// <summary>The end of the module, exclusive.</summary>
    public ulong End => Base + Size;
}

/// <summary>The result of reading a process's memory: the bytes, where they came from, and what was left out.</summary>
/// <param name="Bytes">The captured memory, one flat run of bytes.</param>
/// <param name="Map">Which part of the buffer came from which address in the process.</param>
/// <param name="BytesSkipped">How much readable memory did not fit and was left out.</param>
/// <param name="RegionsSkipped">How many regions were left out or could not be read.</param>
public sealed record CaptureResult(byte[] Bytes, MemoryMap Map, ulong BytesSkipped, int RegionsSkipped);

/// <summary>
/// The parts of a process's memory that a capture reads. The layout is decided once and reused, so every
/// reading of the same process has the same size and the same positions.
/// </summary>
/// <param name="Segments">The regions to read, in the order they sit in the buffer.</param>
/// <param name="BytesSkipped">How much readable memory did not fit.</param>
/// <param name="RegionsSkipped">How many regions were left out.</param>
public sealed record CaptureLayout(IReadOnlyList<MemoryMap.Segment> Segments, ulong BytesSkipped = 0, int RegionsSkipped = 0)
{
    /// <summary>The total size of the buffer this layout needs.</summary>
    public int Size => Segments.Count == 0 ? 0 : Segments[^1].BufferOffset + Segments[^1].Length;
}

/// <summary>A region of a process's address space, with the rights it has.</summary>
public sealed record ProcessRegion(ulong Base, ulong Size, uint Protect, uint State, uint Type)
{
    /// <summary>The end of the region, exclusive.</summary>
    public ulong End => Base + Size;

    /// <summary>True when the region's pages can be read.</summary>
    public bool Readable => State == Native.MemCommit && (Protect & Native.PageNoAccess) == 0 && (Protect & Native.PageGuard) == 0;

    /// <summary>True when the region's pages can be written without changing protection first.</summary>
    public bool Writable => State == Native.MemCommit &&
        (Protect & (Native.PageReadWrite | Native.PageWriteCopy | Native.PageExecuteReadWrite)) != 0 &&
        (Protect & Native.PageGuard) == 0;

    /// <summary>True when the region holds code.</summary>
    public bool Executable => (Protect & (Native.PageExecute | Native.PageExecuteRead | Native.PageExecuteReadWrite)) != 0;

    /// <summary>The protection as a short readable word.</summary>
    public string ProtectionText => (Protect & Native.PageGuard) != 0 ? "guarded" : Protect switch
    {
        Native.PageNoAccess => "no access",
        Native.PageReadOnly => "read only",
        Native.PageReadWrite => "read/write",
        Native.PageWriteCopy => "copy on write",
        Native.PageExecute => "execute",
        Native.PageExecuteRead => "execute/read",
        Native.PageExecuteReadWrite => "execute/read/write",
        _ => $"0x{Protect:X}"
    };

    /// <summary>What the region holds.</summary>
    public string KindText => Type switch
    {
        Native.MemImage => "image",
        Native.MemMapped => "mapped",
        Native.MemPrivate => "private",
        _ => "other"
    };
}

/// <summary>A process that can be attached to.</summary>
public sealed record ProcessInfo(int Id, string Name, string ImagePath, bool IsCurrent)
{
    /// <summary>The name shown in the picker.</summary>
    public string Label => $"{Name} ({Id})";
}

/// <summary>Why an attach or a read did not work, in words the user can act on.</summary>
public sealed class ProcessAccessException(string message, int errorCode) : Exception(message)
{
    /// <summary>The Windows error code behind the failure.</summary>
    public int ErrorCode { get; } = errorCode;

    /// <summary>The plain text of the Windows error.</summary>
    public string ErrorText => new Win32Exception(ErrorCode).Message;
}

/// <summary>
/// A handle on a running process: its modules, its memory regions, and the ability to read and write it.
/// Everything here reads or writes the target process only; nothing is started, injected, or changed on disk.
/// </summary>
public sealed class ProcessSession : IDisposable
{
    private readonly SafeProcessHandle _handle;
    private readonly int _processId;
    private bool _disposed;

    /// <summary>How much memory is read at a time, so one unreadable page does not lose a whole region.</summary>
    private const int ChunkSize = 64 * 1024;

    private ProcessSession(SafeProcessHandle handle, int processId, string name, string imagePath)
    {
        _handle = handle;
        _processId = processId;
        Name = name;
        ImagePath = imagePath;
    }

    /// <summary>The process this session is attached to.</summary>
    public int ProcessId => _processId;

    /// <summary>The process image name.</summary>
    public string Name { get; }

    /// <summary>The full path of the process image, when it can be read.</summary>
    public string ImagePath { get; }

    /// <summary>True when this session can write to the target.</summary>
    public bool CanWrite { get; private init; }

    /// <summary>The modules loaded in the target, in address order.</summary>
    public IReadOnlyList<LoadedModule> Modules { get; private set; } = Array.Empty<LoadedModule>();

    /// <summary>Lists the processes that can be opened, so the user can pick one.</summary>
    public static IReadOnlyList<ProcessInfo> ListProcesses()
    {
        var current = Environment.ProcessId;
        var found = new List<ProcessInfo>();
        foreach (var process in System.Diagnostics.Process.GetProcesses())
        {
            using (process)
            {
                string image;
                try { image = process.MainModule?.FileName ?? ""; }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException)
                {
                    image = "";
                }
                string name;
                try { name = process.ProcessName; }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { continue; }
                found.Add(new ProcessInfo(process.Id, name, image, process.Id == current));
            }
        }
        return found.OrderBy(process => process.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(process => process.Id).ToArray();
    }

    /// <summary>
    /// Finds a process by its number or by its name. A name matches the whole name first, then the
    /// start of it, so "game" finds "game.exe" and "notepad" finds "notepad.exe".
    /// </summary>
    public static ProcessInfo? Find(string nameOrId)
    {
        var processes = ListProcesses();
        if (int.TryParse(nameOrId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
            return processes.FirstOrDefault(process => process.Id == pid);

        return processes.FirstOrDefault(process => process.Name.Equals(nameOrId, StringComparison.OrdinalIgnoreCase))
            ?? processes.FirstOrDefault(process => process.Name.StartsWith(nameOrId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Opens a process for reading, and for writing when <paramref name="allowWrite"/> is set.
    /// Writing needs the same rights as an elevated session, so a protected process is refused with a reason.
    /// </summary>
    public static ProcessSession Attach(int processId, bool allowWrite)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Attaching to a running process needs Windows.");

        var access = Native.ProcessQueryInformation | Native.ProcessVmRead;
        if (allowWrite) access |= Native.ProcessVmWrite | Native.ProcessVmOperation;

        var handle = Native.OpenProcess(access, false, processId);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            throw new ProcessAccessException(error switch
            {
                5 => $"Process {processId} can't be opened. It belongs to another user or runs elevated, so run Toys as administrator and try again.",
                87 => $"Process {processId} no longer exists.",
                _ => $"Process {processId} can't be opened."
            }, error);
        }

        var (name, image) = Describe(processId);
        var session = new ProcessSession(handle, processId, name, image) { CanWrite = allowWrite };
        session.Modules = session.ReadModules();
        return session;
    }

    private static (string Name, string Image) Describe(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            var image = "";
            try { image = process.MainModule?.FileName ?? ""; }
            catch (Exception error) when (error is InvalidOperationException or Win32Exception or NotSupportedException) { }
            return (process.ProcessName, image);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return ($"PID {processId}", "");
        }
    }

    /// <summary>Reads the modules loaded in the target process.</summary>
    private IReadOnlyList<LoadedModule> ReadModules()
    {
        var handles = new nuint[1024];
        if (!Native.EnumProcessModulesEx(_handle, handles, (uint)(handles.Length * (int)nuint.Size), out var needed, Native.ListModulesAll))
        {
            var count = needed / (uint)nuint.Size;
            if (count == 0) return Array.Empty<LoadedModule>();
            handles = new nuint[count];
            if (!Native.EnumProcessModulesEx(_handle, handles, (uint)(handles.Length * (int)nuint.Size), out _, Native.ListModulesAll))
                return Array.Empty<LoadedModule>();
        }

        var modules = new List<LoadedModule>();
        foreach (var module in handles)
        {
            if (module == 0) continue;
            if (!Native.GetModuleInformation(_handle, module, out var info, (uint)Marshal.SizeOf<Native.ModuleInfo>())) continue;
            modules.Add(new LoadedModule(ModuleName(module), (ulong)info.BaseOfDll, info.SizeOfImage));
        }
        return modules.OrderBy(module => module.Base).ToArray();
    }

    private string ModuleName(nuint module)
    {
        // GetModuleBaseName writes UTF-16 into the buffer, so it is given a byte array and the size in characters.
        var buffer = new byte[520];
        var length = 260;
        try
        {
            if (!Native.GetModuleBaseNameW(_handle, module, buffer, ref length)) return $"0x{(ulong)module:X}";
            var text = Encoding.Unicode.GetString(buffer);
            var end = text.IndexOf('\0');
            return end < 0 ? text : text[..end];
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
            // A missing name is not worth losing the whole attachment over.
            return $"0x{(ulong)module:X}";
        }
    }

    /// <summary>Lists the regions in the target's address space, in address order.</summary>
    public IReadOnlyList<ProcessRegion> Regions()
    {
        var regions = new List<ProcessRegion>();
        var address = nuint.Zero;
        while (true)
        {
            if (Native.VirtualQueryEx(_handle, address, out var info, (uint)Marshal.SizeOf<Native.MemoryBasicInformation>()) == 0) break;
            if (info.RegionSize == 0) break;
            regions.Add(new ProcessRegion((ulong)info.BaseAddress, (ulong)info.RegionSize, info.Protect, info.State, info.Type));
            var next = info.BaseAddress + info.RegionSize;
            if (next <= address) break;
            address = next;
            if (address > 0x0000_7FFF_FFFF_FFFFu) break;
        }
        return regions;
    }

    /// <summary>The module that holds an address, or null when the address is outside every module.</summary>
    public LoadedModule? ModuleAt(ulong address) =>
        Modules.FirstOrDefault(module => address >= module.Base && address < module.End);

    /// <summary>
    /// Chooses which parts of the address space to read. The choice is made once and reused for every
    /// later reading, so the capture keeps the same size and layout while the target runs. That matters
    /// because a comparison needs both readings to line up.
    ///
    /// The order of preference puts the program's own modules first, then the heap, then mapped files.
    /// A process keeps growing as it runs, so the low addresses alone would fill the buffer with memory
    /// that is of no interest and leave the heap out.
    /// </summary>
    /// <param name="maxBytes">The most memory to hold at once. Anything past it is left out.</param>
    public CaptureLayout PlanCapture(int maxBytes)
    {
        var regions = Regions().Where(region => region.Readable).ToArray();
        var ordered = regions
            .OrderBy(region => region.Type == Native.MemImage ? 0 : region.Type == Native.MemPrivate ? 1 : 2)
            .ThenBy(region => region.Base)
            .ToArray();

        var segments = new List<MemoryMap.Segment>();
        ulong skipped = 0;
        var regionsSkipped = 0;
        var planned = 0L;

        foreach (var region in ordered)
        {
            if (planned + (long)region.Size > maxBytes)
            {
                skipped += region.Size;
                regionsSkipped++;
                continue;
            }
            var module = ModuleAt(region.Base);
            segments.Add(new MemoryMap.Segment((int)planned, region.Base, (int)region.Size,
                module?.Name ?? "", module?.Base ?? 0));
            planned += (long)region.Size;
        }

        if (segments.Count == 0)
            throw new ProcessAccessException("None of the target's memory could be read.", 0);

        return new(segments, skipped, regionsSkipped);
    }

    /// <summary>
    /// Reads the planned regions into one buffer. A region that cannot be read this time is filled with
    /// zeros and keeps its place, so the buffer stays the same size as the last reading.
    /// </summary>
    public CaptureResult Capture(CaptureLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var buffer = new byte[layout.Size];
        var unreadable = 0;

        foreach (var segment in layout.Segments)
        {
            var read = FillFrom(segment.VirtualAddress, buffer.AsSpan(segment.BufferOffset, segment.Length));
            if (read < segment.Length) unreadable++;
        }

        return new(buffer, new MemoryMap(layout.Segments), layout.BytesSkipped, layout.RegionsSkipped + unreadable);
    }

    /// <summary>Plans a capture and reads it in one go.</summary>
    public CaptureResult Capture(int maxBytes) => Capture(PlanCapture(maxBytes));

    /// <summary>Reads bytes at an address. Returns how many were read; fewer than asked means the read stopped early.</summary>
    public int ReadAt(ulong address, byte[] buffer) => ReadAt(address, buffer.AsSpan());

    /// <summary>
    /// Fills a buffer from an address in chunks, so one page that cannot be read does not lose the rest
    /// of the region. Returns how many bytes were actually read.
    /// </summary>
    private int FillFrom(ulong address, Span<byte> buffer)
    {
        var filled = 0;
        for (var offset = 0; offset < buffer.Length; offset += ChunkSize)
        {
            var want = Math.Min(ChunkSize, buffer.Length - offset);
            filled += ReadAt(address + (ulong)offset, buffer.Slice(offset, want));
        }
        return filled;
    }

    /// <summary>Reads bytes at an address into a span.</summary>
    public unsafe int ReadAt(ulong address, Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var read = 0;
        fixed (byte* pointer = buffer)
        {
            while (read < buffer.Length)
            {
                if (!Native.ReadProcessMemory(_handle, (nuint)(address + (ulong)read), pointer + read,
                    (nuint)(buffer.Length - read), out var got))
                    break;
                if (got == 0) break;
                read += (int)got;
            }
        }
        return read;
    }

    /// <summary>Writes bytes at an address, changing the page protection when the page refuses a write.</summary>
    public unsafe int WriteAt(ulong address, byte[] buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanWrite)
            throw new ProcessAccessException("This session was opened for reading only. Attach with write access to change memory.", 0);

        var written = 0;
        fixed (byte* pointer = buffer)
        {
            while (written < buffer.Length)
            {
                if (!Native.WriteProcessMemory(_handle, (nuint)(address + (ulong)written), pointer + written,
                    (nuint)(buffer.Length - written), out var put))
                    throw new ProcessAccessException($"The write to 0x{address + (ulong)written:X} was refused.", Marshal.GetLastWin32Error());
                if (put == 0) break;
                written += (int)put;
            }
        }
        return written;
    }

    /// <summary>
    /// Writes bytes at an address, lifting the page protection for the write and putting it back afterwards.
    /// Used for read-only pages, such as the code section of a module.
    /// </summary>
    public int WriteAtUnprotected(ulong address, byte[] buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!CanWrite)
            throw new ProcessAccessException("This session was opened for reading only. Attach with write access to change memory.", 0);
        if (buffer.Length == 0) return 0;

        // Round down to the page boundary, because protection is set per page.
        var pageSize = 4096UL;
        var start = address & ~(pageSize - 1);
        var size = (address + (ulong)buffer.Length) - start;

        if (!Native.VirtualProtectEx(_handle, (nuint)start, (nuint)size, Native.PageReadWrite, out var old))
            throw new ProcessAccessException($"The protection on 0x{start:X} could not be changed for writing.", Marshal.GetLastWin32Error());

        try { return WriteAt(address, buffer); }
        finally
        {
            Native.VirtualProtectEx(_handle, (nuint)start, (nuint)size, old, out _);
            Native.FlushInstructionCache(_handle, (nuint)start, (nuint)size);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _handle.Dispose();
    }
}
