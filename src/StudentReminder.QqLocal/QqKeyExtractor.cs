using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal;

public sealed record QqKeyResult(IReadOnlyDictionary<string, string> Keys, string Report);

public sealed class QqKeyExtractor
{
    private sealed record DbItem(string Rel, string Path, string SaltHex, byte[] Page1);

    private readonly string _ntDbDir;
    private readonly List<DbItem> _dbFiles = [];
    private readonly Dictionary<string, List<DbItem>> _saltIndex = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
    private readonly List<string> _log = [];

    public QqKeyExtractor(string ntDbDir)
    {
        if (!SafePathGuard.IsSafeLocalDirectory(ntDbDir))
            throw new ArgumentException($"nt_db 目录无效或不存在：{ntDbDir}");
        _ntDbDir = ntDbDir;
    }

    public IReadOnlyDictionary<string, string> Keys => _keys;
    public string Log => string.Join(Environment.NewLine, _log);

    public int Collect()
    {
        foreach (var path in SafePathGuard.EnumerateSafeFiles(_ntDbDir, "*.db"))
        {
            try
            {
                if (new FileInfo(path).Length < QqConstants.HeaderSz + QqConstants.PageSz) continue;
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                var page1 = new byte[QqConstants.PageSz];
                file.Position = QqConstants.HeaderSz;
                if (file.Read(page1) < QqConstants.PageSz) continue;
                var saltHex = Convert.ToHexString(page1, 0, QqConstants.SaltSz).ToLowerInvariant();
                var item = new DbItem(Path.GetRelativePath(_ntDbDir, path), path, saltHex, page1);
                _dbFiles.Add(item);
                if (!_saltIndex.TryGetValue(saltHex, out var list)) _saltIndex[saltHex] = list = [];
                list.Add(item);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        _log.Add($"共发现 {_dbFiles.Count} 个加密数据库，{_saltIndex.Count} 个不同 salt");
        return _dbFiles.Count;
    }

    public int TryKey(string keyHex, string? saltHint)
    {
        List<string> targets;
        if (saltHint is not null && _saltIndex.ContainsKey(saltHint))
        {
            if (_keys.ContainsKey(saltHint)) return 0;
            targets = [saltHint];
        }
        else
        {
            targets = [.. _saltIndex.Keys.Where(salt => !_keys.ContainsKey(salt))];
        }
        byte[] key;
        try { key = Convert.FromHexString(keyHex); }
        catch (FormatException) { return 0; }
        if (!QqCrypto.LooksLikeKey(key)) return 0;
        var hits = 0;
        foreach (var salt in targets)
        {
            var page1 = _saltIndex[salt][0].Page1;
            if (QqCrypto.VerifyEncKey(key, page1))
            {
                _keys[salt] = keyHex.ToLowerInvariant();
                hits++;
            }
        }
        return hits;
    }

    private const string PreLoginKey = "BD156D6710D54D8782F4";

    public int TryPassphrase(string passphrase) => TryPassphrase(Encoding.ASCII.GetBytes(passphrase));

    private int TryPassphrase(byte[] bytes)
    {
        if (bytes.Length == 0) return 0;
        var hits = 0;
        foreach (var salt in _saltIndex.Keys.Where(salt => !_keys.ContainsKey(salt)).ToList())
        {
            var page1 = _saltIndex[salt][0].Page1;
            var derived = QqCrypto.DeriveEncKey(bytes, page1.AsSpan(0, QqConstants.SaltSz).ToArray());
            if (QqCrypto.VerifyEncKey(derived, page1))
            {
                _keys[salt] = Convert.ToHexString(derived).ToLowerInvariant();
                hits++;
            }
        }
        return hits;
    }

    public int ScanProcess(int pid)
    {
        using var memory = SafeProcessMemory.Open(pid, "QQ.exe");
        if (memory is null)
        {
            _log.Add($"OpenProcess 失败（PID={pid}），请尝试以管理员身份运行");
            return 0;
        }
        var remaining = _saltIndex.Keys.Where(salt => !_keys.ContainsKey(salt)).ToList();
        var hits = 0;
        long total = 0;
        foreach (var (_, data) in memory.ReadChunks(overlap: 100))
        {
            total += data.Length;
            if (remaining.Count == 0) break;
            for (var i = 0; i < remaining.Count;)
            {
                var salt = remaining[i];
                var resolved = false;
                foreach (var keyHex in SearchKeysForSalt(data, salt))
                {
                    var keyHits = TryKey(keyHex, salt);
                    if (keyHits > 0)
                    {
                        hits += keyHits;
                        resolved = true;
                        break;
                    }
                }
                if (resolved || _keys.ContainsKey(salt))
                    remaining.RemoveAt(i);
                else
                    i++;
            }
        }
        _log.Add($"  扫描 {total / 1048576} MB");
        return hits;
    }

    private static List<string> SearchKeysForSalt(ReadOnlySpan<byte> data, string saltHex)
    {
        var candidates = new List<string>();
        var lower = Encoding.ASCII.GetBytes(saltHex);
        var upper = Encoding.ASCII.GetBytes(saltHex.ToUpperInvariant());
        foreach (var needle in new[] { lower, upper })
        {
            var off = 0;
            while (off + needle.Length <= data.Length)
            {
                var found = data[off..].IndexOf(needle);
                if (found < 0) break;
                var idx = off + found;
                if (idx >= 66 && idx + 33 <= data.Length &&
                    (data[idx - 66] == (byte)'x' || data[idx - 66] == (byte)'X') &&
                    data[idx - 65] == (byte)'\'' && data[idx + 32] == (byte)'\'')
                {
                    var allHex = true;
                    for (var j = idx - 64; j < idx; j++)
                        if (!IsHex(data[j])) { allHex = false; break; }
                    if (allHex)
                    {
                        var candidate = Encoding.ASCII.GetString(data.Slice(idx - 64, 64)).ToLowerInvariant();
                        if (!candidates.Contains(candidate, StringComparer.Ordinal))
                            candidates.Add(candidate);
                    }
                }
                off = idx + 1;
            }
        }
        return candidates;
    }

    private static bool IsHex(byte value) =>
        value is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    public QqKeyResult Extract(string? passphrase = null)
    {
        if (_dbFiles.Count == 0) Collect();
        if (_saltIndex.Count == 0)
            throw new InvalidOperationException("未在 nt_db 中发现任何加密数据库。");
        var processes = new List<(int Pid, long WorkingSet)>();
        foreach (var process in Process.GetProcessesByName("QQ"))
        {
            using (process)
            {
                long workingSet;
                try { workingSet = process.WorkingSet64; }
                catch (Win32Exception) { workingSet = 0; }
                processes.Add((process.Id, workingSet));
            }
        }
        processes.Sort((left, right) => right.WorkingSet.CompareTo(left.WorkingSet));
        if (processes.Count == 0)
            throw new InvalidOperationException("未检测到 QQ 进程，请先启动并登录 QQ。");
        _log.Add($"检测到 {processes.Count} 个 QQ.exe 进程");

        using var debugPrivilege = ScopedDebugPrivilege.Acquire();
        foreach (var (pid, _) in processes)
        {
            if (_keys.Count == _saltIndex.Count) break;
            _log.Add($"扫描进程 PID={pid} ...");
            var hits = ScanProcess(pid);
            _log.Add($"  命中 {hits} 个密钥（已解析 {_keys.Count}/{_saltIndex.Count}）");
        }
        if (_keys.Count != _saltIndex.Count && !string.IsNullOrEmpty(passphrase))
        {
            _log.Add("尝试手动口令派生 ...");
            var hits = TryPassphrase(passphrase);
            _log.Add($"  口令派生命中 {hits}");
        }
        if (_keys.Count != _saltIndex.Count)
        {
            _log.Add("尝试固定预登录密钥（全局库）...");
            var hits = TryPassphrase(Encoding.ASCII.GetBytes(PreLoginKey));
            _log.Add($"  预登录密钥命中 {hits}");
        }
        return new(_keys, Log);
    }

    public Dictionary<string, Dictionary<string, string>> ResultPayload()
    {
        var payload = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in _dbFiles)
            if (_keys.TryGetValue(item.SaltHex, out var keyHex))
                payload[item.Rel] = new Dictionary<string, string>
                {
                    ["enc_key"] = keyHex,
                    ["salt"] = item.SaltHex,
                };
        return payload;
    }
}
