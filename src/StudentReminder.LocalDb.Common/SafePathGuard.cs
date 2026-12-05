using System.Security.AccessControl;
using System.Security.Principal;

namespace StudentReminder.LocalDb.Common;

public static class SafePathGuard
{
    public static bool IsSafeLocalDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"/\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\/", StringComparison.Ordinal))
            return false;

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (full.Length < 3 ||
                full.StartsWith(@"\\", StringComparison.Ordinal) ||
                !char.IsAsciiLetter(full[0]) ||
                full[1] != ':' ||
                full[2] != '\\')
                return false;
            if (!Directory.Exists(full)) return false;
            var attrs = File.GetAttributes(full);
            return (attrs & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static string ResolveContainedPath(string baseDir, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            throw new InvalidDataException($"非法相对路径：{relativePath}");
        if (relativePath.StartsWith(@"\\", StringComparison.Ordinal) ||
            relativePath.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException($"非法相对路径：{relativePath}");

        var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
        var combined = Path.GetFullPath(Path.Combine(normalizedBase, relativePath));
        var prefix = normalizedBase + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"路径越界：{relativePath}");

        // Reject reparse points on any existing segment inside baseDir.
        var current = combined;
        while (current is not null && current.Length > normalizedBase.Length)
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"拒绝符号链接或重解析点：{relativePath}");
            }
            current = Path.GetDirectoryName(current);
        }
        return combined;
    }

    public static IEnumerable<string> EnumerateSafeFiles(string rootDir, string searchPattern)
    {
        var fullRoot = Path.GetFullPath(rootDir);
        if (!Directory.Exists(fullRoot)) yield break;
        var rootAttrs = File.GetAttributes(fullRoot);
        if ((rootAttrs & FileAttributes.ReparsePoint) != 0) yield break;

        var pending = new Stack<string>();
        pending.Push(fullRoot);
        while (pending.TryPop(out var dir))
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, searchPattern); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var file in files)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(file); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    yield return file;
            }

            IEnumerable<string> subdirs;
            try { subdirs = Directory.EnumerateDirectories(dir); }
            catch (IOException) { continue; }
            catch (UnauthorizedAccessException) { continue; }

            foreach (var sub in subdirs)
            {
                FileAttributes attrs;
                try { attrs = File.GetAttributes(sub); }
                catch (IOException) { continue; }
                catch (UnauthorizedAccessException) { continue; }
                if ((attrs & FileAttributes.ReparsePoint) == 0)
                    pending.Push(sub);
            }
        }
    }

    public static void CreateProtectedDirectory(string path)
    {
        var full = Path.GetFullPath(path);
        var info = Directory.CreateDirectory(full);
        try
        {
            var attrs = File.GetAttributes(full);
            if ((attrs & FileAttributes.NotContentIndexed) == 0)
                File.SetAttributes(full, attrs | FileAttributes.NotContentIndexed);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (identity.User is not { } userSid) return;
            var security = info.GetAccessControl();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (FileSystemAccessRule existing in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                security.RemoveAccessRuleSpecific(existing);
            security.AddAccessRule(new FileSystemAccessRule(
                userSid,
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(security);
        }
        catch (IOException) { }
        catch (PrivilegeNotHeldException) { }
        catch (UnauthorizedAccessException) { }
        catch (PlatformNotSupportedException) { }
    }
}
