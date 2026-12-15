using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Toys.Core.Live;

/// <summary>
/// The Windows calls the live attacher needs. Everything here is Windows-only and is guarded by the
/// callers, so the rest of the product still runs anywhere .NET runs.
/// </summary>
internal static partial class Native
{
    // Process access rights.
    internal const uint ProcessTerminate = 0x0001;
    internal const uint ProcessVmOperation = 0x0008;
    internal const uint ProcessVmRead = 0x0010;
    internal const uint ProcessVmWrite = 0x0020;
    internal const uint ProcessQueryInformation = 0x0400;
    internal const uint ProcessQueryLimitedInformation = 0x1000;
    internal const uint ProcessAllAccess = 0x1FFFFF;

    // Region states.
    internal const uint MemCommit = 0x1000;
    internal const uint MemFree = 0x10000;

    // Region types.
    internal const uint MemPrivate = 0x20000;
    internal const uint MemImage = 0x1000000;
    internal const uint MemMapped = 0x40000;

    // Page protections.
    internal const uint PageNoAccess = 0x01;
    internal const uint PageReadOnly = 0x02;
    internal const uint PageReadWrite = 0x04;
    internal const uint PageWriteCopy = 0x08;
    internal const uint PageExecute = 0x10;
    internal const uint PageExecuteRead = 0x20;
    internal const uint PageExecuteReadWrite = 0x40;
    internal const uint PageGuard = 0x100;

    // Module enumeration.
    internal const uint ListModulesAll = 0x03;

    [StructLayout(LayoutKind.Sequential)]
    internal struct MemoryBasicInformation
    {
        public nuint BaseAddress;
        public nuint AllocationBase;
        public uint AllocationProtect;
        public nuint RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ModuleInfo
    {
        public nuint BaseOfDll;
        public uint SizeOfImage;
        public nuint HModule;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool ReadProcessMemory(SafeProcessHandle process, nuint address,
        byte* buffer, nuint size, out nuint bytesRead);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool WriteProcessMemory(SafeProcessHandle process, nuint address,
        byte* buffer, nuint size, out nuint bytesWritten);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool VirtualProtectEx(SafeProcessHandle process, nuint address, nuint size,
        uint newProtection, out uint oldProtection);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    internal static partial nuint VirtualQueryEx(SafeProcessHandle process, nuint address,
        out MemoryBasicInformation info, nuint length);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool FlushInstructionCache(SafeProcessHandle process, nuint address, nuint size);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool EnumProcessModulesEx(SafeProcessHandle process,
        [Out] nuint[] modules, uint size, out uint needed, uint filterFlag);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetModuleInformation(SafeProcessHandle process, nuint module,
        out ModuleInfo info, uint size);

    [LibraryImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetModuleBaseNameW(SafeProcessHandle process, nuint module,
        [Out] byte[] name, ref int length);

    /// <summary>Closes a handle returned by one of the calls above.</summary>
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool CloseHandle(nint handle);
}

/// <summary>A process handle that closes itself.</summary>
internal sealed class SafeProcessHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeProcessHandle() : base(ownsHandle: true) { }

    protected override bool ReleaseHandle() => Native.CloseHandle(handle);
}
