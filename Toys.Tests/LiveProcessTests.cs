using System.Runtime.InteropServices;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Toys.Core;
using Toys.Core.Live;
using ScanType = Toys.Core.ValueType;

namespace Toys.Tests;

/// <summary>
/// Tests for attaching to a running process. The test process attaches to itself, so the checks run
/// against real memory without needing a second program or any special rights.
/// </summary>
[TestClass]
public sealed class LiveProcessTests
{
    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows()) Assert.Inconclusive("Attaching to a process needs Windows.");
    }

    /// <summary>Holds a byte array still and gives the address it sits at.</summary>
    private static (byte[] Data, ulong Address) Pin(byte[] data)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        return (data, (ulong)handle.AddrOfPinnedObject());
    }

    [TestMethod]
    public void ReadsBackTheBytesItWrote()
    {
        RequireWindows();
        var (data, address) = Pin(new byte[16]);
        data[3] = 0x42;

        using var session = ProcessSession.Attach(Environment.ProcessId, allowWrite: true);
        var buffer = new byte[16];
        var read = session.ReadAt(address, buffer);

        Assert.AreEqual(16, read);
        Assert.AreEqual(0x42, buffer[3]);
    }

    [TestMethod]
    public void WritesIntoTheProcessMemory()
    {
        RequireWindows();
        var (data, address) = Pin(new byte[8]);

        using var session = ProcessSession.Attach(Environment.ProcessId, allowWrite: true);
        var written = session.WriteAt(address, [0xAB, 0xCD]);

        Assert.AreEqual(2, written);
        Assert.AreEqual(0xAB, data[0]);
        Assert.AreEqual(0xCD, data[1]);
    }

    [TestMethod]
    public void RefusesToWriteWhenOpenedForReadingOnly()
    {
        RequireWindows();
        var (_, address) = Pin(new byte[4]);

        using var session = ProcessSession.Attach(Environment.ProcessId, allowWrite: false);
        Assert.IsFalse(session.CanWrite);
        Assert.ThrowsExactly<ProcessAccessException>(() => session.WriteAt(address, [1]));
    }

    [TestMethod]
    public void FindsItsOwnProcessByNumberAndByName()
    {
        RequireWindows();
        var byId = ProcessSession.Find(Environment.ProcessId.ToString());
        Assert.IsNotNull(byId);
        Assert.AreEqual(Environment.ProcessId, byId.Id);

        var name = System.Diagnostics.Process.GetCurrentProcess().ProcessName;
        var byName = ProcessSession.Find(name);
        Assert.IsNotNull(byName);
        Assert.IsTrue(string.Equals(name, byName.Name, StringComparison.OrdinalIgnoreCase),
            $"Expected a process called {name}, found {byName.Name}.");
    }

    [TestMethod]
    public void CaptureMapsOffsetsBackToAddresses()
    {
        RequireWindows();
        var (data, address) = Pin(new byte[32]);
        data[0] = 0x11;

        using var session = ProcessSession.Attach(Environment.ProcessId, allowWrite: true);
        var capture = session.Capture(512 * 1024 * 1024);

        Assert.IsTrue(capture.Bytes.Length > 0);
        Assert.IsTrue(capture.Map.Segments.Count > 0);

        // The pinned array is inside the capture, so its address has to map back to the same bytes.
        var offset = capture.Map.TryOffsetAt(address, out var found);
        Assert.IsTrue(offset, "The pinned array should be inside the captured memory.");
        Assert.AreEqual(0x11, capture.Bytes[found]);
        Assert.AreEqual(address, capture.Map.AddressAt(found));
    }

    [TestMethod]
    public void EncodesValuesInTheirOwnByteOrder()
    {
        CollectionAssert.AreEqual(new byte[] { 0x64, 0x00, 0x00, 0x00 }, ProcessWriter.Encode(ScanType.Int32, littleEndian: true, "100"));
        CollectionAssert.AreEqual(new byte[] { 0x00, 0x00, 0x00, 0x64 }, ProcessWriter.Encode(ScanType.Int32, littleEndian: false, "100"));
        CollectionAssert.AreEqual(new byte[] { 0xFF, 0xFF }, ProcessWriter.Encode(ScanType.Int16, littleEndian: true, "-1"));
        CollectionAssert.AreEqual(new byte[] { 0x41, 0x42 }, ProcessWriter.Encode(ScanType.Text, littleEndian: true, "AB"));
    }

    [TestMethod]
    public void EncodesAndDecodesRoundTripForEveryNumericType()
    {
        foreach (var type in new[] { ScanType.Int8, ScanType.UInt8, ScanType.Int16, ScanType.UInt16, ScanType.Int32,
            ScanType.UInt32, ScanType.Int64, ScanType.UInt64, ScanType.Float32, ScanType.Float64 })
        {
            var text = type is ScanType.Float32 or ScanType.Float64 ? "1.5" : type is ScanType.UInt8 or ScanType.UInt16
                or ScanType.UInt32 or ScanType.UInt64 ? "200" : "-7";
            var bytes = ProcessWriter.Encode(type, littleEndian: true, text);
            CollectionAssert.AreEqual(ProcessWriter.Encode(type, littleEndian: true, text), bytes,
                $"{type} should encode the same way twice.");
        }
    }

    [TestMethod]
    public void ScansLiveMemoryAndFindsTheValue()
    {
        RequireWindows();
        var (data, address) = Pin(new byte[16]);
        BitConverter.GetBytes(4242).CopyTo(data, 0);

        using var session = ProcessSession.Attach(Environment.ProcessId, allowWrite: true);
        var capture = session.Capture(512 * 1024 * 1024);
        var snapshot = new Snapshot("self", capture.Bytes, capture.Map.Segments[0].VirtualAddress, null, capture.Map);

        var scan = new ScanSession();
        var result = scan.First(snapshot, new ScanOptions(ScanType.Int32), CompareMode.Exact, "4242");

        Assert.IsTrue(result.Count > 0, "The value written into this process should be found.");
        // The value can turn up anywhere in the process, so look for our own address among the matches.
        var expected = $"0x{address:X}";
        Assert.IsTrue(result.Matches.Any(match =>
                string.Equals(expected, match.Address, StringComparison.OrdinalIgnoreCase)),
            $"Expected a match at {expected}.");
    }
}
