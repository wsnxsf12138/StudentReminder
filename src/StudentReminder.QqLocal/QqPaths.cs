using System.Text.RegularExpressions;
using Microsoft.Win32;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal;

public sealed record QqAccount(string Qq, string AccountPath, string NtDbDir);

/// <summary>Locates per-account QQ NT database directories under the user's Documents.</summary>
public static partial class QqPaths
{
    private const string NtDbDirName = "nt_db";

    [GeneratedRegex(@"^\d{5,12}$")]
    private static partial Regex QqNumberPattern();

    private static string DocumentsDir()
    {
        var value = ReadRegistryValue(Registry.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders", "Personal");
        if (value is not null)
        {
            var expanded = Environment.ExpandEnvironmentVariables(value);
            if (SafePathGuard.IsSafeLocalDirectory(expanded)) return expanded;
        }
        value = ReadRegistryValue(Registry.CurrentUser,
            @"Software\Microsoft\Windows\CurrentVersion\Explorer\Shell Folders", "Personal");
        if (value is not null && SafePathGuard.IsSafeLocalDirectory(value)) return value;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
    }

    private static string? ReadRegistryValue(RegistryKey root, string subKey, string name)
    {
        try
        {
            using var key = root.OpenSubKey(subKey);
            return key?.GetValue(name) as string;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    public static string? GetTencentFilesRoot()
    {
        var candidate = Path.Combine(DocumentsDir(), "Tencent Files");
        return SafePathGuard.IsSafeLocalDirectory(candidate) ? candidate : null;
    }

    public static IReadOnlyList<QqAccount> ListAccounts()
    {
        var root = GetTencentFilesRoot();
        if (root is null) return [];
        var accounts = new List<(QqAccount Account, long Mtime)>();
        foreach (var full in Directory.EnumerateDirectories(root).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            if (!SafePathGuard.IsSafeLocalDirectory(full)) continue;
            var name = Path.GetFileName(full);
            if (!QqNumberPattern().IsMatch(name)) continue;
            var ntDb = Path.Combine(full, "nt_qq", NtDbDirName);
            if (!SafePathGuard.IsSafeLocalDirectory(ntDb)) continue;
            long mtime;
            try
            {
                mtime = SafePathGuard.EnumerateSafeFiles(ntDb, "*.db*")
                    .Where(path => path.EndsWith(".db", StringComparison.OrdinalIgnoreCase) ||
                                   path.EndsWith(".db-wal", StringComparison.OrdinalIgnoreCase))
                    .Select(path => { try { return File.GetLastWriteTimeUtc(path).Ticks; } catch (IOException) { return 0L; } })
                    .DefaultIfEmpty(0).Max();
            }
            catch (IOException) { mtime = 0; }
            catch (UnauthorizedAccessException) { mtime = 0; }
            accounts.Add((new QqAccount(name, full, ntDb), mtime));
        }
        return accounts.OrderByDescending(item => item.Mtime).Select(item => item.Account).ToList();
    }

    public static QqAccount? FindAccount(string? qq = null)
    {
        var accounts = ListAccounts();
        if (accounts.Count == 0) return null;
        if (string.IsNullOrEmpty(qq)) return accounts[0];
        return accounts.FirstOrDefault(account => account.Qq == qq)
            ?? accounts.FirstOrDefault(account => account.Qq.StartsWith(qq, StringComparison.Ordinal)
                || qq.StartsWith(account.Qq, StringComparison.Ordinal));
    }
}
