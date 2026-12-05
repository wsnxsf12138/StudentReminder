using StudentReminder.LocalDb.Common;

namespace StudentReminder.WxLocal;

public sealed record WxDecryptStats(int Ok, int Failed, int Skipped, string Log);

public sealed class WxDecryptException(string message) : Exception(message);

/// <summary>Decrypts WeChat 4.x SQLCipher databases into plain SQLite files.</summary>
public static class WxDbDecryptor
{
    public static (int Pages, int WalFrames) DecryptFile(string src, string dst, byte[] encKey, bool applyWal = true)
    {
        try
        {
            return SqlCipherDecryptor.DecryptFile(SqlCipherProfile.WeChat, src, dst, encKey, applyWal);
        }
        catch (LocalDecryptException ex)
        {
            throw new WxDecryptException(ex.Message);
        }
    }

    public static int MergeWal(string dbPath, string walPath, byte[] encKey)
    {
        try
        {
            return SqlCipherDecryptor.MergeWal(SqlCipherProfile.WeChat, dbPath, walPath, encKey);
        }
        catch (LocalDecryptException ex)
        {
            throw new WxDecryptException(ex.Message);
        }
    }

    public static WxWalDeltaResult ApplyWalDelta(string shadowDbPath, string walPath, byte[] encKey, WxWalState? state,
        string? mainDbPath = null, byte[]? dbSalt = null)
    {
        try
        {
            var localState = state is null
                ? null
                : new LocalWalState(state.Salt1, state.Salt2, state.EndOffset, state.MainLength, state.MainLastWriteTicks);
            var result = SqlCipherDecryptor.ApplyWalDelta(
                SqlCipherProfile.WeChat, shadowDbPath, walPath, encKey, localState, mainDbPath, dbSalt);
            var mappedStatus = result.Status switch
            {
                LocalWalDeltaStatus.Applied => WxWalDeltaStatus.Applied,
                LocalWalDeltaStatus.NeedsFullRefresh => WxWalDeltaStatus.NeedsFullRefresh,
                _ => WxWalDeltaStatus.NoChange
            };
            var mappedState = result.State is { } s
                ? new WxWalState(s.Salt1, s.Salt2, s.EndOffset, s.MainLength, s.MainLastWriteTicks)
                : null;
            return new(mappedStatus, result.AppliedFrames, mappedState);
        }
        catch (LocalDecryptException)
        {
            return new(WxWalDeltaStatus.NeedsFullRefresh, 0, null);
        }
    }

    public static string Snapshot(string src, string tempDir) =>
        SqlCipherDecryptor.Snapshot(src, tempDir);

    public static bool QuickCheck(string dbPath) =>
        SqlCipherDecryptor.QuickCheck(dbPath);

    public static WxDecryptStats DecryptAll(Dictionary<string, Dictionary<string, string>> keys,
        string dbStorage, string outDir, TextWriter? progress = null, string? snapshotRoot = null)
    {
        try
        {
            var stats = SqlCipherDecryptor.DecryptAll(
                SqlCipherProfile.WeChat, keys, dbStorage, outDir, "wxlocal_", progress, snapshotRoot);
            return new(stats.Ok, stats.Failed, stats.Skipped, stats.Log);
        }
        catch (InvalidDataException ex)
        {
            throw new WxDecryptException(ex.Message);
        }
    }
}
