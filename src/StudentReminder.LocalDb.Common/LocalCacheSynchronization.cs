using System.Collections.Concurrent;
using System.Threading.Channels;

namespace StudentReminder.LocalDb.Common;

public static class LocalCacheLocks
{
    private static readonly ConcurrentDictionary<string, ReaderWriterLockSlim> Locks =
        new(StringComparer.OrdinalIgnoreCase);

    public static ReaderWriterLockSlim Get(string cacheDir) =>
        Locks.GetOrAdd(Path.TrimEndingDirectorySeparator(Path.GetFullPath(cacheDir)), _ => new ReaderWriterLockSlim(LockRecursionPolicy.NoRecursion));
}

public sealed class LockedReader<TReader>(TReader reader, ReaderWriterLockSlim rwLock) : IDisposable
    where TReader : class, IDisposable
{
    private int _disposed;
    public TReader Reader { get; } = reader;

    public static LockedReader<TReader> Acquire(string cacheDir, Func<TReader> open)
    {
        var rwLock = LocalCacheLocks.Get(cacheDir);
        rwLock.EnterReadLock();
        try
        {
            return new LockedReader<TReader>(open(), rwLock);
        }
        catch
        {
            rwLock.ExitReadLock();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Reader.Dispose(); }
        finally { rwLock.ExitReadLock(); }
    }
}

public static class ResilientWalWatcher
{
    public static async IAsyncEnumerable<bool> WatchAsync(
        string directory,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(4)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        using var watcher = new FileSystemWatcher(directory)
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName,
            IncludeSubdirectories = true,
            InternalBufferSize = 32 * 1024,
            Filter = "*-wal",
        };
        void OnChanged(object sender, FileSystemEventArgs e) => channel.Writer.TryWrite(true);
        void OnError(object sender, ErrorEventArgs e) => channel.Writer.TryComplete(e.GetException());
        watcher.Changed += OnChanged;
        watcher.Created += OnChanged;
        watcher.Error += OnError;
        watcher.EnableRaisingEvents = true;
        try
        {
            await foreach (var item in channel.Reader.ReadAllAsync(cancellationToken))
                yield return item;
        }
        finally
        {
            watcher.EnableRaisingEvents = false;
            watcher.Changed -= OnChanged;
            watcher.Created -= OnChanged;
            watcher.Error -= OnError;
        }
    }
}
