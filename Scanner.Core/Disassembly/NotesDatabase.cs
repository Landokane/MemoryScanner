namespace MemoryScanner.Core.Disassembly;

/// <summary>
/// Keeps your names, comments, bookmarks, and notes for each file in its own database file, found by the file's SHA-256,
/// like a debugger's per-module database. Each save keeps the previous copy as a backup you can restore.
/// Only your own notes are stored; the program file itself is never copied or changed.
/// </summary>
public sealed class NotesDatabase(string folder)
{
    public const long MaxFileBytes = 8 * 1024 * 1024;

    public string Folder { get; } = folder;

    public string PathFor(string fingerprint) => Path.Combine(Folder, Safe(fingerprint) + ".json");
    public string BackupFor(string fingerprint) => Path.Combine(Folder, Safe(fingerprint) + ".backup.json");

    public bool Exists(CodeAnalysis analysis) => File.Exists(PathFor(analysis.Image.Fingerprint));
    public bool HasBackup(CodeAnalysis analysis) => File.Exists(BackupFor(analysis.Image.Fingerprint));

    /// <summary>Writes the database. The copy it replaces becomes the backup.</summary>
    public string Save(CodeAnalysis analysis)
    {
        Directory.CreateDirectory(Folder);
        var path = PathFor(analysis.Image.Fingerprint);
        var temp = path + ".tmp";
        File.WriteAllText(temp, analysis.SaveNotes());
        if (File.Exists(path)) File.Copy(path, BackupFor(analysis.Image.Fingerprint), overwrite: true);
        File.Move(temp, path, overwrite: true);
        return path;
    }

    /// <summary>Replaces what is open with the saved database. Returns the number of entries, or -1 when there is none.</summary>
    public int Reload(CodeAnalysis analysis) => LoadFrom(analysis, PathFor(analysis.Image.Fingerprint));

    /// <summary>
    /// Replaces what is open with the backup, then saves it, so the copy you had becomes the new backup
    /// and restoring twice puts things back. Returns the number of entries, or -1 when there is no backup.
    /// </summary>
    public int RestoreBackup(CodeAnalysis analysis)
    {
        var count = LoadFrom(analysis, BackupFor(analysis.Image.Fingerprint));
        if (count >= 0) Save(analysis);
        return count;
    }

    /// <summary>Removes everything you added and saves the empty database. The old one stays as the backup.</summary>
    public void Clear(CodeAnalysis analysis)
    {
        analysis.ClearNotes();
        Save(analysis);
    }

    private static int LoadFrom(CodeAnalysis analysis, string path)
    {
        if (!File.Exists(path)) return -1;
        if (new FileInfo(path).Length > MaxFileBytes) throw new ArgumentException("The database file is larger than 8 MiB.");
        return analysis.LoadNotes(File.ReadAllText(path), replace: true);
    }

    private static string Safe(string fingerprint)
    {
        if (fingerprint.Length is < 8 or > 128 || !fingerprint.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The file fingerprint is not valid.");
        return fingerprint.ToLowerInvariant();
    }
}
