using System.Diagnostics;
using System.Net;
using System.Text.Json;
using StudentReminder.AI;
using StudentReminder.Core;

namespace StudentReminder.Tests.UnitTests;

public sealed class HardeningAiTests
{
    private static readonly TimeZoneInfo China = TimeZoneInfo.CreateCustomTimeZone("test-cn", TimeSpan.FromHours(8), "test-cn", "test-cn");
    private static readonly MessageEvidence SyntheticEvidence = new("wechat", "synthetic-conv", "synthetic-msg") { AccountId = "synthetic-acc" };

    [Fact]
    public void TextRedaction_CoversExpandedPatternsWithoutChineseEmailFalsePositive()
    {
        const string input =
            "请发邮件至学生notice@example.edu.cn或a.b+1@test.org，联系电话138-1234-5678和139 0000 1111，" +
            "填报链接 www.wjx.cn/vm/abc 或 wjx.cn/jq/12345.aspx、docs.qq.com/sheet/xyz、jinshuju.net/f/demo，" +
            "mailto:help@example.org、weixin://dl/business/?t=abc、令牌 eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjMifQ.signature123。";

        var prepared = AnalysisText.Prepare(input);

        Assert.Contains("学生[已隐藏]", prepared);
        Assert.DoesNotContain("notice@example.edu.cn", prepared);
        Assert.DoesNotContain("a.b+1@test.org", prepared);
        Assert.DoesNotContain("138-1234-5678", prepared);
        Assert.DoesNotContain("139 0000 1111", prepared);
        Assert.DoesNotContain("wjx.cn", prepared);
        Assert.DoesNotContain("docs.qq.com", prepared);
        Assert.DoesNotContain("jinshuju.net", prepared);
        Assert.DoesNotContain("mailto:", prepared);
        Assert.DoesNotContain("weixin://", prepared);
        Assert.DoesNotContain("eyJhbGciOiJIUzI1NiJ9", prepared);
    }

    [Fact]
    public void EventTimeParser_FixesNoonAfternoonMidnightAndYearRollovers()
    {
        var morning = DateTimeOffset.Parse("2026-11-10T09:00:00+08:00");
        Assert.Equal(DateTimeOffset.Parse("2026-11-10T13:00:00+08:00"),
            EventTimeParser.Parse("今天中午1点", morning, China));
        Assert.Equal(DateTimeOffset.Parse("2026-11-10T16:00:00+08:00"),
            EventTimeParser.Parse("今天中午4点", morning, China));
        Assert.Equal(DateTimeOffset.Parse("2026-11-11T00:00:00+08:00"),
            EventTimeParser.Parse("今晚12点", morning, China));
        Assert.Equal(DateTimeOffset.Parse("2026-11-10T18:00:00+08:00"),
            EventTimeParser.Parse("今天18点整", morning, China));
        Assert.Null(EventTimeParser.Parse("今天下午0点", morning, China));

        // Cross-year short date: Dec 30 -> Jan 5 next year
        var dec30 = DateTimeOffset.Parse("2026-12-30T10:00:00+08:00");
        Assert.Equal(new DateOnly(2027, 1, 5), EventTimeParser.ParseDate("1月5日", dec30, China));

        // Leap day rollover from Dec 2027 should resolve to 2028-02-29
        var dec2027 = DateTimeOffset.Parse("2027-12-20T10:00:00+08:00");
        Assert.Equal(new DateOnly(2028, 2, 29), EventTimeParser.ParseDate("2月29日", dec2027, China));
    }

