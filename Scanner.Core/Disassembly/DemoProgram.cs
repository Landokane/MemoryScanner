using System.Buffers.Binary;
using System.Text;

namespace MemoryScanner.Core.Disassembly;

/// <summary>
/// Builds a tiny, valid x64 Windows program in memory for the tutorial and tests.
/// start calls AddNumbers and CheckValue, loads a string, then calls kernel32!ExitProcess.
/// </summary>
public static class DemoProgram
{
    public const ulong ImageBase = 0x140000000;
    public const ulong Start = ImageBase + 0x1000;
    public const ulong AddNumbers = ImageBase + 0x1020;
    public const ulong CheckValue = ImageBase + 0x1040;
    public const ulong CheckValueZero = ImageBase + 0x104B;
    public const ulong Message = ImageBase + 0x2000;
    public const ulong ExitProcessSlot = ImageBase + 0x2050;
    public const string MessageText = "Hello from the demo program";

    public const string Name = "demo.exe (built-in)";
    public static PeImage Open() => PeImage.Parse(Name, Build());

    /// <summary>The built-in demo isn't a real file, so it gets no database.</summary>
    public static bool IsDemo(PeImage image) => image.Name == Name;

    public static byte[] Build()
    {
        var file = new byte[0x600];
        var span = file.AsSpan();
        // DOS header
        span[0] = (byte)'M'; span[1] = (byte)'Z';
        BinaryPrimitives.WriteInt32LittleEndian(span[0x3C..], 0x40);
        // PE signature and COFF header
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x40..], 0x00004550);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x44..], 0x8664);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x46..], 2);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x54..], 240);
        BinaryPrimitives.WriteUInt16LittleEndian(span[0x56..], 0x22);
        // PE32+ optional header
        var o = span[0x58..];
        BinaryPrimitives.WriteUInt16LittleEndian(o, 0x20B);
        BinaryPrimitives.WriteUInt32LittleEndian(o[4..], 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(o[8..], 0x200);
        BinaryPrimitives.WriteUInt32LittleEndian(o[16..], 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(o[20..], 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(o[24..], ImageBase);
        BinaryPrimitives.WriteUInt32LittleEndian(o[32..], 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(o[36..], 0x200);
        BinaryPrimitives.WriteUInt16LittleEndian(o[40..], 6);
        BinaryPrimitives.WriteUInt16LittleEndian(o[48..], 6);
        BinaryPrimitives.WriteUInt32LittleEndian(o[56..], 0x3000);
        BinaryPrimitives.WriteUInt32LittleEndian(o[60..], 0x200);
        BinaryPrimitives.WriteUInt16LittleEndian(o[68..], 3);
        BinaryPrimitives.WriteUInt64LittleEndian(o[72..], 0x100000);
        BinaryPrimitives.WriteUInt64LittleEndian(o[80..], 0x1000);
        BinaryPrimitives.WriteUInt64LittleEndian(o[88..], 0x100000);
        BinaryPrimitives.WriteUInt64LittleEndian(o[96..], 0x1000);
        BinaryPrimitives.WriteUInt32LittleEndian(o[108..], 16);
        Directory(o, 0, 0x2090, 0x60);   // exports
        Directory(o, 1, 0x2060, 0x28);   // imports
        Directory(o, 12, 0x2050, 0x10);  // import address table
        // Section table
        Section(span[0x148..], ".text", 0x100, 0x1000, 0x200, 0x200, 0x60000020);
        Section(span[0x170..], ".rdata", 0x100, 0x2000, 0x200, 0x400, 0x40000040);

        // .text at RVA 0x1000, file 0x200
        byte[] start =
        [
            0x48, 0x83, 0xEC, 0x28,                   // sub rsp, 28h
            0xE8, 0x17, 0x00, 0x00, 0x00,             // call AddNumbers (0x1020)
            0xE8, 0x32, 0x00, 0x00, 0x00,             // call CheckValue (0x1040)
            0x48, 0x8D, 0x0D, 0xEB, 0x0F, 0x00, 0x00, // lea rcx, [Message]
            0xFF, 0x15, 0x35, 0x10, 0x00, 0x00,       // call [ExitProcess]
            0x48, 0x83, 0xC4, 0x28,                   // add rsp, 28h
            0xC3                                      // ret
        ];
        byte[] add = [0x89, 0xC8, 0x01, 0xD0, 0xC3];  // mov eax, ecx; add eax, edx; ret
        byte[] check =
        [
            0x83, 0xF9, 0x64,                         // cmp ecx, 64h
            0x75, 0x06,                               // jne 0x104B
            0xB8, 0x01, 0x00, 0x00, 0x00,             // mov eax, 1
            0xC3,                                     // ret
            0x31, 0xC0,                               // xor eax, eax
            0xC3                                      // ret
        ];
        span[0x200..0x400].Fill(0xCC);
        start.CopyTo(span[0x200..]);
        add.CopyTo(span[0x220..]);
        check.CopyTo(span[0x240..]);

        // .rdata at RVA 0x2000, file 0x400
        Ascii(span, 0x400, MessageText);
        Ascii(span, 0x420, "kernel32.dll");
        Ascii(span, 0x432, "ExitProcess");                                   // hint 0 at 0x430
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x440..], 0x2030);     // lookup table
        BinaryPrimitives.WriteUInt64LittleEndian(span[0x450..], 0x2030);     // import address table
        var import = span[0x460..];
        BinaryPrimitives.WriteUInt32LittleEndian(import, 0x2040);
        BinaryPrimitives.WriteUInt32LittleEndian(import[12..], 0x2020);
        BinaryPrimitives.WriteUInt32LittleEndian(import[16..], 0x2050);
        var export = span[0x490..];
        BinaryPrimitives.WriteUInt32LittleEndian(export[12..], 0x20D0);
        BinaryPrimitives.WriteUInt32LittleEndian(export[16..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(export[20..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(export[24..], 1);
        BinaryPrimitives.WriteUInt32LittleEndian(export[28..], 0x20C0);
        BinaryPrimitives.WriteUInt32LittleEndian(export[32..], 0x20C4);
        BinaryPrimitives.WriteUInt32LittleEndian(export[36..], 0x20C8);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x4C0..], 0x1020);
        BinaryPrimitives.WriteUInt32LittleEndian(span[0x4C4..], 0x20E0);
        Ascii(span, 0x4D0, "demo.exe");
        Ascii(span, 0x4E0, "AddNumbers");
        return file;
    }

    private static void Directory(Span<byte> optional, int index, uint rva, uint size)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(optional[(112 + index * 8)..], rva);
        BinaryPrimitives.WriteUInt32LittleEndian(optional[(116 + index * 8)..], size);
    }

    private static void Section(Span<byte> at, string name, uint virtualSize, uint rva, uint rawSize, uint rawPointer, uint characteristics)
    {
        Encoding.ASCII.GetBytes(name).CopyTo(at);
        BinaryPrimitives.WriteUInt32LittleEndian(at[8..], virtualSize);
        BinaryPrimitives.WriteUInt32LittleEndian(at[12..], rva);
        BinaryPrimitives.WriteUInt32LittleEndian(at[16..], rawSize);
        BinaryPrimitives.WriteUInt32LittleEndian(at[20..], rawPointer);
        BinaryPrimitives.WriteUInt32LittleEndian(at[36..], characteristics);
    }

    private static void Ascii(Span<byte> span, int offset, string text) => Encoding.ASCII.GetBytes(text).CopyTo(span[offset..]);
}
