namespace StudentReminder.AI;

public static class LocalModelPathValidator
{
    public static bool TryValidateGgufPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        var trimmed = path.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"/\", StringComparison.Ordinal) ||
            trimmed.StartsWith(@"\/", StringComparison.Ordinal))
            return false;

        try
        {
            var resolved = Path.GetFullPath(trimmed);
            if (resolved.Length < 3 ||
                resolved.StartsWith(@"\\", StringComparison.Ordinal) ||
                !char.IsAsciiLetter(resolved[0]) ||
                resolved[1] != ':' ||
                resolved[2] != '\\')
                return false;
            if (!string.Equals(Path.GetExtension(resolved), ".gguf", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!File.Exists(resolved))
                return false;
            var attributes = File.GetAttributes(resolved);
            if ((attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) != 0)
                return false;
            fullPath = resolved;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
