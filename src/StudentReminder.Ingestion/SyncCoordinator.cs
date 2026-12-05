using System.Collections.Concurrent;
using System.Data.Common;
using StudentReminder.Core;

namespace StudentReminder.Ingestion;

public interface ISourceAdapterFactory
{
    Task<IDataSourceAdapter> CreateAsync(SourceDefinition source, CancellationToken cancellationToken = default);
}

/// <summary>Explicit starts only. Each successful page is checkpointed with its messages.</summary>
public sealed class SyncCoordinator(ISyncStore store, ISourceAdapterFactory factory) : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Worker> workers = new(StringComparer.Ordinal);
    private readonly Lock workersLock = new();
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private bool disposed;

    public async Task<ImportResult> RunOnceAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var gate = gates.GetOrAdd(sourceId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var source = (await store.ReadSourcesAsync(cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(row => row.Id == sourceId);
            if (source is null || !source.Enabled) return new(0, 0, 0, 0);
            var selected = (await store.ReadConversationsAsync(sourceId, cancellationToken).ConfigureAwait(false))
                .Where(row => row.Selected).ToArray();
            if (selected.Length == 0) return new(0, 0, 0, 0);
            using var adapter = await factory.CreateAsync(source, cancellationToken).ConfigureAwait(false);
            var health = await adapter.HealthAsync(cancellationToken).ConfigureAwait(false);
            if (!health.Available) throw new SourceFailureException(health.StatusCode);
            var total = new ImportResult(0, 0, 0, 0);
            foreach (var conversation in selected)
            {
                var cursor = await store.ReadCursorAsync(sourceId, conversation.Id, cancellationToken).ConfigureAwait(false);
                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                if (cursor is not null) seenCursors.Add(cursor);
                for (var pageNumber = 0; pageNumber < 200; pageNumber++)
                {
                    var page = await adapter.FetchMessagesAsync(conversation.Id, cursor, 200, cancellationToken).ConfigureAwait(false);
                    if (page.HasMore && (page.NextCursor is null || !seenCursors.Add(page.NextCursor)))
                        throw new SourceFailureException("protocol_error");
                    // The selected metadata, not an event payload, determines which authorized conversation is saved.
                    page = page with { Messages = page.Messages.Select(message => message with
                    { ConversationName = conversation.Name, ConversationType = conversation.Type }).ToArray() };
                    var result = await store.CommitPageAsync(source, conversation.Id, page, cancellationToken).ConfigureAwait(false);
                    total = new(total.Added + result.Added, total.Duplicates + result.Duplicates,
                        total.Updated + result.Updated, total.Conflicts + result.Conflicts);
                    if (!page.HasMore) break;
                    cursor = page.NextCursor;
                }
            }
            return total;
        }
        catch (SourceFailureException exception)
        {
            await store.SetHealthAsync(sourceId, exception.Code, false, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally { gate.Release(); }
    }

    public async Task StartAsync(string sourceId, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        await lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (workersLock)
            {
                if (workers.TryGetValue(sourceId, out var existing))
                {
                    if (!existing.Task.IsCompleted) return;
                    workers.Remove(sourceId);
                    existing.Cancellation.Dispose();
                    existing.Wake.Dispose();
                }
            }
            var source = (await store.ReadSourcesAsync(cancellationToken).ConfigureAwait(false))
                .SingleOrDefault(row => row.Id == sourceId);
            if (source is null || !source.Enabled) return;
            if (!(await store.ReadConversationsAsync(sourceId, cancellationToken).ConfigureAwait(false)).Any(row => row.Selected)) return;
            var worker = new Worker();
            lock (workersLock)
            {
                workers.Add(sourceId, worker);
            }
            worker.Task = Task.Run(() => WorkAsync(source, worker));
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAsync(string sourceId)
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            Worker? worker;
            lock (workersLock)
            {
                workers.Remove(sourceId, out worker);
            }
            if (worker is not null) await StopWorkerAsync(worker).ConfigureAwait(false);
        }
        finally { lifecycle.Release(); }
    }

    public async Task StopAllAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try { await StopWorkersAsync().ConfigureAwait(false); }
        finally { lifecycle.Release(); }
    }

    private async Task StopWorkersAsync()
    {
        Worker[] active;
        lock (workersLock)
        {
            active = workers.Values.ToArray();
            workers.Clear();
        }
        await Task.WhenAll(active.Select(StopWorkerAsync)).ConfigureAwait(false);
    }

    private static async Task StopWorkerAsync(Worker worker)
    {
        try { await worker.Cancellation.CancelAsync().ConfigureAwait(false); }
        finally
        {
            try { await worker.Task.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            finally { worker.Cancellation.Dispose(); worker.Wake.Dispose(); }
        }
    }

    private async Task WorkAsync(SourceDefinition source, Worker worker)
    {
        var cancellationToken = worker.Cancellation.Token;
        try
        {
            // Subscribe independently, then pull. Reconnect wakes the pull loop even if no event was delivered.
            var polling = PollAsync(source, worker);
            if (!source.UsePush) { await polling.ConfigureAwait(false); return; }
            var subscription = StreamAsync(source, worker);
            try { await await Task.WhenAny(subscription, polling).ConfigureAwait(false); }
            finally
            {
                await worker.Cancellation.CancelAsync().ConfigureAwait(false);
                try { await Task.WhenAll(subscription, polling).ConfigureAwait(false); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (SourceFailureException exception)
        {
            await store.SetHealthAsync(source.Id, exception.Code, false, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await store.SetHealthAsync(source.Id, "error", false, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            var removedSelf = false;
            lock (workersLock)
            {
                if (workers.TryGetValue(source.Id, out var current) && ReferenceEquals(current, worker))
                {
                    workers.Remove(source.Id);
                    removedSelf = true;
                }
            }
            if (removedSelf)
            {
                worker.Cancellation.Dispose();
                worker.Wake.Dispose();
            }
        }
    }

    private async Task PollAsync(SourceDefinition source, Worker worker)
    {
        var token = worker.Cancellation.Token;
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var current = (await store.ReadSourcesAsync(token).ConfigureAwait(false)).SingleOrDefault(row => row.Id == source.Id);
                if (current is null || !current.Enabled || current.Revision != source.Revision) return;
                await RunOnceAsync(source.Id, token).ConfigureAwait(false);
                failures = 0;
                if (worker.UnresolvedRecall) await store.SetHealthAsync(source.Id, "recall_unresolved", false, token).ConfigureAwait(false);
                await worker.Wake.WaitAsync(TimeSpan.FromSeconds(source.PollSeconds), token).ConfigureAwait(false);
            }
            catch (SourceFailureException exception)
            {
                if (exception.Code is "missing_token" or "unauthorized" or "license_invalid" or "account_changed") return;
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures++, 6))), token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is DbException or IOException or TimeoutException)
            {
                await store.SetHealthAsync(source.Id, "backoff", false, CancellationToken.None).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures++, 6))), token).ConfigureAwait(false);
            }
        }
    }

    private async Task StreamAsync(SourceDefinition source, Worker worker)
    {
        var token = worker.Cancellation.Token;
        var selected = (await store.ReadConversationsAsync(source.Id, token).ConfigureAwait(false))
            .Where(row => row.Selected).Select(row => row.Id).ToArray();
        if (selected.Length == 0) return;
        var selectedSet = selected.ToHashSet(StringComparer.Ordinal);
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var adapter = await factory.CreateAsync(source, token).ConfigureAwait(false);
                Wake(worker);
                await foreach (var notification in adapter.SubscribeAsync(selected, token).ConfigureAwait(false))
                {
                    failures = 0;
                    if (notification.Kind == "message.revoke" && notification.ConversationId is { } conversationId &&
                        selectedSet.Contains(conversationId))
                    {
                        if (notification.ReliableMessageId && notification.MessageId is { Length: > 0 } messageId)
                            await store.RecallAsync(source, conversationId, messageId, token).ConfigureAwait(false);
                        else
                        {
                            worker.UnresolvedRecall = true;
                            await store.SetHealthAsync(source.Id, "recall_unresolved", false, token).ConfigureAwait(false);
                        }
                    }
                    Wake(worker);
                }
                await store.SetHealthAsync(source.Id, "backoff", false, token).ConfigureAwait(false);
            }
            catch (SourceFailureException exception)
            {
                await store.SetHealthAsync(source.Id, exception.Code, false, token).ConfigureAwait(false);
                if (exception.Code is "missing_token" or "unauthorized" or "license_invalid" or "account_changed") return;
            }
            catch (Exception error) when (error is IOException or TimeoutException)
            {
                await store.SetHealthAsync(source.Id, "backoff", false, token).ConfigureAwait(false);
            }
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(failures++, 6))), token).ConfigureAwait(false);
        }
    }

    private static void Wake(Worker worker)
    {
        try { worker.Wake.Release(); } catch (SemaphoreFullException) { }
    }

    private sealed class Worker
    {
        public CancellationTokenSource Cancellation { get; } = new();
        public SemaphoreSlim Wake { get; } = new(0, 1);
        public Task Task { get; set; } = Task.CompletedTask;
        public volatile bool UnresolvedRecall;
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await StopWorkersAsync().ConfigureAwait(false);
        }
        finally
        {
            lifecycle.Release();
            lifecycle.Dispose();
            foreach (var gate in gates.Values) gate.Dispose();
        }
    }
}
