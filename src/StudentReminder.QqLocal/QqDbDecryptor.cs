using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal;

public sealed record QqDecryptStats(int Ok, int Failed, int Skipped, string Log);

public sealed class QqDecryptException(string message) : Exception(message);

/// <summary>Decrypts QQ NT SQLCipher databases into plain SQLite files.</summary>
public static class QqDbDecryptor
{
    public static (int Pages, int WalFrames) DecryptFile(string src, string dst, byte[] encKey, bool applyWal = true)
    {
        try
        {
            return SqlCipherDecryptor.DecryptFile(SqlCipherProfile.Qq, src, dst, encKey, applyWal);
        }
        catch (LocalDecryptException ex)
        {
            throw new QqDecryptException(ex.Message);
        }
    }

    public static int MergeWal(string dbPath, string walPath, byte[] encKey)
    {
        try
        {
            return SqlCipherDecryptor.MergeWal(SqlCipherProfile.Qq, dbPath, walPath, encKey);
        }
        catch (LocalDecryptException ex)
        {
            throw new QqDecryptException(ex.Message);
        }
    }

    public static QqWalDeltaResult ApplyWalDelta(string shadowDbPath, string walPath, byte[] encKey, QqWalState? state,
        string? mainDbPath = null, byte[]? dbSalt = null)
    {
        try
        {
            var localState = state is null
                ? null
                : new LocalWalState(state.Salt1, state.Salt2, state.EndOffset, state.MainLength, state.MainLastWriteTicks);
            var result = SqlCipherDecryptor.ApplyWalDelta(
                SqlCipherProfile.Qq, shadowDbPath, walPath, encKey, localState, mainDbPath, dbSalt);
            var mappedStatus = result.Status switch
            {
                LocalWalDeltaStatus.Applied => QqWalDeltaStatus.Applied,
                LocalWalDeltaStatus.NeedsFullRefresh => QqWalDeltaStatus.NeedsFullRefresh,
                _ => QqWalDeltaStatus.NoChange
            };
            var mappedState = result.State is { } s
                ? new QqWalState(s.Salt1, s.Salt2, s.EndOffset, s.MainLength, s.MainLastWriteTicks)
                : null;
            return new(mappedStatus, result.AppliedFrames, mappedState);
        }
        catch (LocalDecryptException)
        {
            return new(QqWalDeltaStatus.NeedsFullRefresh, 0, null);
        }
    }

    public static string Snapshot(string src, string tempDir) =>
        SqlCipherDecryptor.Snapshot(src, tempDir);

    public static bool QuickCheck(string dbPath) =>
        SqlCipherDecryptor.QuickCheck(dbPath);

    public static QqDecryptStats DecryptAll(Dictionary<string, Dictionary<string, string>> keys,
        string ntDbDir, string outDir, TextWriter? progress = null, string? snapshotRoot = null)
    {
        try
        {
            var stats = SqlCipherDecryptor.DecryptAll(
                SqlCipherProfile.Qq, keys, ntDbDir, outDir, "qqlocal_", progress, snapshotRoot);
            return new(stats.Ok, stats.Failed, stats.Skipped, stats.Log);
        }
        catch (InvalidDataException ex)
        {
            throw new QqDecryptException(ex.Message);
        }
    }
}
