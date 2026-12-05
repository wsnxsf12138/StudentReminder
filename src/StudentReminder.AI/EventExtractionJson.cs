using System.Globalization;
using System.Text;
using System.Text.Json;
using StudentReminder.Core;

namespace StudentReminder.AI;

internal static class EventExtractionJson
{
    public const string Schema = """
        {"type":"object","additionalProperties":false,"required":["candidates"],"properties":{"candidates":{
        "type":"array","maxItems":4,"items":{"type":"object","additionalProperties":false,
        "required":["title","category","action","location","start_text","deadline_text","evidence_id","certainty","ambiguities","change_kind"],
        "properties":{"title":{"type":"string","minLength":1,"maxLength":120},"category":{"enum":["assignment","exam","meeting","notice","registration","payment","activity","other"]},
        "action":{"type":"string","maxLength":240},"location":{"type":["string","null"],"maxLength":160},
        "start_text":{"type":["string","null"],"maxLength":100},"deadline_text":{"type":["string","null"],"maxLength":100},
        "evidence_id":{"const":"E1"},"certainty":{"enum":["explicit","uncertain"]},
        "ambiguities":{"type":"array","maxItems":4,"items":{"type":"string","maxLength":120}},
        "change_kind":{"enum":["new","update","cancel"]}}}}}}
        """;

    public const string ContextSchema = """
        {"type":"object","additionalProperties":false,"required":["candidates"],"properties":{"candidates":{
        "type":"array","maxItems":4,"items":{"type":"object","additionalProperties":false,
        "required":["title","category","action","location","start_refs","deadline_refs","evidence_ids","certainty","ambiguities","change_kind"],
        "properties":{"title":{"type":"string","minLength":1,"maxLength":120},"category":{"enum":["assignment","exam","meeting","notice","registration","payment","activity","other"]},
        "action":{"type":"string","maxLength":240},"location":{"type":["string","null"],"maxLength":160},
        "start_refs":{"type":"array","maxItems":2,"items":{"$ref":"#/$defs/ref"}},
        "deadline_refs":{"type":"array","maxItems":2,"items":{"$ref":"#/$defs/ref"}},
        "evidence_ids":{"type":"array","minItems":1,"maxItems":4,"items":{"type":"string","maxLength":8}},
        "certainty":{"enum":["explicit","uncertain"]},"ambiguities":{"type":"array","maxItems":4,"items":{"type":"string","maxLength":120}},
        "change_kind":{"enum":["new","update","cancel"]}}}}},
        "$defs":{"ref":{"type":"object","additionalProperties":false,"required":["evidence_id","quote"],
        "properties":{"evidence_id":{"type":"string","maxLength":8},"quote":{"type":"string","maxLength":100}}}}}
        """;

