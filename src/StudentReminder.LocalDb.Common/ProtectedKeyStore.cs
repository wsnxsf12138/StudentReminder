using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace StudentReminder.LocalDb.Common;

public static class ProtectedKeyStore
{
    public const string ProtectedFileName = "keys.dpapi";
    public const string LegacyFileName = "keys.json";

    private const uint CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr description,
        ref DataBlob optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        uint flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr mem);

    public static bool HasStoredKeys(string cacheDir) =>
        File.Exists(Path.Combine(cacheDir, ProtectedFileName)) ||
        File.Exists(Path.Combine(cacheDir, LegacyFileName));

    public static void Write(string cacheDir, string scopeTag,
        IReadOnlyDictionary<string, Dictionary<string, string>> keys, string? sourceRootForValidation = null)
    {
        SafePathGuard.CreateProtectedDirectory(cacheDir);
        ValidateKeyMap(keys, sourceRootForValidation ?? cacheDir, cacheDir);

        var clear = JsonSerializer.SerializeToUtf8Bytes(keys);
        byte[] protectedBytes;
        try
        {
            protectedBytes = Protect(clear, Entropy(scopeTag));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }

        var target = Path.Combine(cacheDir, ProtectedFileName);
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, target, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }

        var legacy = Path.Combine(cacheDir, LegacyFileName);
        if (File.Exists(legacy))
        {
            try { File.Delete(legacy); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public static Dictionary<string, Dictionary<string, string>>? TryRead(string cacheDir, string scopeTag,
        string? sourceRootForValidation = null)
    {
        var protectedPath = Path.Combine(cacheDir, ProtectedFileName);
        if (File.Exists(protectedPath))
        {
            try
            {
                var cipher = File.ReadAllBytes(protectedPath);
                var clear = Unprotect(cipher, Entropy(scopeTag));
                try
                {
                    var parsed = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(clear);
                    if (parsed is null) return null;
                    ValidateKeyMap(parsed, sourceRootForValidation ?? cacheDir, cacheDir);
                    return new Dictionary<string, Dictionary<string, string>>(parsed, StringComparer.OrdinalIgnoreCase);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(clear);
                }
            }
            catch (CryptographicException) { return null; }
            catch (JsonException) { return null; }
            catch (InvalidDataException) { return null; }
        }

        var legacyPath = Path.Combine(cacheDir, LegacyFileName);
        if (!File.Exists(legacyPath)) return null;
        var legacyJson = File.ReadAllText(legacyPath);
        var legacy = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(legacyJson);
        if (legacy is null) return null;
        ValidateKeyMap(legacy, sourceRootForValidation ?? cacheDir, cacheDir);
        var normalized = new Dictionary<string, Dictionary<string, string>>(legacy, StringComparer.OrdinalIgnoreCase);
        // Migrate legacy plaintext keys.json to DPAPI-protected keys.dpapi.
        Write(cacheDir, scopeTag, normalized, sourceRootForValidation);
        return normalized;
    }

    private static void ValidateKeyMap(IReadOnlyDictionary<string, Dictionary<string, string>> keys,
        string sourceRoot, string cacheRoot)
    {
        foreach (var rel in keys.Keys)
        {
            SafePathGuard.ResolveContainedPath(sourceRoot, rel);
            SafePathGuard.ResolveContainedPath(cacheRoot, rel);
        }
    }

    private static byte[] Entropy(string scopeTag) =>
        Encoding.UTF8.GetBytes("StudentReminder.LocalDb.Keys.v1:" + scopeTag);

    private static byte[] Protect(byte[] plaintext, byte[] entropy)
    {
        var hData = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        var hEntropy = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var dataIn = new DataBlob { Size = plaintext.Length, Data = hData.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = hEntropy.AddrOfPinnedObject() };
            if (!CryptProtectData(ref dataIn, null, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var dataOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var output = new byte[dataOut.Size];
                Marshal.Copy(dataOut.Data, output, 0, dataOut.Size);
                return output;
            }
            finally
            {
                if (dataOut.Data != IntPtr.Zero) LocalFree(dataOut.Data);
            }
        }
        finally
        {
            hData.Free();
            hEntropy.Free();
        }
    }

    private static byte[] Unprotect(byte[] ciphertext, byte[] entropy)
    {
        var hData = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
        var hEntropy = GCHandle.Alloc(entropy, GCHandleType.Pinned);
        try
        {
            var dataIn = new DataBlob { Size = ciphertext.Length, Data = hData.AddrOfPinnedObject() };
            var entropyBlob = new DataBlob { Size = entropy.Length, Data = hEntropy.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref dataIn, IntPtr.Zero, ref entropyBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out var dataOut))
                throw new CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                var output = new byte[dataOut.Size];
                Marshal.Copy(dataOut.Data, output, 0, dataOut.Size);
                return output;
            }
            finally
            {
                if (dataOut.Data != IntPtr.Zero)
                {
                    var zeroes = new byte[dataOut.Size];
                    Marshal.Copy(zeroes, 0, dataOut.Data, dataOut.Size);
                    LocalFree(dataOut.Data);
                }
            }
        }
        finally
        {
            hData.Free();
            hEntropy.Free();
        }
    }
}
