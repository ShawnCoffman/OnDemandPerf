using System.Text.Json;

namespace OnDemandPerf.Core;

public sealed class ResultStore(string directory, bool compact = false)
{
    public const int MaxHistory = 50;
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OnDemandPerf");
    public static JsonSerializerOptions JsonOptions { get; } = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static JsonSerializerOptions CompactOptions { get; } = new() { WriteIndented = false, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public Action<string>? OnWarning { get; init; }

    public void Log(string message) => BestEffort("Log", () => WriteLog(message));

    private void WriteLog(string message)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "OnDemandPerf.log");
        if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024)
            File.Move(path, path + ".1", true);
        File.AppendAllText(path, $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
    }

    /// <summary>Writes the report pair to history and Latest, prunes history, and returns the history JSON path.</summary>
    public string Save(AnalysisResult result)
    {
        var history = Path.Combine(directory, "Results");
        Directory.CreateDirectory(history);
        var name = FormattableString.Invariant($"{result.Timestamp:yyyy-MM-dd_HHmmss_fff}_{Guid.ParseExact(result.RunId, "N"):N}");
        var json = JsonSerializer.Serialize(result, compact ? CompactOptions : JsonOptions);
        var report = TextReportWriter.Format(result);
        var historyJson = Path.Combine(history, name + ".json");
        AtomicWrite(historyJson, json);
        AtomicWrite(Path.Combine(history, name + ".txt"), report);
        BestEffort("Latest reports", () => PublishLatest(json, report));
        BestEffort("History cleanup", () => Prune(history, name));
        return historyJson;
    }

    private void BestEffort(string operation, Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            OnWarning?.Invoke($"{operation}: {ex.Message}");
        }
    }

    private void PublishLatest(string json, string report)
    {
        string textPath = Path.Combine(directory, "Latest.txt");
        string backup = textPath + "." + Guid.NewGuid().ToString("N") + ".bak";
        bool existed = File.Exists(textPath);
        // Roll back the first replacement if the companion file is locked.
        AtomicWrite(textPath, report, existed ? backup : null);
        try { AtomicWrite(Path.Combine(directory, "Latest.json"), json); }
        catch
        {
            if (existed) File.Move(backup, textPath, true);
            else File.Delete(textPath);
            throw;
        }
        if (existed) File.Delete(backup);
    }

    private void Prune(string history, string current)
    {
        static bool IsReport(string name) =>
            name.Length == 54 && name[21] == '_' &&
            DateTime.TryParseExact(name[..21], "yyyy-MM-dd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out _) &&
            Guid.TryParseExact(name[22..], "N", out _);

        var pairs = new DirectoryInfo(history).EnumerateFiles("*.json")
            .Where(f => IsReport(Path.GetFileNameWithoutExtension(f.Name)) &&
                !f.Name.Equals(current + ".json", StringComparison.OrdinalIgnoreCase) &&
                File.Exists(TextReportPath(f.FullName)))
            .OrderByDescending(f => f.Name, StringComparer.Ordinal).ToArray();
        if (pairs.Length < MaxHistory) return;
        int retained = 1; // the just-saved report is protected even if the clock moved backwards
        foreach (var file in pairs)
            BestEffort("History cleanup", () =>
            {
                // A matching filename alone is insufficient evidence of ownership.
                string text = TextReportPath(file.FullName);
                if (file.Length > 4 * 1024 * 1024 || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                    File.GetAttributes(text).HasFlag(FileAttributes.ReparsePoint)) return;
                const FileShare share = FileShare.Read | FileShare.Delete;
                using var stream = file.Open(FileMode.Open, FileAccess.Read, share);
                using var doc = JsonDocument.Parse(stream);
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("runId", out var id) || id.ValueKind != JsonValueKind.String ||
                    id.GetString() != file.Name.Substring(22, 32)) return;
                using var report = new StreamReader(new FileStream(text, FileMode.Open, FileAccess.Read, share));
                if (report.ReadLine()?.StartsWith("ONDEMAND PERF", StringComparison.Ordinal) != true) return;
                if (++retained <= MaxHistory) return;
                File.Delete(text);
                file.Delete();
            });
    }

    /// <summary>The text report saved beside a history JSON path returned by <see cref="Save"/>.</summary>
    public static string TextReportPath(string historyJsonPath) => Path.ChangeExtension(historyJsonPath, ".txt");

    /// <summary>Loads a saved report into the same typed model the worker wrote.</summary>
    public static AnalysisResult Load(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<AnalysisResult>(stream, JsonOptions)
            ?? throw new InvalidDataException("Report file is empty.");
    }

    private static void AtomicWrite(string path, string content, string? backup = null)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            // Flush to the device before the rename, or a power cut can leave the renamed file empty.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream)) // UTF-8 without a BOM, as File.WriteAllText wrote
            {
                writer.Write(content);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            if (backup is null) File.Move(temporary, path, true);
            else File.Replace(temporary, path, backup);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
