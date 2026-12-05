using StudentReminder.LocalDb.Common;

namespace StudentReminder.WxLocal;

public sealed record WxLocalEnvironment(
    string? InstallPath, string? XwechatRoot, IReadOnlyList<WxAccount> Accounts,
    IReadOnlyList<string> LoggedInWxids, IReadOnlyList<(int Pid, long WorkingSetBytes)> RunningProcesses);

/// <summary>One-stop facade over the WeChat 4.x local reading pipeline.</summary>
public sealed class WxLocalReader
{
    public static WxLocalEnvironment Describe()
    {
        var processes = new List<(int, long)>();
        foreach (var process in System.Diagnostics.Process.GetProcessesByName("weixin"))
        {
            using (process)
            {
                try { processes.Add((process.Id, process.WorkingSet64)); }
                catch (System.ComponentModel.Win32Exception) { processes.Add((process.Id, 0)); }
            }
        }
        processes.Sort((left, right) => right.Item2.CompareTo(left.Item2));
        return new(WxPaths.GetInstallPath(), WxPaths.GetXwechatRoot(), WxPaths.ListAccountDirs(),
            WxPaths.ListLoggedInWxids(), processes);
    }

    public static WxDecryptStats Refresh(WxAccount account, string cacheDir, TextWriter? progress = null,
        string? snapshotRoot = null)
    {
        progress?.WriteLine($"[1/3] 收集 {account.DbStorage} 下的加密库 ...");
        var extractor = new WxKeyExtractor(account.DbStorage);
        extractor.Collect();
        progress?.WriteLine("[2/3] 从 Weixin.exe 进程内存提取密钥（需要微信已登录）...");
        extractor.Extract();
        if (extractor.Keys.Count == 0)
            throw new WxDecryptException("没有提取到任何密钥。请确认微信已登录并以管理员身份运行。");
        progress?.WriteLine($"      已解析 {extractor.Keys.Count} 个 salt 的密钥");
        var payload = extractor.ResultPayload();
        ProtectedKeyStore.Write(cacheDir, "wxlocal:" + account.Wxid, payload, account.DbStorage);
        progress?.WriteLine($"      密钥清单已安全写入 {Path.Combine(cacheDir, ProtectedKeyStore.ProtectedFileName)}");
        progress?.WriteLine("[3/3] 解密数据库（含 WAL 增量）...");
        return WxDbDecryptor.DecryptAll(payload, account.DbStorage, cacheDir, progress, snapshotRoot);
    }

    public static WxDecryptStats DecryptOnly(WxAccount account, string cacheDir, TextWriter? progress = null)
    {
        var keys = ProtectedKeyStore.TryRead(cacheDir, "wxlocal:" + account.Wxid, account.DbStorage)
            ?? throw new WxDecryptException($"找不到已保存的密钥清单，请先执行密钥提取。");
        return WxDbDecryptor.DecryptAll(keys, account.DbStorage, cacheDir, progress);
    }

    public static WxMessageReader Open(string cacheDir, string wxid = "") => new(cacheDir, wxid);
}