    public static IReadOnlyList<ExtractedEvent> Parse(string content, AiInput input, MessageEvidence evidence)
    {
        using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = 12 });
        var root = ReadObject(document.RootElement, "candidates");
        return ParseCandidates(root["candidates"], input, evidence);
    }

    public static IReadOnlyList<ExtractedEvent> ParseCandidates(JsonElement candidatesElement, AiInput input, MessageEvidence evidence)
    {
        var items = ReadArray(candidatesElement, 4);
        var results = new List<ExtractedEvent>(items.Length);
        var context = input.Context.Count == 0 ? null : input.Context.ToDictionary(row => row.Id, StringComparer.Ordinal);
        foreach (var item in items)
        {
            var fields = context is null
                ? ReadObject(item, "title", "category", "action", "location", "start_text", "deadline_text",
                    "evidence_id", "certainty", "ambiguities", "change_kind")
                : ReadObject(item, "title", "category", "action", "location", "start_refs", "deadline_refs",
                    "evidence_ids", "certainty", "ambiguities", "change_kind");
            var title = ReadText(fields["title"], 120).Trim();
            var category = ReadText(fields["category"], 20);
            var kind = ReadText(fields["change_kind"], 10);
            var certainty = ReadText(fields["certainty"], 10);
            if (title.Length == 0 || !ReviewLabels.IsCategory(category) || kind is not ("new" or "update" or "cancel") ||
                certainty is not ("explicit" or "uncertain")) throw new JsonException();
            var ambiguities = ReadArray(fields["ambiguities"], 4).Select(value => ReadText(value, 120)).ToList();
            ResolvedTime starts;
            ResolvedTime deadline;
            IReadOnlyList<MessageEvidence> links;
            if (context is null)
            {
                if (ReadText(fields["evidence_id"], 8) != "E1") throw new JsonException();
                starts = Resolve(ReadOptional(fields["start_text"], 100), input.Text, input.SentAt, input.TimeZone, ambiguities, "开始");
                deadline = Resolve(ReadOptional(fields["deadline_text"], 100), input.Text, input.SentAt, input.TimeZone, ambiguities, "截止");
                links = [evidence];
            }
            else
            {
                var ids = ReadArray(fields["evidence_ids"], AnalysisContext.MaxMessages).Select(value => ReadText(value, 8)).ToArray();
                if (!ids.Contains("E1", StringComparer.Ordinal) || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length ||
                    ids.Any(id => !context.ContainsKey(id))) throw new JsonException();
                var selected = ids.ToDictionary(id => id, id => context[id], StringComparer.Ordinal);
                starts = ResolveContext(fields["start_refs"], selected, input.TimeZone, ambiguities, "开始");
                deadline = ResolveContext(fields["deadline_refs"], selected, input.TimeZone, ambiguities, "截止");
                links = selected.Values.Select(message => message.Evidence).ToArray();
            }
            var startDay = starts.Date ?? DayOfInstant(starts.Instant, input.TimeZone);
            var deadlineDay = deadline.Date ?? DayOfInstant(deadline.Instant, input.TimeZone);
            if (starts.Instant > deadline.Instant || (starts.Instant is null || deadline.Instant is null) && startDay > deadlineDay)
            {
                ambiguities.Add("开始时间晚于截止时间，请核对。");
                starts = new(null, null, starts.Text);
                deadline = new(null, null, deadline.Text);
            }
            var rawLocation = ReadOptional(fields["location"], 160);
            var location = string.IsNullOrWhiteSpace(rawLocation) ? null : rawLocation.Trim();
            var candidate = new EventCandidate
            {
                Title = title, Category = category, Action = ReadText(fields["action"], 240).Trim(),
                Location = location,
                StartsAt = starts.Instant?.ToUniversalTime(), DeadlineAt = deadline.Instant?.ToUniversalTime(),
                StartsOn = starts.Date, DeadlineOn = deadline.Date,
                StartText = starts.Text, DeadlineText = deadline.Text,
                Certainty = ambiguities.Count == 0 ? certainty : "uncertain",
                Priority = category is "exam" or "payment" || deadline.Instant.HasValue || deadline.Date.HasValue ||
                    category == "notice" && AnalysisText.IsImportantNotice(input.Text) ? "high" : "normal",
                Evidence = links, Ambiguities = ambiguities
            };
            results.Add(new(candidate, kind));
        }
        return results;
    }

    private static DateOnly? DayOfInstant(DateTimeOffset? instant, TimeZoneInfo zone) => instant is { } time
        ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, zone).DateTime) : null;

    private static bool IsInlineSpace(char c) => c is ' ' or '\t' or '\u00A0' or '\u2009' or '\u202F' or '\u3000';

    private static bool IsUnsafeSpaceCollapse(char left, char right) =>
        (char.IsAsciiDigit(left) && char.IsAsciiDigit(right)) ||
        (char.IsAsciiLetter(left) && char.IsAsciiLetter(right));

    private static bool TryFindVerifiedExcerpt(string excerpt, string text, out string matchedText)
    {
        matchedText = "";
        if (string.IsNullOrWhiteSpace(excerpt)) return false;
        excerpt = excerpt.Normalize(NormalizationForm.FormKC).Trim();
        text = text.Normalize(NormalizationForm.FormKC);
        if (excerpt.Length == 0 || text.Length == 0) return false;

        for (var start = 0; start < text.Length; start++)
        {
            if (text[start] != excerpt[0]) continue;
            var ei = 1;
            var ti = start + 1;
            var lastMatchedChar = excerpt[0];
            var matched = true;
            while (ei < excerpt.Length)
            {
                var exSpace = false;
                while (ei < excerpt.Length && IsInlineSpace(excerpt[ei])) { exSpace = true; ei++; }
                if (ei >= excerpt.Length) break;

                var txSpace = false;
                while (ti < text.Length && IsInlineSpace(text[ti])) { txSpace = true; ti++; }
                if (ti >= text.Length) { matched = false; break; }

                if (exSpace != txSpace && IsUnsafeSpaceCollapse(lastMatchedChar, excerpt[ei]))
                {
                    matched = false;
                    break;
                }
                if (text[ti] != excerpt[ei])
                {
                    matched = false;
                    break;
                }
                lastMatchedChar = text[ti];
                ti++;
                ei++;
            }
            if (!matched) continue;

            var slice = text[start..ti];
            if (!IsCutoffPrefix(text.AsSpan(0, start), slice) && !IsCutoffSuffix(text.AsSpan(ti), slice))
            {
                matchedText = slice;
                return true;
            }
        }
        return false;
    }

    private static bool ContainsStandaloneYear(string text, int year)
    {
        var normalized = text.Normalize(NormalizationForm.FormKC);
        var needle = year.ToString("D4", CultureInfo.InvariantCulture);
        var pos = 0;
        while (pos <= normalized.Length - 4)
        {
            var idx = normalized.IndexOf(needle, pos, StringComparison.Ordinal);
            if (idx < 0) return false;
            var leftDigit = idx > 0 && char.IsAsciiDigit(normalized[idx - 1]);
            var rightDigit = idx + 4 < normalized.Length && char.IsAsciiDigit(normalized[idx + 4]);
            if (!leftDigit && !rightDigit) return true;
            pos = idx + 1;
        }
        return false;
    }

    private static bool TryVerifyDateWithOptionalSplicedYear(string dateQuote, string text, DateTimeOffset sentAt,
        TimeZoneInfo zone, string label, out string verifiedText, out string? warning)
    {
        warning = null;
        if (TryFindVerifiedExcerpt(dateQuote, text, out _))
        {
            verifiedText = dateQuote.Trim();
            return true;
        }

        if (!EventTimeParser.TrySplitExplicitYearDate(dateQuote, out var year, out var shortDate))
        {
            verifiedText = "";
            return false;
        }
        if (!ContainsStandaloneYear(text, year) || !TryFindVerifiedExcerpt(shortDate, text, out _))
        {
            verifiedText = "";
            return false;
        }

        var explicitDate = EventTimeParser.ParseDate(dateQuote, sentAt, zone);
        if (explicitDate is null)
        {
            verifiedText = "";
            return false;
        }

        var inferredDate = EventTimeParser.ParseDate(shortDate, sentAt, zone);
        if (inferredDate != explicitDate)
            warning = $"{label}年份来自同消息别处（{year}年），与消息发送时间推算不一致，请核对。";

        verifiedText = $"{year}年 / {shortDate}";
        return true;
    }

    private static string FormatMismatchAmbiguity(string label, string? rawQuote)
    {
        if (string.IsNullOrWhiteSpace(rawQuote))
            return $"{label}时间未在证据原文中找到，已留空请核对。";

        var sb = new StringBuilder(Math.Min(rawQuote.Length, 44));
        var prevSpace = false;
        foreach (var ch in rawQuote.Trim())
        {
            if (ch is '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!prevSpace && sb.Length > 0) sb.Append(' ');
                prevSpace = true;
            }
            else if (!char.IsControl(ch))
            {
                sb.Append(ch);
                prevSpace = false;
            }
            if (sb.Length >= 40) break;
        }
        var cleaned = sb.ToString().TrimEnd();
        if (cleaned.Length == 0) return $"{label}时间未在证据原文中找到，已留空请核对。";
        if (sb.Length >= 40 && rawQuote.Trim().Length > 40) cleaned += "…";
        return $"{label}时间未在证据原文中找到（AI 给出：{cleaned}），已留空请核对。";
    }

    private static bool IsCutoffPrefix(ReadOnlySpan<char> rawPrefix, string excerpt)
    {
        var trimmed = rawPrefix.TrimEnd();
        if (trimmed.IsEmpty) return false;
        if (trimmed.EndsWith("北京时间", StringComparison.Ordinal)) return true;
        if (excerpt.StartsWith("周", StringComparison.Ordinal) || excerpt.StartsWith("星期", StringComparison.Ordinal))
            return "下本这上每".Contains(trimmed[^1]);
        if (excerpt.StartsWith("后天", StringComparison.Ordinal) && trimmed[^1] == '大') return true;
        if (!char.IsDigit(excerpt[0])) return false;

        if (!rawPrefix.IsEmpty)
        {
            var prev = rawPrefix[^1];
            if (char.IsDigit(prev) || prev is '年' or '月' or '.' or '/') return true;
            if (prev == '-' && !IsRangeHyphenPrefix(rawPrefix[..^1])) return true;
            if (prev == ':')
            {
                var beforeColon = rawPrefix[..^1].TrimEnd();
                if (!beforeColon.IsEmpty && char.IsDigit(beforeColon[^1])) return true;
            }
        }

        return trimmed.EndsWith("凌晨", StringComparison.Ordinal) || trimmed.EndsWith("早上", StringComparison.Ordinal) ||
            trimmed.EndsWith("上午", StringComparison.Ordinal) || trimmed.EndsWith("中午", StringComparison.Ordinal) ||
            trimmed.EndsWith("下午", StringComparison.Ordinal) || trimmed.EndsWith("傍晚", StringComparison.Ordinal) ||
            trimmed.EndsWith("晚上", StringComparison.Ordinal);
    }

    private static bool IsRangeHyphenPrefix(ReadOnlySpan<char> beforeHyphen)
    {
        if (beforeHyphen.IsEmpty) return false;
        var last = beforeHyphen[^1];
        if (last is '日' or '号' or '点' or '时' or '分' or '半') return true;
        // Clock like "14:00-" or "9:30-"
        var colon = beforeHyphen.LastIndexOf(':');
        return colon > 0 && beforeHyphen.Length - colon == 3 &&
            char.IsDigit(beforeHyphen[colon - 1]) && char.IsDigit(beforeHyphen[^1]) && char.IsDigit(beforeHyphen[^2]);
    }

    private static bool IsCutoffSuffix(ReadOnlySpan<char> rawSuffix, string excerpt)
    {
        if (rawSuffix.IsEmpty) return false;
        var first = rawSuffix[0];
        if (char.IsDigit(first) || first is ':' or '：' or '半' or '分') return true;
        if (rawSuffix.Length > 1 && first is ('+' or '＋' or '.' or '/') && char.IsDigit(rawSuffix[1])) return true;
        if (rawSuffix.Length > 1 && first is ('-' or '－') && char.IsDigit(rawSuffix[1]) && !IsRangeHyphenSuffix(rawSuffix[1..], excerpt))
            return true;
        if (rawSuffix.StartsWith("UTC", StringComparison.OrdinalIgnoreCase)) return true;
        if ((first is 'Z' or 'z') && (rawSuffix.Length == 1 || !char.IsAsciiLetterOrDigit(rawSuffix[1]))) return true;
        if (rawSuffix.TrimStart().StartsWith("北京时间", StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool IsRangeHyphenSuffix(ReadOnlySpan<char> afterHyphen, string excerpt)
    {
        if (excerpt.Contains('T', StringComparison.Ordinal)) return false;
        // Reject year/month prefix followed by -MM / -DD (e.g. "2026-11" or "2026").
        if (afterHyphen.Length >= 4 && char.IsDigit(afterHyphen[0]) && char.IsDigit(afterHyphen[1]) && afterHyphen[2] == '-' && char.IsDigit(afterHyphen[3]))
            return false;
        // Accept date range like "-11月6日" or clock range like "-16:00" / "-18点".
        var index = 0;
        while (index < afterHyphen.Length && char.IsDigit(afterHyphen[index])) index++;
        if (index is < 1 or > 2 || index >= afterHyphen.Length) return false;
        return afterHyphen[index] is '月' or '点' or '时' or ':' or '：';
    }

    private static ResolvedTime Resolve(string? excerpt, string text, DateTimeOffset sentAt, TimeZoneInfo zone,
        List<string> ambiguities, string label)
    {
        if (excerpt is null) return default;
        if (TryFindVerifiedExcerpt(excerpt, text, out _))
        {
            var instant = EventTimeParser.Parse(excerpt, sentAt, zone);
            if (instant is not null) return new(instant, null, excerpt);
            var date = EventTimeParser.ParseDate(excerpt, sentAt, zone);
            ambiguities.Add(date.HasValue ? $"{label}时刻待补录（原文：{excerpt}）" : $"{label}时间待补录（原文：{excerpt}）");
            return new(null, date, excerpt);
        }

        if (TryResolveSeparated(excerpt, text, sentAt, zone, label, ambiguities) is { } separated) return separated;

        if (TryVerifyDateWithOptionalSplicedYear(excerpt, text, sentAt, zone, label, out var evidenceDate, out var yearWarning) &&
            EventTimeParser.ParseDate(excerpt, sentAt, zone) is { } splicedDate)
        {
            if (yearWarning is not null) ambiguities.Add(yearWarning);
            ambiguities.Add($"{label}时刻待补录（原文：{evidenceDate}）");
            return new(null, splicedDate, evidenceDate);
        }

        ambiguities.Add(FormatMismatchAmbiguity(label, excerpt));
        return default;
    }

    private static ResolvedTime? TryResolveSeparated(string excerpt, string text, DateTimeOffset sentAt, TimeZoneInfo zone,
        string label, List<string> ambiguities)
    {
        var parts = excerpt.Split(" / ", 2, StringSplitOptions.TrimEntries);
        var combined = parts.Length == 2 ? $"{parts[0]} {parts[1]}" : parts[0];
        var instant = EventTimeParser.Parse(combined, sentAt, zone);
        if (instant is null) return null;
        foreach (var (date, clock) in EventTimeParser.SplitDateAndClock(combined))
        {
            if (TryVerifyDateWithOptionalSplicedYear(date, text, sentAt, zone, label, out var matchedDate, out var yearWarning) &&
                TryFindVerifiedExcerpt(clock, text, out _))
            {
                if (yearWarning is not null) ambiguities.Add(yearWarning);
                return new(instant, null, $"{matchedDate} / {clock}");
            }
        }
        return null;
    }

    private static ResolvedTime ResolveContext(JsonElement raw, IReadOnlyDictionary<string, AiEvidenceText> evidence,
        TimeZoneInfo zone, List<string> ambiguities, string label)
    {
        var references = ReadArray(raw, 2).Select(value =>
        {
            var fields = ReadObject(value, "evidence_id", "quote");
            var id = ReadText(fields["evidence_id"], 8);
            if (!evidence.TryGetValue(id, out var message)) throw new JsonException();
            return (Message: message, Quote: ReadText(fields["quote"], 100));
        }).ToArray();
        if (references.Length == 0) return default;
        var first = references[0];
        if (references.Length == 1) return Resolve(first.Quote, first.Message.Text, first.Message.SentAt, zone, ambiguities, label);
        var second = references[1];
        var trimmedFirst = first.Quote.Trim();
        var trimmedSecond = second.Quote.Trim();
        var spacedCombined = $"{trimmedFirst} {trimmedSecond}";
        var verifiedTogether = first.Message.Id == second.Message.Id &&
            (TryFindVerifiedExcerpt(trimmedFirst + trimmedSecond, first.Message.Text, out _) ||
             TryFindVerifiedExcerpt(spacedCombined, first.Message.Text, out _));

        var firstText = trimmedFirst;
        var secondText = trimmedSecond;
        string? yearWarning = null;
        if (!verifiedTogether)
        {
            if (!TryVerifyDateWithOptionalSplicedYear(first.Quote, first.Message.Text, first.Message.SentAt, zone, label,
                    out firstText, out yearWarning))
            {
                ambiguities.Add(FormatMismatchAmbiguity(label, first.Quote));
                return default;
            }
        }
        var date = EventTimeParser.ParseDate(first.Quote, first.Message.SentAt, zone);
        if (!verifiedTogether && !TryFindVerifiedExcerpt(second.Quote, second.Message.Text, out secondText))
        {
            if (yearWarning is not null && date.HasValue) ambiguities.Add(yearWarning);
            ambiguities.Add(FormatMismatchAmbiguity(label, second.Quote));
            return new(null, date, date.HasValue ? firstText : null);
        }
        var instant = date.HasValue
            ? EventTimeParser.Parse(spacedCombined, first.Message.SentAt, zone) : null;
        var excerpt = verifiedTogether ? first.Quote + " / " + second.Quote : $"{firstText} / {secondText}";
        if (yearWarning is not null) ambiguities.Add(yearWarning);
        if (instant is not null && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant.Value, zone).DateTime) == date)
            return new(instant, null, excerpt);
        ambiguities.Add($"{label}时间无法从所引消息确定。");
        return new(null, date, excerpt);
    }

    private readonly record struct ResolvedTime(DateTimeOffset? Instant, DateOnly? Date, string? Text);

    private static Dictionary<string, JsonElement> ReadObject(JsonElement element, params string[] required)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new JsonException();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
            if (!fields.TryAdd(property.Name, property.Value)) throw new JsonException();
        if (fields.Count != required.Length || required.Any(name => !fields.ContainsKey(name))) throw new JsonException();
        return fields;
    }

    private static JsonElement[] ReadArray(JsonElement element, int maxItems)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() > maxItems) throw new JsonException();
        return element.EnumerateArray().ToArray();
    }

    private static string ReadText(JsonElement element, int maxLength)
    {
        if (element.ValueKind != JsonValueKind.String) throw new JsonException();
        var text = element.GetString()!;
        if (text.Length > maxLength) throw new JsonException();
        return text;
    }

    private static string? ReadOptional(JsonElement element, int maxLength) =>
        element.ValueKind == JsonValueKind.Null ? null : ReadText(element, maxLength);
}
