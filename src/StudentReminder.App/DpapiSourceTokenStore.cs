using System.IO;
using System.Security.Cryptography;
using System.Text;
using StudentReminder.Core;

namespace StudentReminder.App;

public sealed class DpapiSourceTokenStore(string dataDirectory) : ISourceTokenStore
{
    private string SecretsDirectory => Path.Combine(dataDirectory, "secrets");

    private string TokenPath(string sourceId)
    {
        if (sourceId.Length != 64 || sourceId.Any(character => !Uri.IsHexDigit(character))) throw new ArgumentException("无效来源编号。");
        return Path.Combine(SecretsDirectory, sourceId + ".dpapi");
    }

    private static byte[] Entropy(string sourceId) =>
        Encoding.UTF8.GetBytes("StudentReminder.TokenStore.v1:" + sourceId.ToUpperInvariant());

    private static void EnsurePlainPath(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("拒绝访问包含链接的凭据路径。");
        }
    }

    public async Task<string?> ReadAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        var path = TokenPath(sourceId);
        EnsurePlainPath(SecretsDirectory);
        EnsurePlainPath(path);
        if (!File.Exists(path)) return null;
        var encrypted = await File.ReadAllBytesAsync(path, cancellationToken);
        var entropy = Entropy(sourceId);
        byte[] clear;
        var legacy = false;
        try
        {
            clear = ProtectedData.Unprotect(encrypted, entropy, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            clear = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            legacy = true;
        }
        string token;
        try { token = Encoding.UTF8.GetString(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }

        if (legacy && !string.IsNullOrWhiteSpace(token) && !token.Any(char.IsWhiteSpace))
        {
            try { await WriteAsync(sourceId, token, cancellationToken); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (CryptographicException) { }
        }
        return token;
    }

    public async Task WriteAsync(string sourceId, string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace)) throw new ArgumentException("无效 Token。");
        var path = TokenPath(sourceId);
        var clear = Encoding.UTF8.GetBytes(token);
        byte[] encrypted;
        try { encrypted = ProtectedData.Protect(clear, Entropy(sourceId), DataProtectionScope.CurrentUser); }
        finally { CryptographicOperations.ZeroMemory(clear); }
        Directory.CreateDirectory(SecretsDirectory);
        EnsurePlainPath(SecretsDirectory);
        EnsurePlainPath(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, encrypted, cancellationToken);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary))
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public Task DeleteAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var path = TokenPath(sourceId);
        EnsurePlainPath(SecretsDirectory);
        EnsurePlainPath(path);
        if (File.Exists(path)) File.Delete(path);
        return Task.CompletedTask;
    }
}
