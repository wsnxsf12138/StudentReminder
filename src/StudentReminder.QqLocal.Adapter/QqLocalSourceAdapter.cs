using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using StudentReminder.Core;
using StudentReminder.Ingestion;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.QqLocal.Adapter;

public sealed class QqLocalSourceAdapter : IDataSourceAdapter
{
    private readonly SourceDefinition source;
    private readonly QqLocalSyncSession? session;
    private readonly bool accountMismatch;

    public QqLocalSourceAdapter(SourceDefinition source, DirectReadCache? cache = null)
    {
        source.Validate();
        this.source = source;
        var accounts = QqPaths.ListAccounts();
        if (accounts.Count == 0) return;

        QqAccount? selected = null;
        if (source.ProviderAccount is { } binding)
        {
            selected = accounts.FirstOrDefault(account => ProviderAccount(account) == binding);
            if (selected is null)
            {
                accountMismatch = true;
                return;
            }
        }
        else
        {
            selected = accounts[0];
        }
        session = new QqLocalSyncSession(selected, source.LookbackDays, cache);
    }

    public string AdapterId => "qqlocal";
    public bool SupportsSubscription => true;

    public Task<SourceHealth> HealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var provider = ProviderAccount(RequireSession().Account);
            var processes = Process.GetProcessesByName("QQ");
            foreach (var process in processes) process.Dispose();
            if (processes.Length == 0)
                return Task.FromResult(new SourceHealth(false, "offline", DateTimeOffset.UtcNow, provider));
            return Task.FromResult(new SourceHealth(true, "ok", DateTimeOffset.UtcNow, provider));
        }
        catch (SourceFailureException error)
        {
            return Task.FromResult(new SourceHealth(false, error.Code, DateTimeOffset.UtcNow));
        }
    }

    public async Task<IReadOnlyList<SourceConversation>> ListConversationsAsync(CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var currentSession = RequireSession();
            currentSession.EnsureRefreshed();
            using var handle = currentSession.OpenReader();
            return (IReadOnlyList<SourceConversation>)handle.Reader.ListConversations()
                .Select(conversation => new SourceConversation(conversation.Id, conversation.Name, conversation.Type))
                .ToArray();
        }, cancellationToken);
    }

    public async Task<MessagePage> FetchMessagesAsync(string conversationId, string? cursor, int limit,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            var currentSession = RequireSession();
            currentSession.EnsureRefreshed();
            QqCursor? position = null;
            if (cursor is not null)
            {
                try { position = JsonSerializer.Deserialize<QqCursor>(cursor); }
                catch (JsonException) { throw new SourceFailureException("protocol_error"); }
                if (position is null || position.RowId < 0)
                    throw new SourceFailureException("protocol_error");
            }

            using var handle = currentSession.OpenReader();
            var reader = handle.Reader;
            var now = DateTimeOffset.UtcNow;
            var group = reader.IsGroup(conversationId)
                ?? throw new SourceFailureException("protocol_error");
            IReadOnlyList<QqMessage> rows = position is null
                ? reader.ReadMessages(conversationId, group, now.AddDays(-source.LookbackDays).ToUnixTimeSeconds())
                : reader.ReadMessagesAfter(conversationId, group, position.RowId);

            var conversationName = reader.GetConversationName(conversationId, group);
            var messages = new List<NormalizedMessage>();
            var last = position;
            var processed = 0;
            foreach (var message in rows)
            {
                processed++;
                last = new QqCursor(message.RowId);
                if (message.Kind != "text" || string.IsNullOrWhiteSpace(message.Text)) continue;
                messages.Add(QqMessageMapper.Map(message, source.AccountAlias, conversationId, conversationName, group, now));
                if (messages.Count >= limit) break;
            }

            var hasMore = processed < rows.Count;
            var next = last is null ? null : JsonSerializer.Serialize(last);
            return new MessagePage(messages, next, hasMore);
        }, cancellationToken);
    }

    public async IAsyncEnumerable<SourceNotification> SubscribeAsync(IReadOnlyList<string> conversationIds,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var account = RequireSession().Account;
        await foreach (var _ in ResilientWalWatcher.WatchAsync(account.NtDbDir, cancellationToken))
            yield return new SourceNotification("message.new", null, null);
    }

    private static string ProviderAccount(QqAccount account) =>
        SourceKeys.Hash("qqlocal-account", account.Qq);

    private QqLocalSyncSession RequireSession()
    {
        if (accountMismatch) throw new SourceFailureException("account_changed");
        if (session is null) throw new SourceFailureException("database_not_ready");
        if (source.ProviderAccount is { } binding && binding != ProviderAccount(session.Account))
            throw new SourceFailureException("account_changed");
        return session;
    }

    public void Dispose() { }

    private sealed record QqCursor(long RowId);
}
