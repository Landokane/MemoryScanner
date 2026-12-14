using System.Globalization;
using System.Text;

namespace MemoryScanner.Core.Disassembly;

/// <summary>
/// A debugger-style calculator for the command bar: 64-bit math on numbers, addresses, and names.
/// Numbers are decimal unless written 0x1A or 1Ah. Operators, highest first: unary - ~, * / %, + -, &lt;&lt; &gt;&gt;, &amp;, ^, |.
/// Math wraps around at 64 bits like it does in a CPU register.
/// </summary>
public static class ExpressionCalculator
{
    public const int MaxLength = 400;
    private const int MaxDepth = 64;

    public static ulong Evaluate(string expression, Func<string, ulong> resolveName)
    {
        ArgumentNullException.ThrowIfNull(resolveName);
        var text = (expression ?? "").Trim();
        if (text.Length == 0) throw new ArgumentException("Type something to calculate, such as ? start + 0x20 or ? 0x1040 - 0x1000.");
        if (text.Length > MaxLength) throw new ArgumentException($"Keep the expression under {MaxLength} characters.");
        var parser = new Parser(text, resolveName);
        var value = parser.Or(0);
        parser.SkipSpace();
        if (!parser.AtEnd) throw new ArgumentException($"Unexpected “{text[parser.Position..]}” in the expression.");
        return value;
    }

    /// <summary>Plain-language lines describing a value: hex, decimal, signed, text, and where it lands in the open file.</summary>
    public static IReadOnlyList<string> Explain(ulong value, CodeAnalysis? analysis)
    {
        var lines = new List<string>
        {
            $"Hex        0x{value:X}",
            $"Decimal    {value.ToString("N0", CultureInfo.InvariantCulture)}",
        };
        if ((long)value < 0) lines.Add($"Signed     {((long)value).ToString("N0", CultureInfo.InvariantCulture)}");
        if (value <= uint.MaxValue && (int)(uint)value < 0) lines.Add($"Signed 32  {((int)(uint)value).ToString("N0", CultureInfo.InvariantCulture)}");
        var text = AsText(value);
        if (text is not null) lines.Add($"As text    \"{text}\" (little endian)");
        if (analysis is null) return lines;

        var image = analysis.Image;
        void Where(ulong address, string prefix)
        {
            var section = image.SectionAt(address);
            var offset = image.FileOffset(address);
            lines.Add($"{prefix}address 0x{address:X} · offset from image base (RVA) 0x{address - image.ImageBase:X}");
            lines.Add($"           {(section is null ? "in the headers" : $"in section {section.Name}")}" +
                      (offset >= 0 ? $" · file offset 0x{offset:X}" : " · no bytes in the file (filled with zeros when loaded)"));
            lines.Add($"           {analysis.Describe(address)}");
        }

        var inImage = value >= image.ImageBase && value - image.ImageBase < (ulong)Math.Max(image.ImageSize, 1);
        if (inImage) Where(value, "In file    ");
        else if (value < (ulong)image.ImageSize) Where(image.ImageBase + value, "As RVA     ");
        return lines;
    }

    private static string? AsText(ulong value)
    {
        if (value == 0) return null;
        var bytes = BitConverter.GetBytes(value);
        var length = 8;
        while (length > 0 && bytes[length - 1] == 0) length--;
        if (length < 2) return null;
        for (var i = 0; i < length; i++) if (bytes[i] is < 0x20 or > 0x7E) return null;
        return Encoding.ASCII.GetString(bytes, 0, length);
    }

    private sealed class Parser(string text, Func<string, ulong> resolveName)
    {
        public int Position { get; private set; }
        public bool AtEnd => Position >= text.Length;

        public void SkipSpace() { while (!AtEnd && char.IsWhiteSpace(text[Position])) Position++; }

        private bool Take(string symbol)
        {
            SkipSpace();
            if (string.CompareOrdinal(text, Position, symbol, 0, symbol.Length) != 0) return false;
            Position += symbol.Length;
            return true;
        }

