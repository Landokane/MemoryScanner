using System.Text;

namespace Toys.Core.Live;

/// <summary>How a write reaches the target: straight through, or by lifting the page protection first.</summary>
public enum WriteMode
{
    /// <summary>Write as-is. Fails on a page that does not accept a write.</summary>
    Normal,

    /// <summary>Change the page protection for the write and put it back afterwards.</summary>
    Lifting
}

/// <summary>
/// Writes values into a running process. Only the target's memory is touched: nothing is written to disk,
/// nothing is injected, and no file in the target's folder is changed.
/// </summary>
public static class ProcessWriter
{
    /// <summary>
    /// Writes a value at an address in the target and returns how many bytes were written.
    /// The value is written in the type's byte order, so a number read back comes out the same.
    /// </summary>
    public static int WriteValue(ProcessSession session, ulong address, ValueType type, bool littleEndian,
        string text, bool hex = false, WriteMode mode = WriteMode.Normal)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (type == ValueType.All) throw new ArgumentException("Pick one type to write. All is for scanning.");

        var bytes = Encode(type, littleEndian, text, hex);
        return mode == WriteMode.Lifting ? session.WriteAtUnprotected(address, bytes) : session.WriteAt(address, bytes);
    }

    /// <summary>Encodes a value as the bytes that go into the target.</summary>
    public static byte[] Encode(ValueType type, bool littleEndian, string text, bool hex = false)
    {
        if (ValueTypes.IsPattern(type)) return EncodePattern(type, text);
        var format = new ValueFormat(type, littleEndian);
        var value = format.Parse(text, hex);
        var bytes = new byte[format.Width];
        format.Write(value, bytes);
        return bytes;
    }

    /// <summary>Encodes text or a byte pattern as the bytes that go into the target.</summary>
    private static byte[] EncodePattern(ValueType type, string text)
    {
        if (type == ValueType.Text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            if (bytes.Length == 0) throw new ArgumentException("Type the text to write.");
            return bytes;
        }
        if (type == ValueType.Utf16Text)
        {
            var bytes = Encoding.Unicode.GetBytes(text);
            if (bytes.Length == 0) throw new ArgumentException("Type the text to write.");
            return bytes;
        }

        var tokens = new List<string>();
        foreach (var part in text.Split([' ', ',', '\t', '-'], StringSplitOptions.RemoveEmptyEntries))
        {
            var word = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? part[2..] : part;
            if (word is "??" or "?") { tokens.Add("??"); continue; }
            if (word.Length % 2 != 0 || !int.TryParse(word, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                throw new ArgumentException($"\"{part}\" isn't a byte. Write bytes as two hex digits, such as 48 8B 05.");
            for (var at = 0; at < word.Length; at += 2) tokens.Add(word.Substring(at, 2));
        }
        if (tokens.Count == 0) throw new ArgumentException("Type the bytes to write in hex, such as 48 8B 05.");
        var result = new byte[tokens.Count];
        for (var index = 0; index < tokens.Count; index++)
        {
            if (tokens[index] == "??") { result[index] = 0; continue; }
            result[index] = Convert.ToByte(tokens[index], 16);
        }
        return result;
    }
}
