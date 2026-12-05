using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using StudentReminder.Core;
using StudentReminder.Ingestion;
using StudentReminder.LocalDb.Common;

namespace StudentReminder.WxLocal.Adapter;

public sealed class WxLocalSourceAdapter : IDataSourceAdapter
{
    private readonly SourceDefinition source;
    private readonly WxLocalSyncSession? session;
    private readonly bool accountMismatch;

    public WxLocalSourceAdapter(SourceDefinition source, DirectReadCache? cache = null)
    {
        source.Validate();
        this.source = source;
        var accounts = WxPaths.ListAccountDirs();
        if (accounts.Count == 0) return;

        WxAccount? selected = null;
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
        session = new WxLocalSyncSession(selected, source.LookbackDays, cache);
    }

    public string AdapterId => "wxlocal";
    public bool SupportsSubscription => true;

    public Task<SourceHealth> HealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var provider = ProviderAccount(RequireSession().Account);
            var processes = Process.GetProcessesByName("Weixin");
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
            return (IReadOnlyList<SourceConversation>)handle.Reader.ListSessions()
                .Select(s => new SourceConversation(s.Username, s.Display, s.IsGroup ? "group" : "private"))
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
            WxCursor? position = null;
            if (cursor is not null)
            {
                try { position = JsonSerializer.Deserialize<WxCursor>(cursor); }
                catch (JsonException) { throw new SourceFailureException("protocol_error"); }
                if (position is null || position.SortSeq < 0 || position.LocalId < 0)
                    throw new SourceFailureException("protocol_error");
            }

            using var handle = currentSession.OpenReader();
            var reader = handle.Reader;
            var now = DateTimeOffset.UtcNow;
            IReadOnlyList<WxMessage> rows = position is null
                ? reader.ReadMessages(conversationId, now.AddDays(-source.LookbackDays).ToUnixTimeSeconds())
                : reader.ReadMessagesAfter(conversationId, position.SortSeq, position.LocalId);

            var conversationName = reader.GetSessionDisplay(conversationId);
            var messages = new List<NormalizedMessage>();
            var last = position;
            var processed = 0;
            foreach (var message in rows)
            {
                processed++;
                last = new WxCursor(message.SortSeq, message.LocalId);
                if (message.Kind != "text" || string.IsNullOrWhiteSpace(message.Text)) continue;
                messages.Add(WxMessageMapper.Map(message, source.AccountAlias, conversationId, now, conversationName));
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
        await foreach (var _ in ResilientWalWatcher.WatchAsync(account.DbStorage, cancellationToken))
            yield return new SourceNotification("message.new", null, null);
    }

    private static string ProviderAccount(WxAccount account) =>
        SourceKeys.Hash("wxlocal-account", account.DirName);

    private WxLocalSyncSession RequireSession()
    {
        if (accountMismatch) throw new SourceFailureException("account_changed");
        if (session is null) throw new SourceFailureException("database_not_ready");
        if (source.ProviderAccount is { } binding && binding != ProviderAccount(session.Account))
            throw new SourceFailureException("account_changed");
        return session;
    }

    public void Dispose() { }

    private sealed record WxCursor(long SortSeq, long LocalId);
}
