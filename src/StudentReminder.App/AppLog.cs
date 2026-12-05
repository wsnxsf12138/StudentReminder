using System.Globalization;
using System.IO;

namespace StudentReminder.App;

public enum Operation { Startup, Import, Refresh, Failure }

/// <summary>Only operation names, numeric counts and exception types; never exception messages.</summary>
public sealed class AppLog(string dataDirectory)
{
    private readonly Lock writeLock = new();

    public void Write(Operation operation, int added = 0, int duplicates = 0, string? errorType = null)
    {
        try
        {
            var logDirectory = Path.Combine(dataDirectory, "logs");
            Directory.CreateDirectory(logDirectory);
            if ((File.GetAttributes(logDirectory) & FileAttributes.ReparsePoint) != 0) return;

            var utcNow = DateTimeOffset.UtcNow;
            var filePath = Path.Combine(logDirectory, $"app-{utcNow:yyyyMMdd}.log");
            if (File.Exists(filePath) && (File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0) return;

            var sanitizedError = SanitizeErrorType(errorType);
            var line = $"{utcNow:O} {operation} added={added} duplicates={duplicates} error_type={sanitizedError}{Environment.NewLine}";
            lock (writeLock)
            {
                File.AppendAllText(filePath, line);
                if (operation == Operation.Startup)
                    PruneOldLogs(logDirectory, utcNow.Date.AddDays(-30));
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static string SanitizeErrorType(string? errorType)
    {
        if (string.IsNullOrWhiteSpace(errorType)) return "none";
        var span = errorType.AsSpan().Trim();
        if (span.Length is 0 or > 80) return "UnknownError";
        foreach (var ch in span)
        {
            if (ch is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '+'))
                return "UnknownError";
        }
        return span.ToString();
    }

    private static void PruneOldLogs(string logDirectory, DateTime cutoffDateUtc)
    {
        foreach (var path in Directory.EnumerateFiles(logDirectory, "app-*.log"))
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                if (name.Length == 12 &&
                    DateTime.TryParseExact(name.AsSpan(4), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDate) &&
                    fileDate < cutoffDateUtc)
                {
                    File.Delete(path);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
