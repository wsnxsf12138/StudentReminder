using System.Threading.Channels;
using StudentReminder.Core;

namespace StudentReminder.AI;

public sealed record AiPreview(AiWorkItem Work, string OutboundText)
{
    public static AiPreview Create(AiWorkItem item) => new(item, AnalysisText.Prepare(item.Message.Text));
}

public sealed record AiJointPreview(AiPreview Anchor, IReadOnlyList<AiWorkItem> Related, AiInput Input)
{
    public static AiJointPreview Create(IReadOnlyList<AiPreview> previews, TimeZoneInfo zone)
    {
        if (previews.Count is < 2 or > AnalysisContext.MaxMessages)
            throw new ArgumentException("请选择同一会话的 2～4 条消息。");
        var ordered = previews.OrderByDescending(row => row.Work.Message.Message.SentAt)
            .ThenByDescending(row => row.Work.Message.Id, StringComparer.Ordinal).ToArray();
        var anchor = ordered.FirstOrDefault(row => row.Work.Status is not ("empty" or "extracted")) ??
            throw new ArgumentException("至少选择一条还没有提取结果的消息。");
        var related = ordered.Where(row => !ReferenceEquals(row, anchor)).Select(row => row.Work).ToArray();
        return new(anchor, related, AnalysisContext.Create(anchor.Work, related, zone));
    }
}

public enum AiAnalysisStage { Idle, LocalScreening, BatchQueue, Waiting, CloudExtraction, Saving }

public sealed record AiAnalysisProgress(string Status, AiAnalysisStage Stage = AiAnalysisStage.Idle,
    DateTimeOffset? ResumeAt = null, int Processed = 0, int? Total = null);

