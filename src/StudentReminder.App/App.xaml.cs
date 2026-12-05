using System.IO;
using System.Windows;
using StudentReminder.Data;
using StudentReminder.Ingestion;
using StudentReminder.Core;
using StudentReminder.WxLocal.Adapter;
using StudentReminder.QqLocal.Adapter;

namespace StudentReminder.App;

public partial class App : Application
{
    private SyncCoordinator? coordinator;
    private Mutex? instanceMutex;
    private bool ownsMutex;
    private AppLog? appLog;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            appLog?.Write(Operation.Failure, errorType: args.Exception.GetType().Name);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            appLog?.Write(Operation.Failure, errorType: args.Exception.InnerException?.GetType().Name ?? args.Exception.GetType().Name);
            args.SetObserved();
        };

        try
        {
            var defaultDirectory = DirectReadCache.DefaultDataDirectory;
#if STUDENTREMINDER_TRIAL
            var packageDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(AppContext.BaseDirectory));
            var dataDirectory = Path.Combine(defaultDirectory + "-Trial", SourceKeys.Hash(packageDirectory.ToUpperInvariant()));
#else
            var dataDirectory = defaultDirectory;
#endif
            var startup = e.Args.FirstOrDefault() == "--startup";
            var arguments = startup ? e.Args[1..] : e.Args;
            if (arguments.Length > 0)
            {
                if (arguments.Length != 2 || arguments[0] != "--data-dir")
                {
                    MessageBox.Show("启动参数：[--startup] [--data-dir <本地数据目录>]", "学生事务助理");
                    Shutdown(1);
                    return;
                }
                if (!TryValidateDataDirectory(arguments[1], out dataDirectory))
                {
                    MessageBox.Show("无效的本地数据目录：仅支持本地盘符路径，不支持网络路径、无效字符或符号链接。", "学生事务助理");
                    Shutdown(1);
                    return;
                }
            }
            dataDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));
            appLog = new AppLog(dataDirectory);
            var repository = new SqliteMessageRepository(Path.Combine(dataDirectory, "messages.db"));
            instanceMutex = new Mutex(false, "Local\\StudentReminder-" + SourceKeys.Hash(Path.GetFullPath(dataDirectory).ToUpperInvariant()));
            try { ownsMutex = instanceMutex.WaitOne(0, false); } catch (AbandonedMutexException) { ownsMutex = true; }
            if (!ownsMutex)
            {
                instanceMutex.Dispose(); instanceMutex = null;
                if (!startup) MessageBox.Show("此数据目录已有一个学生事务助理实例正在运行。", "学生事务助理");
                Shutdown(0); return;
            }
            var tokens = new DpapiSourceTokenStore(dataDirectory);
            var cache = new DirectReadCache(dataDirectory);
            var factory = new RoutingSourceAdapterFactory(new WxLocalSourceAdapterFactory(cache), new QqLocalSourceAdapterFactory(cache));
            coordinator = new SyncCoordinator(repository, factory);
            var window = new MainWindow(repository, new ManualImportService(repository), appLog, cache,
                tokens, factory, coordinator, dataDirectory.Equals(defaultDirectory, StringComparison.OrdinalIgnoreCase));
            MainWindow = window;
            if (!startup) window.Show();
            if (!await window.InitializeAsync() && startup) window.Show();
        }
        catch (Exception error)
        {
            appLog?.Write(Operation.Failure, errorType: error.GetType().Name);
            MessageBox.Show("应用启动失败，请检查本地数据目录和访问权限。诊断日志不含消息正文。", "学生事务助理");
            Shutdown(1);
        }
    }

    internal static bool TryValidateDataDirectory(string raw, out string validated)
    {
        validated = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var trimmed = raw.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains("/\\", StringComparison.Ordinal) || trimmed.Contains("\\/", StringComparison.Ordinal))
            return false;
        string full;
        try { full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed)); }
        catch (Exception) { return false; }
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || root.Length < 3 || !char.IsAsciiLetter(root[0]) || root[1] != ':' || root[2] != '\\')
            return false;
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
        if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
            return false;
        validated = full;
        return true;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (coordinator is not null)
        {
            try { Task.Run(() => coordinator.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(5)); }
            catch (Exception error) { appLog?.Write(Operation.Failure, errorType: error.GetType().Name); }
        }
        if (ownsMutex && instanceMutex is not null)
        {
            try { instanceMutex.ReleaseMutex(); }
            catch (ApplicationException) { }
        }
        instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
