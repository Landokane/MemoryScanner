using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MemoryScanner.Core;

public sealed record ScanAddon(string Name, string Description, string ScriptPath)
{
    public static ScanAddon OpenScript(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath)) throw new FileNotFoundException("The script file could not be found.");
        _ = ScriptRuntime.For(fullPath);
        return new(Path.GetFileName(fullPath), "Run this script against the selected scan results.", fullPath);
    }

    public static async Task<ScanAddon> OpenManifestAsync(string path, CancellationToken cancellation = default)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > 8192) throw new ArgumentException("An add-on manifest can be at most 8 KiB.");
        var entry = await JsonSerializer.DeserializeAsync<Manifest>(stream, cancellationToken: cancellation);
        if (entry is null || entry.Version != 1 || string.IsNullOrWhiteSpace(entry.Name) ||
            entry.Name.Length > 80 || entry.Description?.Length > 500 || string.IsNullOrWhiteSpace(entry.Script))
            throw new ArgumentException("Use a version 1 manifest with a name and script filename.");
        var script = entry.Script;
        if (script != Path.GetFileName(script) || script.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new ArgumentException("The manifest script must be a filename in the same folder.");
        var item = OpenScript(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, script));
        return item with { Name = entry.Name.Trim(), Description = entry.Description?.Trim() ?? "" };
    }

    private sealed record Manifest(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("description")] string? Description,
        [property: JsonPropertyName("script")] string? Script);
}

public sealed record AddonRun(int ExitCode, string Output, string ErrorOutput);

public static class ScanAddonRunner
{
    public static async Task<AddonRun> RunAsync(ScanAddon addon, ScanResult result,
        CancellationToken cancellation = default)
    {
        var runtime = ScriptRuntime.For(addon.ScriptPath);
        var interpreter = runtime.Resolve();
        if (!File.Exists(addon.ScriptPath)) throw new FileNotFoundException("The add-on script was moved or removed.");
        var temp = Directory.CreateTempSubdirectory("memory-scanner-addon-");
        try
        {
            var input = Path.Combine(temp.FullName, "scan-results.csv");
            await using (var writer = new StreamWriter(input))
                await ScanCsv.WriteAllAsync(result, writer, cancellation);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var token = deadline.Token;
            token.ThrowIfCancellationRequested();

            var start = new ProcessStartInfo(interpreter)
            {
                WorkingDirectory = Path.GetDirectoryName(addon.ScriptPath)!,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true
            };
            foreach (var argument in runtime.Arguments) start.ArgumentList.Add(argument);
            start.ArgumentList.Add(addon.ScriptPath);
            start.ArgumentList.Add(input);

            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the script runtime.");
            process.StandardInput.Close();
            try
            {
                var stdout = ReadOutputAsync(process.StandardOutput, token);
                var stderr = ReadOutputAsync(process.StandardError, token);
                await process.WaitForExitAsync(token);
                await Task.WhenAll(stdout, stderr).WaitAsync(token);
                return new(process.ExitCode, await stdout, await stderr);
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new TimeoutException("The add-on reached its 60-second run limit.");
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
                }
            }
        }
        finally
        {
            try { temp.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static async Task<string> ReadOutputAsync(StreamReader reader, CancellationToken cancellation)
    {
        const int limit = 32768;
        var output = new StringBuilder();
        var buffer = new char[2048];
        var truncated = false;
        int count;
        while ((count = await reader.ReadAsync(buffer.AsMemory(), cancellation)) != 0)
        {
            var allowed = Math.Min(count, limit - output.Length);
            output.Append(buffer, 0, allowed);
            truncated |= allowed < count;
        }
        if (truncated) output.AppendLine().Append("Output truncated.");
        return output.ToString();
    }
}

internal sealed record ScriptRuntime(string Label, string[] Names, string[] Arguments)
{
    public static ScriptRuntime For(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".lua" => new("Lua", ["lua.exe", "lua54.exe", "luajit.exe"], []),
        ".py" => new("Python", ["python.exe", "python3.exe"], []),
        ".ps1" => new("PowerShell", ["pwsh.exe", "powershell.exe"], ["-NoProfile", "-NonInteractive", "-File"]),
        ".js" or ".cjs" => new("Node.js", ["node.exe"], []),
        _ => throw new ArgumentException("Choose a Lua, Python, PowerShell, or Node.js script.")
    };

    public string Resolve()
    {
        var paths = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        foreach (var path in paths)
        {
            var directory = path.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            foreach (var name in Names)
            {
                var candidate = Path.Combine(directory, name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        if (Label == "PowerShell")
        {
            var fallback = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            if (File.Exists(fallback)) return fallback;
        }
        throw new InvalidOperationException($"{Label} was not found on PATH. Install its runtime, then restart Memory Scanner.");
    }
}
