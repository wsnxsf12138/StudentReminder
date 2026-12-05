using System.Text.Json;
using StudentReminder.Ingestion;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.WxLocal.Adapter;

/// <summary>Owns the WxLocal cache lifecycle for one source with reader/writer isolation.</summary>
public sealed class WxLocalSyncSession
{
    private readonly int _lookbackDays;
    private readonly string _cacheDir;
    private readonly string _snapshotRoot;
    private Dictionary<string, WxWalState?> _walStates = new(StringComparer.OrdinalIgnoreCase);

    public WxLocalSyncSession(WxAccount account, int lookbackDays, DirectReadCache? cache = null)
    {
        Account = account;
        _lookbackDays = lookbackDays;
        var platformRoot = (cache ?? new DirectReadCache(DirectReadCache.DefaultDataDirectory)).WechatDirectory;
        _cacheDir = Path.Combine(platformRoot, account.Wxid);
        _snapshotRoot = Path.Combine(platformRoot, ".snapshots");
    }

    public string CacheDir => _cacheDir;
    private string WalCursorPath => Path.Combine(_cacheDir, "wal-cursor.json");
    public WxAccount Account { get; }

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
                if (keys is null || HasNewDbShards(account.DbStorage, keys))
                {
                    WxLocalReader.Refresh(account, _cacheDir, snapshotRoot: _snapshotRoot);
                    _walStates = new Dictionary<string, WxWalState?>(StringComparer.OrdinalIgnoreCase);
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
        catch (WxDecryptException) { throw new SourceFailureException("database_not_ready"); }
        catch (InvalidDataException) { throw new SourceFailureException("database_not_ready"); }
        catch (IOException) { throw new SourceFailureException("backoff"); }
        catch (UnauthorizedAccessException) { throw new SourceFailureException("database_not_ready"); }
    }

    private static bool HasNewDbShards(string dbStorage, IReadOnlyDictionary<string, Dictionary<string, string>> keys)
    {
        foreach (var file in SafePathGuard.EnumerateSafeFiles(dbStorage, "*.db"))
        {
            try
            {
                if (new FileInfo(file).Length < WxConstants.PageSz) continue;
                var rel = Path.GetRelativePath(dbStorage, file);
                if (!keys.ContainsKey(rel)) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return false;
    }

    private void LoadWalStates()
    {
        _walStates = new Dictionary<string, WxWalState?>(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(WalCursorPath)) return;
        try
        {
            var loaded = JsonSerializer.Deserialize<Dictionary<string, WxWalState?>>(File.ReadAllText(WalCursorPath));
            if (loaded is not null) _walStates = new Dictionary<string, WxWalState?>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException) { }
    }

    private void SaveWalStates() =>
        File.WriteAllText(WalCursorPath, JsonSerializer.Serialize(_walStates));

    private void ApplyWalDeltas(WxAccount account, Dictionary<string, Dictionary<string, string>> keys)
    {
        var tempDir = Path.Combine(_snapshotRoot, Guid.NewGuid().ToString("N"));
        SafePathGuard.CreateProtectedDirectory(tempDir);
        try
        {
            foreach (var (rel, info) in keys)
            {
                if (!info.TryGetValue("enc_key", out var keyHex)) continue;
                var src = SafePathGuard.ResolveContainedPath(account.DbStorage, rel);
                var shadow = SafePathGuard.ResolveContainedPath(_cacheDir, rel);
                if (!File.Exists(src) || !File.Exists(shadow)) continue;
                var encKey = Convert.FromHexString(keyHex);
                byte[]? dbSalt = info.TryGetValue("salt", out var saltHex) ? Convert.FromHexString(saltHex) : null;
                var wal = src + "-wal";
                var state = _walStates.TryGetValue(rel, out var existing) ? existing : null;
                var result = WxDbDecryptor.ApplyWalDelta(shadow, wal, encKey, state, mainDbPath: src, dbSalt: dbSalt);
                if (result.Status == WxWalDeltaStatus.NeedsFullRefresh)
                {
                    var snap = WxDbDecryptor.Snapshot(src, tempDir);
                    WxDbDecryptor.DecryptFile(snap, shadow, encKey);
                    var mainInfo = new FileInfo(src);
                    _walStates[rel] = new WxWalState(0, 0, 0, mainInfo.Length, mainInfo.LastWriteTimeUtc.Ticks);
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

    private Dictionary<string, Dictionary<string, string>>? LoadKeys(WxAccount account) =>
        ProtectedKeyStore.TryRead(_cacheDir, "wxlocal:" + account.Wxid, account.DbStorage);

    public LockedReader<WxMessageReader> OpenReader() =>
        LockedReader<WxMessageReader>.Acquire(_cacheDir, () => new WxMessageReader(_cacheDir, Account.Wxid));

    public int LookbackDays => _lookbackDays;
}