    [Fact]
    public void EventTimeParser_BoundedTimeAgainstLongOrAdversarialInput()
    {
        var sentAt = DateTimeOffset.Parse("2026-11-10T09:00:00+08:00");
        var sw = Stopwatch.StartNew();
        Assert.Null(EventTimeParser.Parse(new string('1', 500) + "年" + new string(' ', 500) + "月", sentAt, China));
        Assert.Null(EventTimeParser.Parse("2026年" + new string(' ', 150) + "11月", sentAt, China));
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < 1000);
    }

    [Fact]
    public async Task EventExtractionJson_VerifiedExcerptRejectsAdjacentDigitOrSeparatorAndNormalizesLocation()
    {
        var sentAt = DateTimeOffset.Parse("2026-11-11T09:00:00+08:00");
        const string text = "请在今天18:00Z前提交，地点在 教三 201 室，另今天19:00-21:00答疑。";
        var input = new AiInput(text, sentAt, China);

        // Excerpt "18:00" inside "18:00Z" (adjacent Z) and "19:00" inside "19:00-21:00" (range hyphen) must be rejected; Location trimmed.
        const string reply = """
            {"candidates":[{"title":"答疑","category":"meeting","action":"参加答疑","location":"  \u3000教三 201 室\t  ",
            "start_text":"19:00","deadline_text":"18:00","evidence_id":"E1","certainty":"explicit","ambiguities":[],"change_kind":"new"}]}
            """;
        using var provider = new ChatCompletionAiProvider(new FakeHandler(reply));
        var extraction = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "synthetic-model"), "synthetic-key", input, SyntheticEvidence);
        var candidate = Assert.Single(extraction.Events).Candidate;
        Assert.Equal("教三 201 室", candidate.Location);
        Assert.Null(candidate.StartsAt);
        Assert.Null(candidate.DeadlineAt);
    }

    [Fact]
    public void LocalModelPathValidator_RejectsUncNonDriveAndNonExistingFiles()
    {
        Assert.False(LocalModelPathValidator.TryValidateGgufPath(null, out _));
        Assert.False(LocalModelPathValidator.TryValidateGgufPath("", out _));
        Assert.False(LocalModelPathValidator.TryValidateGgufPath(@"\\server\share\model.gguf", out _));
        Assert.False(LocalModelPathValidator.TryValidateGgufPath("//server/share/model.gguf", out _));
        Assert.False(LocalModelPathValidator.TryValidateGgufPath("relative/model.gguf", out _));

        var temp = Path.Combine(Path.GetTempPath(), $"model-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temp);
        try
        {
            var txt = Path.Combine(temp, "not-model.txt");
            var gguf = Path.Combine(temp, "qwen.gguf");
            File.WriteAllText(txt, "x");
            File.WriteAllText(gguf, "GGUF");

            Assert.False(LocalModelPathValidator.TryValidateGgufPath(txt, out _));
            Assert.False(LocalModelPathValidator.TryValidateGgufPath(Path.Combine(temp, "missing.gguf"), out _));
            Assert.True(LocalModelPathValidator.TryValidateGgufPath(gguf, out var resolved));
            Assert.Equal(Path.GetFullPath(gguf), resolved);
        }
        finally
        {
            Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public void DailyDigest_IncludesDeadlineOnIn72HoursAndExcludesDeletedFromRecentSection()
    {
        var now = DateTimeOffset.Parse("2026-11-10T10:00:00+08:00");
        var ev1 = new ReviewedEvent("e1", new EventCandidate
        {
            Title = "仅截止日期作业",
            Category = "assignment",
            Action = "提交",
            DeadlineOn = new DateOnly(2026, 11, 11),
            Evidence = [SyntheticEvidence]
        }, "active", 1, now);
        var evDeleted = new ReviewedEvent("e2", new EventCandidate
        {
            Title = "已删除重要考试",
            Category = "exam",
            Action = "考试",
            Priority = "high",
            Evidence = [SyntheticEvidence]
        }, "deleted", 2, now);

        var digest = DigestCalendar.Build(now, China,
            [new DigestEvent(ev1, now.AddHours(-2)), new DigestEvent(evDeleted, now.AddHours(-1))],
            [], []);

        var deadlineSection = digest.Sections.Single(s => s.Title == "未来 72 小时截止");
        Assert.Contains(deadlineSection.Entries, e => e.Id == "e1");

        var recentSection = digest.Sections.Single(s => s.Title == "过去 24 小时新增的重要事项");
        Assert.DoesNotContain(recentSection.Entries, e => e.Id == "e2");
    }

    [Theory]
    [InlineData("12月6日（周日）19:00")]
    [InlineData("12月6日（周日） / 19:00")]
    [InlineData("2026年12月6日（周日）19:00")]
    [InlineData("2026年12月6日（周日） / 19:00")]
    public async Task EventExtractionJson_ToleratesInlineSpacesAndSameMessageExplicitYear(string startText)
    {
        var sentAt = DateTimeOffset.Parse("2026-12-03T21:48:00+08:00");
        const string text =
            "合成学院 2026 年迎新晚会于 12 月 4 日—6 日（本周五至周日）19:00 在示例校区礼堂分三场举办：\n" +
            "◇ 12 月 4 日（周五）南高 & 中大书院场\n" +
            "◇ 12 月 5 日（周六）东南 & 日新书院场\n" +
            "◇ 12 月 6 日（周日）甲班 & 乙班 & 丙班场";
        var reply = JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    title = "迎新晚会",
                    category = "activity",
                    action = "参加迎新晚会",
                    location = "示例校区礼堂",
                    start_text = startText,
                    deadline_text = (string?)null,
                    evidence_id = "E1",
                    certainty = "explicit",
                    ambiguities = Array.Empty<string>(),
                    change_kind = "new"
                }
            }
        });
        using var provider = new ChatCompletionAiProvider(new FakeHandler(reply));
        var extraction = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "synthetic-model"),
            "synthetic-key", new AiInput(text, sentAt, China), SyntheticEvidence);
        var candidate = Assert.Single(extraction.Events).Candidate;
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T19:00:00+08:00"), candidate.StartsAt);
        Assert.Equal("explicit", candidate.Certainty);
        Assert.Empty(candidate.Ambiguities);
    }

    [Theory]
    [InlineData("12月6日（周日）", "explicit")]
    [InlineData("2026年12月6日（周日）", "explicit")]
    public async Task EventExtractionJson_ContextRefsTolerateInlineSpacesAndSameMessageYear(string dateQuote, string expectedCertainty)
    {
        var sentAt = DateTimeOffset.Parse("2026-12-03T21:48:00+08:00");
        const string text =
            "合成学院 2026 年迎新晚会于 12 月 4 日—6 日（本周五至周日）19:00 在示例校区礼堂分三场举办：\n" +
            "◇ 12 月 6 日（周日）甲班 & 乙班 & 丙班场";
        var input = new AiInput(text, sentAt, China) { Context = [new("E1", "S1", text, sentAt, SyntheticEvidence)] };
        var reply = JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    title = "迎新晚会",
                    category = "activity",
                    action = "参加迎新晚会",
                    location = "示例校区礼堂",
                    start_refs = new[]
                    {
                        new { evidence_id = "E1", quote = dateQuote },
                        new { evidence_id = "E1", quote = "19:00" }
                    },
                    deadline_refs = Array.Empty<object>(),
                    evidence_ids = new[] { "E1" },
                    certainty = "explicit",
                    ambiguities = Array.Empty<string>(),
                    change_kind = "new"
                }
            }
        });
        using var provider = new ChatCompletionAiProvider(new FakeHandler(reply));
        var extraction = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "synthetic-model"),
            "synthetic-key", input, SyntheticEvidence);
        var candidate = Assert.Single(extraction.Events).Candidate;
        Assert.Equal(DateTimeOffset.Parse("2026-12-06T19:00:00+08:00"), candidate.StartsAt);
        Assert.Equal(expectedCertainty, candidate.Certainty);
        Assert.Empty(candidate.Ambiguities);
    }

    [Theory]
    [InlineData("明天 1 8:00 开会", "明天18:00")]
    [InlineData("12\n月 6 日 19:00 晚会", "12月6日19:00")]
    [InlineData("下 周五 18:00 答疑", "周五 18:00")]
    [InlineData("12 月 6 日 18:00Z 前提交", "12月6日 18:00")]
    public async Task EventExtractionJson_WhitespaceTolerancePreservesSafetyGuardrails(string text, string badStart)
    {
        var sentAt = DateTimeOffset.Parse("2026-12-03T10:00:00+08:00");
        var reply = JsonSerializer.Serialize(new
        {
            candidates = new[]
            {
                new
                {
                    title = "测试事项",
                    category = "meeting",
                    action = "开会",
                    location = (string?)null,
                    start_text = badStart,
                    deadline_text = (string?)null,
                    evidence_id = "E1",
                    certainty = "explicit",
                    ambiguities = Array.Empty<string>(),
                    change_kind = "new"
                }
            }
        });
        using var provider = new ChatCompletionAiProvider(new FakeHandler(reply));
        var extraction = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "synthetic-model"),
            "synthetic-key", new AiInput(text, sentAt, China), SyntheticEvidence);
        var candidate = Assert.Single(extraction.Events).Candidate;
        Assert.Null(candidate.StartsAt);
        Assert.Null(candidate.StartText);
        Assert.Equal("uncertain", candidate.Certainty);
        Assert.Contains(candidate.Ambiguities, item => item.Contains("证据", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EventExtractionJson_SplicedYearGuardrailsMarkCrossYearUncertainAndRejectFakeYear()
    {
        var sentAt = DateTimeOffset.Parse("2025-12-10T10:00:00+08:00");

        // Case 1: Title has "2026 年" while sentAt is 2025-12-10 and body says "12 月 28 日 19:00" -> keeps time, forces uncertain.
        var crossYearText = "2026 年元旦晚会于 12 月 28 日 19:00 举办";
        using (var provider = new ChatCompletionAiProvider(new FakeHandler(SingleStartReply("2026年12月28日 19:00"))))
        {
            var result = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "m"), "sk-key",
                new AiInput(crossYearText, sentAt, China), SyntheticEvidence);
            var candidate = Assert.Single(result.Events).Candidate;
            Assert.Equal(DateTimeOffset.Parse("2026-12-28T19:00:00+08:00"), candidate.StartsAt);
            Assert.Equal("uncertain", candidate.Certainty);
            Assert.Contains(candidate.Ambiguities, a => a.Contains("2026年", StringComparison.Ordinal));
        }

        // Case 2: Year 2027 only appears embedded inside an ID number 20270001 -> must reject!
        using (var provider = new ChatCompletionAiProvider(new FakeHandler(SingleStartReply("2027年12月28日 19:00"))))
        {
            var result = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "m"), "sk-key",
                new AiInput("编号20270001，12 月 28 日 19:00", sentAt, China), SyntheticEvidence);
            var candidate = Assert.Single(result.Events).Candidate;
            Assert.Null(candidate.StartsAt);
            Assert.Null(candidate.StartText);
            Assert.Equal("uncertain", candidate.Certainty);
        }

        // Case 3: Weekday conflict under spliced year (2026-12-28 is Monday, not Sunday) -> must reject!
        using (var provider = new ChatCompletionAiProvider(new FakeHandler(SingleStartReply("2026年12月28日（周日）19:00"))))
        {
            var result = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "m"), "sk-key",
                new AiInput("2026 年元旦晚会于 12 月 28 日（周日）19:00 举办", sentAt, China), SyntheticEvidence);
            var candidate = Assert.Single(result.Events).Candidate;
            Assert.Null(candidate.StartsAt);
            Assert.Null(candidate.StartText);
        }

        // Case 4: Mismatch ambiguity includes truncated AI quote without keeping unverified StartText
        var longBadQuote = "明天晚上\n大概八点半到九点左右在教学楼一层东侧阶梯教室门口准时集合出发参加迎新晚会不要迟到了哦";
        using (var provider = new ChatCompletionAiProvider(new FakeHandler(SingleStartReply(longBadQuote))))
        {
            var result = await provider.ExtractCandidatesAsync(new AiProfile("deepseek", "m"), "sk-key",
                new AiInput("明天开会", sentAt, China), SyntheticEvidence);
            var candidate = Assert.Single(result.Events).Candidate;
            Assert.Null(candidate.StartsAt);
            Assert.Null(candidate.StartText);
            Assert.Contains(candidate.Ambiguities, a => a.Contains("AI 给出：", StringComparison.Ordinal) &&
                !a.Contains('\n') && a.Contains("证据", StringComparison.Ordinal) && a.Contains("…", StringComparison.Ordinal));
        }
    }

    private static string SingleStartReply(string startText) => JsonSerializer.Serialize(new
    {
        candidates = new[]
        {
            new
            {
                title = "测试晚会",
                category = "activity",
                action = "参加",
                location = (string?)null,
                start_text = startText,
                deadline_text = (string?)null,
                evidence_id = "E1",
                certainty = "explicit",
                ambiguities = Array.Empty<string>(),
                change_kind = "new"
            }
        }
    });

    private sealed class FakeHandler(string content) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { content } } }
                }))
            });
    }
}
