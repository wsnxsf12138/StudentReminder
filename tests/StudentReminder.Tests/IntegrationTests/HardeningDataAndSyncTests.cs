using Microsoft.Data.Sqlite;
using StudentReminder.Core;
using StudentReminder.Data;
using StudentReminder.Ingestion;

namespace StudentReminder.Tests.IntegrationTests;

public sealed class HardeningDataAndSyncTests : IAsyncLifetime
{
    private readonly string workDir = Path.Combine(Path.GetTempPath(), "hardening-int-" + Guid.NewGuid().ToString("N"));
    private SqliteMessageRepository repository = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(workDir);
        repository = new SqliteMessageRepository(Path.Combine(workDir, "messages.db"));
        await repository.InitializeAsync();
    }

    public Task DisposeAsync()
    {
        try { Directory.Delete(workDir, recursive: true); }
        catch (IOException) { }
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Repository_EnablesWalModeAndUpdatesRecalledStatusWithoutConflict()
    {
        await using (var conn = new SqliteConnection($"Data Source={Path.Combine(workDir, "messages.db")};Pooling=False"))
        {
            await conn.OpenAsync();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", (await cmd.ExecuteScalarAsync())?.ToString(), StringComparer.OrdinalIgnoreCase);
        }

        var t0 = DateTimeOffset.Parse("2026-11-10T10:00:00+08:00");
        var msg = new NormalizedMessage
        {
            Source = "manual",
            Adapter = "manual",
            AccountId = "synthetic-acc",
            ConversationId = "synthetic-conv",
            ConversationName = "测试群",
            ConversationType = "group",
            MessageId = "m1",
            SenderId = "u1",
            SentAt = t0,
            ReceivedAt = t0,
            Text = "原消息正文"
        };
        var first = await repository.SaveBatchAsync([msg]);
        Assert.Equal(1, first.Added);

        var recalled = await repository.SaveBatchAsync([msg with
        {
            IsRecalled = true,
            OriginEvent = "message.revoke",
            Text = "已撤回一条消息",
            ReceivedAt = t0.AddMinutes(1)
        }]);
        Assert.Equal(1, recalled.Updated);
        Assert.Equal(0, recalled.Conflicts);
        Assert.Equal("recalled", Assert.Single(await repository.ReadRecentAsync()).Status);
    }

    [Fact]
    public async Task SyncStore_MergeConversationsSkipsZeroGroupForQqLocal()
    {
        var qq = new SourceDefinition { Adapter = "qqlocal", AccountAlias = "synthetic-qq" };
        await repository.SaveSourceAsync(qq);
        await repository.MergeConversationsAsync(qq.Id,
        [
            new SourceConversation("0", "伪群聊", "group"),
            new SourceConversation("10001", "正常群聊", "group")
        ]);

        var listed = await repository.ReadConversationsAsync(qq.Id);
        var only = Assert.Single(listed);
        Assert.Equal("10001", only.Id);
    }

    [Fact]
    public async Task AiAnalysisStore_MarkFilteredTransitionsRetryToFiltered()
    {
        var t0 = DateTimeOffset.Parse("2026-11-10T10:00:00+08:00");
        var source = new SourceDefinition { Adapter = "wxlocal", AccountAlias = "synthetic-wx" };
        await repository.SaveSourceAsync(source);
        await repository.MergeConversationsAsync(source.Id, [new SourceConversation("g1", "通知群", "group")]);
        await repository.SelectConversationsAsync(source.Id, ["g1"]);
        await repository.SetSourceEnabledAsync(source.Id, true);
        var activeSource = (await repository.ReadSourcesAsync()).Single(s => s.Id == source.Id);
        await repository.CommitPageAsync(activeSource, "g1", new MessagePage([new NormalizedMessage
        {
            Source = "wechat",
            Adapter = "wxlocal",
            AccountId = "synthetic-wx",
            ConversationId = "g1",
            ConversationName = "通知群",
            ConversationType = "group",
            MessageId = "msg-retry",
            SenderId = "u1",
            SentAt = t0,
            ReceivedAt = t0,
            Text = "明天交作业"
        }], "c1", false));

        var scope = Assert.Single(await repository.ReadAiScopesAsync(), s => s.Adapter == "wxlocal");
        var item = Assert.Single(await repository.ReadAutomaticAsync([scope.Id], t0.AddMinutes(-1), t0.AddMinutes(1), CancellationToken.None));
        var reservation = await repository.ReserveAsync(item, new AiProfile("deepseek", "m"), t0.AddMinutes(-1), t0.AddMinutes(1), TimeZoneInfo.Utc, CancellationToken.None);
        Assert.NotNull(reservation.RequestId);

        await repository.MarkFilteredAsync(item.Message.Id, CancellationToken.None, "local_filtered");
        var history = await repository.ReadAnalysisHistoryAsync(scope, t0.AddMinutes(-5), t0.AddMinutes(5));
        var row = Assert.Single(history.Items);
        Assert.Equal("filtered", row.Status);
        Assert.Equal("local_filtered", row.ErrorCode);
    }

    [Fact]
    public async Task ManualImportService_RejectsReservedAdapters()
    {
        var importer = new ManualImportService(repository);
        var json = """
            [{"source":"wechat","adapter":"wxlocal","account_id":"a","conversation_id":"c","conversation_type":"group","sender_id":"s","sent_at":"2026-11-10T10:00:00+08:00","received_at":"2026-11-10T10:00:00+08:00","text":"hi"}]
            """;
        await Assert.ThrowsAsync<ArgumentException>(() => importer.ImportJsonAsync(json));
    }

    [Fact]
    public async Task DirectReadCache_ClearsReadOnlyFilesAndDetectsUnsafeWalFiles()
    {
        var cacheDir = Path.Combine(workDir, "cache-data");
        var cache = new DirectReadCache(cacheDir);
        Directory.CreateDirectory(cache.WechatDirectory);
        var roFile = Path.Combine(cache.WechatDirectory, "readonly.db");
        await File.WriteAllTextAsync(roFile, "x");
        File.SetAttributes(roFile, FileAttributes.ReadOnly);

        Directory.CreateDirectory(cache.QqDirectory);
        await File.WriteAllTextAsync(Path.Combine(cache.QqDirectory, "messages.db-wal"), "unsafe");

        var result = await cache.ClearAfterPauseAsync(Task.CompletedTask);
        Assert.Equal(CacheRemoval.Removed, result.Wechat);
        Assert.Equal(CacheRemoval.UnsafePath, result.Qq);
        Assert.False(File.Exists(roFile));
    }
}
