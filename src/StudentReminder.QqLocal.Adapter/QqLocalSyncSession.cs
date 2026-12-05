using System.Text.Json;
using StudentReminder.Ingestion;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal.Adapter;

/// <summary>Owns the QqLocal cache lifecycle for one source with reader/writer isolation.</summary>
public sealed class QqLocalSyncSession
{
    private readonly int _lookbackDays;
    private readonly string _cacheDir;
    private readonly string _snapshotRoot;
    private Dictionary<string, QqWalState?> _walStates = new(StringComparer.OrdinalIgnoreCase);

    public QqLocalSyncSession(QqAccount account, int lookbackDays, DirectReadCache? cache = null)
    {
        Account = account;
        _lookbackDays = lookbackDays;
        var platformRoot = (cache ?? new DirectReadCache(DirectReadCache.DefaultDataDirectory)).QqDirectory;
        _cacheDir = Path.Combine(platformRoot, account.Qq);
        _snapshotRoot = Path.Combine(platformRoot, ".snapshots");
    }

    public string CacheDir => _cacheDir;
    private string WalCursorPath => Path.Combine(_cacheDir, "wal-cursor.json");
    public QqAccount Account { get; }

    public bool HasDecryptedCache =>
        ProtectedKeyStore.HasStoredKeys(_cacheDir) &&
        SafePathGuard.EnumerateSafeFiles(_cacheDir, "*.db").Any();

    public void EnsureRefreshed()
    {
        try
        {
            var account = Account;
            SafePathGuard.CreateProtectedDirectory(_cacheDir);
            var rwLock = LocalCacheLocks.Get(_cacheDir);
            rwLock.EnterWriteLock();
            try
            {
                var keys = HasDecryptedCache ? LoadKeys(account) : null;
                if (keys is null || HasNewDbShards(account.NtDbDir, keys))
                {
                    QqLocalReader.Refresh(account, _cacheDir, snapshotRoot: _snapshotRoot);
                    _walStates = new Dictionary<string, QqWalState?>(StringComparer.OrdinalIgnoreCase);
                }
                else
                {
                    LoadWalStates();
                    ApplyWalDeltas(account, keys);
                    SaveWalStates();
                }
            }
            finally
            {
                rwLock.ExitWriteLock();
            }
        }
        catch (SourceFailureException) { throw; }
        catch (InvalidOperationException) { throw new SourceFailureException("offline"); }
        catch (QqDecryptException) { throw new SourceFailureException("database_not_ready"); }
        catch (InvalidDataException) { throw new SourceFailureException("database_not_ready"); }
        catch (IOException) { throw new SourceFailureException("backoff"); }
        catch (UnauthorizedAccessException) { throw new SourceFailureException("database_not_ready"); }
    }

    private static bool HasNewDbShards(string ntDbDir, IReadOnlyDictionary<string, Dictionary<string, string>> keys)
    {
        foreach (var file in SafePathGuard.EnumerateSafeFiles(ntDbDir, "*.db"))
        {
            try
            {
                if (new FileInfo(file).Length < QqConstants.HeaderSz + QqConstants.PageSz) continue;
                var rel = Path.GetRelativePath(ntDbDir, file);
                if (!keys.ContainsKey(rel)) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return false;
    }

    private void LoadWalStates()
    {
        _walStates = new Dictionary<string, QqWalState?>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(WalCursorPath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, QqWalState?>>(File.ReadAllText(WalCursorPath));
            if (loaded is not null) _walStates = new Dictionary<string, QqWalState?>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { }
    }

    private void SaveWalStates() =>
        File.WriteAllText(WalCursorPath, JsonSerializer.Serialize(_walStates));

    private void ApplyWalDeltas(QqAccount account, Dictionary<string, Dictionary<string, string>> keys)
    {
        var tempDir = Path.Combine(_snapshotRoot, Guid.NewGuid().ToString("N"));
        SafePathGuard.CreateProtectedDirectory(tempDir);
        try
        {
            foreach (var (rel, info) in keys)
            {
                if (!info.TryGetValue("enc_key", out var keyHex)) continue;
                var src = SafePathGuard.ResolveContainedPath(account.NtDbDir, rel);
                var shadow = SafePathGuard.ResolveContainedPath(_cacheDir, rel);
                if (!File.Exists(src) || !File.Exists(shadow)) continue;
                var encKey = Convert.FromHexString(keyHex);
                byte[]? dbSalt = info.TryGetValue("salt", out var saltHex) ? Convert.FromHexString(saltHex) : null;
                var wal = src + "-wal";
                var state = _walStates.TryGetValue(rel, out var existing) ? existing : null;
                var result = QqDbDecryptor.ApplyWalDelta(shadow, wal, encKey, state, mainDbPath: src, dbSalt: dbSalt);
                if (result.Status == QqWalDeltaStatus.NeedsFullRefresh)
                {
                    var snap = QqDbDecryptor.Snapshot(src, tempDir);
                    QqDbDecryptor.DecryptFile(snap, shadow, encKey);
                    var mainInfo = new FileInfo(src);
                    _walStates[rel] = new QqWalState(0, 0, 0, mainInfo.Length, mainInfo.LastWriteTimeUtc.Ticks);
                }
                else if (result.State is not null)
                {
                    _walStates[rel] = result.State;
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private Dictionary<string, Dictionary<string, string>>? LoadKeys(QqAccount account) =>
        ProtectedKeyStore.TryRead(_cacheDir, "qqlocal:" + account.Qq, account.NtDbDir);

    public LockedReader<QqMessageReader> OpenReader() =>
        LockedReader<QqMessageReader>.Acquire(_cacheDir, () => QqLocalReader.Open(_cacheDir));

    public int LookbackDays => _lookbackDays;
}