        private static void Guard(int depth)
        {
            if (depth > MaxDepth) throw new ArgumentException("The expression is nested too deeply.");
        }

        public ulong Or(int depth)
        {
            Guard(depth);
            var value = Xor(depth);
            while (Take("|")) value |= Xor(depth);
            return value;
        }

        private ulong Xor(int depth)
        {
            var value = And(depth);
            while (Take("^")) value ^= And(depth);
            return value;
        }

        private ulong And(int depth)
        {
            var value = Shift(depth);
            while (Take("&")) value &= Shift(depth);
            return value;
        }

        private ulong Shift(int depth)
        {
            var value = Add(depth);
            while (true)
            {
                if (Take("<<")) { var n = Add(depth); value = n >= 64 ? 0 : value << (int)n; }
                else if (Take(">>")) { var n = Add(depth); value = n >= 64 ? 0 : value >> (int)n; }
                else return value;
            }
        }

        private ulong Add(int depth)
        {
            var value = Multiply(depth);
            while (true)
            {
                if (Take("+")) value = unchecked(value + Multiply(depth));
                else if (Take("-")) value = unchecked(value - Multiply(depth));
                else return value;
            }
        }

        private ulong Multiply(int depth)
        {
            var value = Unary(depth);
            while (true)
            {
                if (Take("*")) value = unchecked(value * Unary(depth));
                else if (Take("/")) { var d = Unary(depth); value = d == 0 ? throw new ArgumentException("Can't divide by zero.") : value / d; }
                else if (Take("%")) { var d = Unary(depth); value = d == 0 ? throw new ArgumentException("Can't divide by zero.") : value % d; }
                else return value;
            }
        }

        private ulong Unary(int depth)
        {
            Guard(depth);
            if (Take("-")) return unchecked(0UL - Unary(depth + 1));
            if (Take("~")) return ~Unary(depth + 1);
            if (Take("+")) return Unary(depth + 1);
            return Primary(depth);
        }

        private ulong Primary(int depth)
        {
            SkipSpace();
            if (AtEnd) throw new ArgumentException("The expression ends too early.");
            if (Take("("))
            {
                var inner = Or(depth + 1);
                if (!Take(")")) throw new ArgumentException("A closing ) is missing.");
                return inner;
            }
            var c = text[Position];
            if (char.IsAsciiDigit(c)) return Number();
            if (char.IsAsciiLetter(c) || c is '_' or '@' or '$' or '.' or '?')
            {
                var start = Position;
                while (!AtEnd && (char.IsAsciiLetterOrDigit(text[Position]) || text[Position] is '_' or '@' or '$' or '.' or '?' or ':')) Position++;
                return resolveName(text[start..Position]);
            }
            throw new ArgumentException($"Unexpected “{c}” in the expression.");
        }

        private ulong Number()
        {
            var start = Position;
            if (text[Position] == '0' && Position + 1 < text.Length && text[Position + 1] is 'x' or 'X')
            {
                Position += 2;
                var digits = Position;
                while (!AtEnd && char.IsAsciiHexDigit(text[Position])) Position++;
                return Parse(text[digits..Position], hex: true, text[start..Position]);
            }
            while (!AtEnd && char.IsAsciiHexDigit(text[Position])) Position++;
            var body = text[start..Position];
            if (!AtEnd && text[Position] is 'h' or 'H') { Position++; return Parse(body, hex: true, body + "h"); }
            if (!body.All(char.IsAsciiDigit)) throw new ArgumentException($"“{body}” mixes letters and digits. Write hex as 0x{body} or {body}h.");
            return Parse(body, hex: false, body);
        }

        private static ulong Parse(string digits, bool hex, string shown) =>
            digits.Length > 0 && ulong.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value : throw new ArgumentException($"“{shown}” is not a number that fits in 64 bits.");
    }
}
