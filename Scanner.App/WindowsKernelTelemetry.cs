using System.ComponentModel;
using System.Runtime.InteropServices;
using MemoryScanner.Core;

namespace MemoryScanner.App;

internal sealed class WindowsKernelTelemetry : ISystemTelemetryProvider
{
    public string Id => "windows.kernel";
    public string Name => "Windows kernel counters";

    public Task<TelemetrySample> CaptureAsync() => Task.Run(Capture);

    private TelemetrySample Capture()
    {
        var size = (uint)Marshal.SizeOf<PerformanceInformation>();
        if (!GetPerformanceInfo(out var info, size)) throw new Win32Exception(Marshal.GetLastWin32Error());

        long Bytes(nuint pages) => checked((long)((ulong)pages * (ulong)info.PageSize));
        return new(Id, DateTimeOffset.UtcNow,
        [
            new("kernel.total", "Kernel memory", "bytes", Bytes(info.KernelTotal)),
            new("kernel.paged", "Kernel paged pool", "bytes", Bytes(info.KernelPaged)),
            new("kernel.nonpaged", "Kernel nonpaged pool", "bytes", Bytes(info.KernelNonpaged)),
            new("memory.total", "Physical memory", "bytes", Bytes(info.PhysicalTotal)),
            new("memory.available", "Available physical memory", "bytes", Bytes(info.PhysicalAvailable)),
            new("cache.system", "System cache", "bytes", Bytes(info.SystemCache)),
            new("commit.total", "Commit charge", "bytes", Bytes(info.CommitTotal)),
            new("commit.limit", "Commit limit", "bytes", Bytes(info.CommitLimit)),
            new("commit.peak", "Peak commit charge", "bytes", Bytes(info.CommitPeak)),
            new("system.handles", "Open handles", "count", info.HandleCount),
            new("system.processes", "Processes", "count", info.ProcessCount),
            new("system.threads", "Threads", "count", info.ThreadCount)
        ]);
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(out PerformanceInformation information, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInformation
    {
        public uint Size;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }
}