public sealed class AiAnalysisRunner(IAiAnalysisStore store, IAiProvider provider, TimeProvider? clock = null,
    ILocalTriage? localTriage = null)
{
    private const int QueueCapacity = 60;
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private int running;
    private (string Key, LocalTriageDecision Decision)? lastDecision;

    public Task RunAutomaticAsync(AiProfile profile, string key, IReadOnlyList<string> scopes, DateTimeOffset since,
        TimeZoneInfo zone, IProgress<AiAnalysisProgress>? progress, CancellationToken ct, string? localModelPath = null,
        CloudBatchSettings? batch = null) =>
        RunExclusiveAsync(profile, key, () =>
            RunAutomaticCoreAsync(profile, key, scopes, since, zone, progress, ct, localModelPath, batch));

    private async Task RunAutomaticCoreAsync(AiProfile profile, string key, IReadOnlyList<string> scopes,
        DateTimeOffset since, TimeZoneInfo zone, IProgress<AiAnalysisProgress>? progress, CancellationToken ct,
        string? localModelPath, CloudBatchSettings? batch)
    {
        if (scopes.Count == 0) throw new ArgumentException("请至少选择一个要分析的本地直读会话。");
        var scopeIds = scopes.Distinct(StringComparer.Ordinal).ToArray();
        var arrivals = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Wake() => arrivals.Writer.TryWrite(true);
        store.AutomaticWorkAvailable += Wake;
        try
        {
            if (batch is not null)
            {
                batch.Validate();
                if (localModelPath is null || provider is not IAiBatchProvider batchProvider)
                    throw new ArgumentException("分批提交需要启用本地初筛并配置兼容的云服务。");
                await RunBatchedAsync(batchProvider, profile, key, scopeIds, since, zone, localModelPath, batch,
                    arrivals.Reader, progress, ct)
                    .ConfigureAwait(false);
                return;
            }
            progress?.Report(new("自动分析已开启，等待授权会话的新消息。"));
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var work = await store.ReadAutomaticAsync(scopeIds, since, time.GetUtcNow(), ct).ConfigureAwait(false);
                DateTimeOffset? next = null;
                var dailyLimit = false;
                foreach (var item in work)
                {
                    var outcome = await ProcessAsync(AiPreview.Create(item), profile, key, since, zone, progress, ct,
                        localModelPath).ConfigureAwait(false);
                    if (outcome.DailyLimit || outcome.Throttled || outcome.TransientStop)
                    {
                        next = outcome.AvailableAt;
                        dailyLimit = outcome.DailyLimit;
                        break;
                    }
                }
                if (dailyLimit && next is { } resetAt)
                {
                    await WaitUntilAsync(resetAt, ct).ConfigureAwait(false);
                    continue;
                }
                var poll = time.GetUtcNow().AddSeconds(next is null ? 3 : 60);
                if (next is { } wake)
                    await WaitUntilAsync(wake < poll ? wake : poll, ct).ConfigureAwait(false);
                else
                    await WaitForWorkAsync(arrivals.Reader, poll, ct).ConfigureAwait(false);
            }
        }
        finally { store.AutomaticWorkAvailable -= Wake; }
    }

    private async Task RunBatchedAsync(IAiBatchProvider batchProvider, AiProfile profile, string key,
        IReadOnlyList<string> scopeIds, DateTimeOffset since, TimeZoneInfo zone, string modelPath, CloudBatchSettings settings,
        ChannelReader<bool> arrivals, IProgress<AiAnalysisProgress>? progress, CancellationToken ct)
    {
        var queued = new List<QueuedJob>();
        (DateTimeOffset At, bool DailyLimit)? serviceWait = null;
        progress?.Report(new("自动分析已开启，等待授权会话的新消息。"));
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            if (serviceWait is { DailyLimit: true } limitWait && limitWait.At > now)
            {
                progress?.Report(new($"已达到今天的 {AiLimits.DailyRequests} 次提取上限。", AiAnalysisStage.Waiting, limitWait.At));
                await WaitUntilAsync(limitWait.At, ct).ConfigureAwait(false);
                serviceWait = null;
                continue;
            }
            if (serviceWait is null || serviceWait.Value.At <= now)
            {
                serviceWait = null;
                var ready = ReadyBatch(queued, settings, now);
                if (ready.Length != 0)
                {
                    serviceWait = await SendBatchAsync(batchProvider, ready.Select(row => row.Job).ToArray(),
                        profile, key, since, zone, progress, ct).ConfigureAwait(false);
                    if (serviceWait is null)
                        foreach (var row in ready) queued.Remove(row);
                    continue;
                }
            }

            if (queued.Count < QueueCapacity)
            {
                var work = await store.ReadAutomaticAsync(scopeIds, since, now, ct,
                    queued.Select(row => row.Job.Anchor.Message.Id).ToArray()).ConfigureAwait(false);
                foreach (var item in work.Take(QueueCapacity - queued.Count))
                {
                    var current = await store.ReadAuthorizedAsync(item.Scope, item.Message.Id, since, ct).ConfigureAwait(false);
                    if (current is null || current.Status is "empty" or "extracted" or "filtered" or "failed") continue;
                    var startedAt = time.GetUtcNow();
                    var job = await PrepareHybridAsync(current, AnalysisText.Prepare(current.Message.Text), since, zone,
                        modelPath, progress, ct).ConfigureAwait(false);
                    if (job is not null) queued.Add(new(job, startedAt));
                    now = time.GetUtcNow();
                    if ((serviceWait is null || serviceWait.Value.At <= now) && ReadyBatch(queued, settings, now).Length != 0)
                        break;
                }
            }

            now = time.GetUtcNow();
            var canSend = serviceWait is null || serviceWait.Value.At <= now;
            if (canSend && ReadyBatch(queued, settings, now).Length != 0) continue;
            var poll = now.AddSeconds(3);
            if (queued.Count != 0)
            {
                var due = queued[0].QueuedAt.AddSeconds(settings.WaitSeconds);
                var wake = canSend ? due : serviceWait!.Value.At;
                if (wake > now && wake < poll) poll = wake;
                progress?.Report(canSend
                    ? new($"本地排队 {queued.Count} 条，同一会话凑满 {settings.Count} 条即可提交。",
                        AiAnalysisStage.BatchQueue, due)
                    : new(serviceWait!.Value.DailyLimit
                            ? $"本地排队 {queued.Count} 条，已达到今天的 {AiLimits.DailyRequests} 次提取上限。"
                            : $"本地排队 {queued.Count} 条，等待请求间隔或服务恢复。", AiAnalysisStage.Waiting, wake));
            }
            await WaitForWorkAsync(arrivals, poll, ct).ConfigureAwait(false);
        }
    }

    private static QueuedJob[] ReadyBatch(List<QueuedJob> queued, CloudBatchSettings settings, DateTimeOffset now) =>
        queued.GroupBy(row => row.Job.Anchor.Scope.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() >= settings.Count || group.First().QueuedAt.AddSeconds(settings.WaitSeconds) <= now)
            ?.Take(settings.Count).ToArray() ?? [];

    private async Task<(DateTimeOffset At, bool DailyLimit)?> SendBatchAsync(IAiBatchProvider batchProvider, IReadOnlyList<AiBatchJob> jobs,
        AiProfile profile, string key, DateTimeOffset since, TimeZoneInfo zone, IProgress<AiAnalysisProgress>? progress, CancellationToken ct)
    {
        var reservation = await store.ReserveBatchAsync(jobs, profile, since, time.GetUtcNow(), zone, ct).ConfigureAwait(false);
        if (reservation.RequestId is not { } requestId)
        {
            if (reservation.AvailableAt is { } available) return (available, reservation.DailyLimit);
            progress?.Report(new("队列中的消息状态已变化，等待授权会话的新消息。"));
            return null;
        }
        ct.ThrowIfCancellationRequested();
        progress?.Report(new($"正在云端提取同一会话的 {reservation.Attempts.Count} 条消息…",
            AiAnalysisStage.CloudExtraction));
        try
        {
            var result = await batchProvider.ExtractBatchAsync(profile, key, reservation.Attempts.Select(row => row.Job).ToArray(),
                ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            progress?.Report(new("正在保存分析结果…", AiAnalysisStage.Saving));
            await store.CompleteBatchAsync(reservation, result, since, ct).ConfigureAwait(false);
            progress?.Report(new(!result.Results.Any(events => events.Count != 0) ? "本批分析完成，未识别到事项。"
                : "本批云端提取完成，可到「事项」查看待审核候选。"));
        }
        catch (AiFailureException error)
        {
            ct.ThrowIfCancellationRequested();
            var now = time.GetUtcNow();
            var latest = reservation.Attempts.Max(row => NextAttempt(now, row.Attempt, error));
            var failures = reservation.Attempts.Select(row => new AiBatchFailure(row,
                error.Retryable && row.Attempt < AiLimits.MaxAttempts ? NextAttempt(now, row.Attempt, error) : null)).ToArray();
            var cooldown = error.Code == "rate" || error.RetryAfter.HasValue ? latest : (DateTimeOffset?)null;
            await store.RecordBatchFailureAsync(requestId, failures, error, cooldown, ct).ConfigureAwait(false);
            if (!error.Retryable) throw;
            var firstRetry = failures.Min(row => row.RetryAt);
            var status = error.DescribeForDisplay();
            progress?.Report(firstRetry is null
                ? new(status + " 本批已用完重试次数。")
                : new(status + " 等待重试，可重试的消息会重新排队。", AiAnalysisStage.Waiting, firstRetry));
        }
        return null;
    }

    public Task RunCombinedAsync(AiProfile profile, string key, AiJointPreview preview, IProgress<AiAnalysisProgress>? progress,
        CancellationToken ct) => RunExclusiveAsync(profile, key, async () =>
    {
        while (true)
        {
            var outcome = await ProcessAsync(preview.Anchor, profile, key, null, preview.Input.TimeZone,
                progress, ct, joint: preview).ConfigureAwait(false);
            if (outcome.DailyLimit || outcome.AvailableAt is not { } next) return;
            await WaitUntilAsync(next, ct).ConfigureAwait(false);
        }
    });

    public Task RunManualAsync(AiProfile profile, string key, IReadOnlyList<AiPreview> previews, TimeZoneInfo zone,
        IProgress<AiAnalysisProgress>? progress, CancellationToken ct) =>
        RunExclusiveAsync(profile, key, async () =>
        {
            var unique = previews.DistinctBy(value => value.Work.Message.Id).ToArray();
            for (var index = 0; index < unique.Length; index++)
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await ProcessAsync(unique[index], profile, key, null, zone, progress, ct,
                        processed: index, total: unique.Length).ConfigureAwait(false);
                    if (outcome.DailyLimit) return;
                    if (outcome.AvailableAt is not { } next) break;
                    await WaitUntilAsync(next, ct).ConfigureAwait(false);
                }
            }
            if (unique.Length != 0)
                progress?.Report(new("本批手动分析结束。可查看事项或刷新分析状态。",
                    Processed: unique.Length, Total: unique.Length));
        });

    private async Task RunExclusiveAsync(AiProfile profile, string key, Func<Task> run)
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) throw new InvalidOperationException("已有分析任务在运行。");
        try
        {
            provider.ValidateConfig(profile, key);
            await run().ConfigureAwait(false);
        }
        finally
        {
            lastDecision = null;
            Volatile.Write(ref running, 0);
        }
    }

    private async Task<ProcessOutcome> ProcessAsync(AiPreview preview, AiProfile profile, string key,
        DateTimeOffset? since, TimeZoneInfo zone, IProgress<AiAnalysisProgress>? progress, CancellationToken ct,
        string? localModelPath = null, AiJointPreview? joint = null, int processed = 0, int? total = null)
    {
        void Report(string status, AiAnalysisStage stage = AiAnalysisStage.Idle, DateTimeOffset? resumeAt = null) =>
            progress?.Report(new(status, stage, resumeAt, processed, total));

        var item = await store.ReadAuthorizedAsync(preview.Work.Scope, preview.Work.Message.Id, since, ct).ConfigureAwait(false);
        if (item is null || item.Status is "empty" or "extracted") return default;
        var prepared = AnalysisText.Prepare(item.Message.Text);
        if (!string.Equals(prepared, preview.OutboundText, StringComparison.Ordinal))
        {
            if (joint is null && !since.HasValue) Report("消息已变化，请刷新后再分析。");
            return default;
        }
        AiInput input = new(prepared, item.Message.Message.SentAt, zone);
        IReadOnlyList<AiWorkItem>? context = null;
        if (joint is not null)
        {
            context = joint.Related;
            input = AnalysisContext.Create(item, context, zone);
            if (ChatCompletionAiProvider.PreviewInput(input) != ChatCompletionAiProvider.PreviewInput(joint.Input))
            {
                Report("消息已变化，请重新预览联合分析。");
                return default;
            }
        }
        else if (since is { } activated && localModelPath is not null)
        {
            var job = await PrepareHybridAsync(item, prepared, activated, zone, localModelPath, progress, ct).ConfigureAwait(false);
            if (job is null) return default;
            context = job.Context;
            input = job.Input;
        }
        else if (since.HasValue && !AnalysisText.IsRelevant(prepared))
        {
            await store.MarkFilteredAsync(item.Message.Id, ct).ConfigureAwait(false);
            return default;
        }
        var permit = await store.ReserveAsync(item, profile, since, time.GetUtcNow(), zone, ct, context).ConfigureAwait(false);
        if (permit.DailyLimit) Report($"已达到今天的 {AiLimits.DailyRequests} 次提取上限。");
        if (permit.RequestId is not { } requestId)
        {
            if (!permit.DailyLimit && permit.AvailableAt is { } available)
                Report("等待请求间隔或服务恢复。", AiAnalysisStage.Waiting, available);
            if (joint is not null && permit.AvailableAt is null)
                Report("消息授权或状态已变化，请刷新并重新预览。");
            else if (since.HasValue && permit.AvailableAt is null && localModelPath is not null)
                Report("消息状态已变化，等待授权会话的新消息。");
            return new(permit.AvailableAt, permit.DailyLimit, permit.AvailableAt.HasValue);
        }

        ct.ThrowIfCancellationRequested();
        Report("正在云端提取事项…", AiAnalysisStage.CloudExtraction);
        try
        {
            var result = await provider.ExtractCandidatesAsync(profile, key, input, item.Evidence, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            Report("正在保存分析结果…", AiAnalysisStage.Saving);
            await store.CompleteAsync(item, requestId, result, since, ct, context).ConfigureAwait(false);
            if (total.HasValue) processed++;
            Report(result.Events.Count == 0 ? "分析完成，未识别到事项。" : "分析完成，请到「事项」审核候选。");
            return default;
        }
        catch (AiFailureException error)
        {
            ct.ThrowIfCancellationRequested();
            var nextAttempt = NextAttempt(time.GetUtcNow(), permit.Attempt, error);
            DateTimeOffset? retryAt = error.Retryable && permit.Attempt < AiLimits.MaxAttempts ? nextAttempt : null;
            DateTimeOffset? providerAvailableAt = error.Code == "rate" || error.RetryAfter.HasValue ? nextAttempt : null;
            await store.RecordFailureAsync(item.Message.Id, requestId, error, retryAt, providerAvailableAt, ct).ConfigureAwait(false);
            if (!error.Retryable) throw;
            var failure = error.DescribeForDisplay();
            if (retryAt is { } retry)
                Report(failure + " 等待重试。", AiAnalysisStage.Waiting, retry);
            else
            {
                if (total.HasValue) processed++;
                Report(failure + " 已用完本轮重试。");
            }
            return new(retryAt, false, false, error.Code is "network" or "server" or "timeout");
        }
    }

    private async Task<AiBatchJob?> PrepareHybridAsync(AiWorkItem item, string prepared, DateTimeOffset since,
        TimeZoneInfo zone, string modelPath, IProgress<AiAnalysisProgress>? progress, CancellationToken ct)
    {
        var nearby = await store.ReadNearbyAsync(item, since, ct).ConfigureAwait(false);
        var protectedSignal = AnalysisText.HasProtectedSignal(prepared);
        // The rule already keeps this message and there is no context for the model to select.
        if (protectedSignal && nearby.Count == 0)
            return new(item, AnalysisContext.Create(item, [], zone), []);

        LocalTriageDecision decision;
        try
        {
            decision = await ReadLocalDecisionAsync(modelPath, item, nearby, progress, ct).ConfigureAwait(false);
        }
        catch (AiFailureException error) when (error.Code == "local_timeout")
        {
            // Keep automatic queue alive when local CPU triage times out; pass anchor safely to cloud.
            progress?.Report(new("本地初筛超时，已直接提交当前消息到云端队列。"));
            return new(item, AnalysisContext.Create(item, [], zone), []);
        }

        if (!decision.Relevant && !protectedSignal)
        {
            await store.MarkFilteredAsync(item.Message.Id, ct, "local_filtered").ConfigureAwait(false);
            progress?.Report(new("本地初筛已跳过一条消息，可在历史消息中查看或手动分析。"));
            return null;
        }
        var related = decision.Related.Select(index => nearby[index - 1]).ToList();
        if (related.Count == 0 && AnalysisText.IsContextFollowUp(prepared))
        {
            var sender = item.Message.Message.SenderId;
            var fallback = nearby.FirstOrDefault(row => sender != "unknown" && row.Message.Message.SenderId == sender &&
                AnalysisText.HasProtectedSignal(AnalysisText.Prepare(row.Message.Text)));
            if (fallback is not null) related.Add(fallback);
        }
        return new(item, AnalysisContext.Create(item, related, zone), related);
    }

    private static DateTimeOffset NextAttempt(DateTimeOffset now, int attempt, AiFailureException error)
    {
        var delay = attempt == 1 ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(5);
        return now + (error.RetryAfter > delay ? error.RetryAfter.Value : delay);
    }

    private async Task<LocalTriageDecision> ReadLocalDecisionAsync(string path, AiWorkItem item,
        IReadOnlyList<AiWorkItem> nearby, IProgress<AiAnalysisProgress>? progress, CancellationToken ct)
    {
        if (localTriage is null) throw new AiFailureException("local", false);
        var identity = SourceKeys.Hash(nearby.Prepend(item).SelectMany(row => new[] { row.Message.Id, row.Message.Text }).Prepend(path).ToArray());
        if (lastDecision is { } cached && cached.Key == identity) return cached.Decision;
        progress?.Report(new("正在本机筛选消息并查找关联前文…", AiAnalysisStage.LocalScreening));
        var result = await localTriage.EvaluateAsync(path, item, nearby, ct).ConfigureAwait(false);
        if (result.Related.Count >= AnalysisContext.MaxMessages || result.Related.Any(index => index < 1 || index > nearby.Count) ||
            result.Related.Distinct().Count() != result.Related.Count) throw new AiFailureException("local_format", false);
        lastDecision = (identity, result);
        return result;
    }

    private async Task WaitUntilAsync(DateTimeOffset next, CancellationToken ct)
    {
        // Wait in bounded increments so long Retry-After values stay cancellable.
        while (next - time.GetUtcNow() is var wait && wait > TimeSpan.Zero)
            await Task.Delay(wait < TimeSpan.FromMinutes(1) ? wait : TimeSpan.FromMinutes(1), time, ct).ConfigureAwait(false);
    }

    private async Task WaitForWorkAsync(ChannelReader<bool> arrivals, DateTimeOffset next, CancellationToken ct)
    {
        var wait = next - time.GetUtcNow();
        if (wait <= TimeSpan.Zero || arrivals.TryRead(out _)) return;
        using var timeout = new CancellationTokenSource(wait, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
        try { await arrivals.ReadAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && timeout.IsCancellationRequested) { }
    }

    private readonly record struct ProcessOutcome(DateTimeOffset? AvailableAt, bool DailyLimit, bool Throttled, bool TransientStop = false);
    private sealed record QueuedJob(AiBatchJob Job, DateTimeOffset QueuedAt);
}
