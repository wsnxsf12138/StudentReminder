using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace StudentReminder.AI;

public static partial class EventTimeParser
{
    private const int MaxExpressionLength = 200;
    private const string DatePattern = @"(?:(?<year>[0-9]{4})(?:\s*年\s*(?<month>[0-9]{1,2})\s*月\s*(?<day>[0-9]{1,2})\s*[日号]|(?<separator>[-./])(?<month>[0-9]{1,2})\k<separator>(?<day>[0-9]{1,2}))|(?<shortMonth>[0-9]{1,2})(?:\s*月\s*(?<shortDay>[0-9]{1,2})\s*[日号]|[./](?<shortDay>[0-9]{1,2}))|(?<week>本|这|下下|下)?(?:周|星期)(?<weekday>[一二三四五六日天])|(?<relative>今天|今日|今晚|明天|后天))(?:\s*\(\s*(?:周|星期)(?<calendarWeekday>[一二三四五六日天])\s*\))?";

    public static DateTimeOffset? Parse(string excerpt, DateTimeOffset sentAt, TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(excerpt) || excerpt.Length > MaxExpressionLength) return null;
        var text = excerpt.Normalize(NormalizationForm.FormKC).Trim();
        if (text.Length > MaxExpressionLength) return null;
        Match match;
        try { match = Expression().Match(text); }
        catch (RegexMatchTimeoutException) { return null; }
        if (!match.Success) return null;
        try { return ParseMatch(match, sentAt, zone); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static IEnumerable<(string Date, string Clock)> SplitDateAndClock(string excerpt)
    {
        if (string.IsNullOrWhiteSpace(excerpt) || excerpt.Length > MaxExpressionLength) yield break;
        var text = excerpt.Normalize(NormalizationForm.FormKC).Trim();
        if (text.Length > MaxExpressionLength) yield break;
        Match match;
        try { match = Expression().Match(text); }
        catch (RegexMatchTimeoutException) { yield break; }
        if (!match.Success) yield break;
        var date = match.Groups["dateCue"].Value;
        var clock = match.Groups["clockCue"].Value;
        var part = match.Groups["part"];
        if (!part.Success)
        {
            yield return (date, clock);
            yield break;
        }

        yield return (match.Value[..(part.Index + part.Length)], clock);
        yield return (date, match.Value[part.Index..]);
    }

    public static DateOnly? ParseDate(string excerpt, DateTimeOffset sentAt, TimeZoneInfo zone)
    {
        if (string.IsNullOrWhiteSpace(excerpt) || excerpt.Length > MaxExpressionLength) return null;
        var text = excerpt.Normalize(NormalizationForm.FormKC).Trim();
        if (text.Length > MaxExpressionLength) return null;
        Match match;
        try { match = DateExpression().Match(text); }
        catch (RegexMatchTimeoutException) { return null; }
        if (!match.Success) return null;
        try
        {
            var reference = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(sentAt, zone).DateTime);
            var date = ResolveDate(match, reference);
            if (date is null || !CalendarWeekdayMatches(match, date.Value)) return null;
            if ((match.Groups["shortMonth"].Success || (match.Groups["weekday"].Success && !match.Groups["week"].Success)) &&
                date.Value < reference) return null;
            return date;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    internal static bool TrySplitExplicitYearDate(string dateExcerpt, out int year, out string shortDateExcerpt)
    {
        year = 0;
        shortDateExcerpt = "";
        if (string.IsNullOrWhiteSpace(dateExcerpt) || dateExcerpt.Length > MaxExpressionLength) return false;
        var text = dateExcerpt.Normalize(NormalizationForm.FormKC).Trim();
        if (text.Length > MaxExpressionLength) return false;
        Match match;
        try { match = ExplicitYearDate().Match(text); }
        catch (RegexMatchTimeoutException) { return false; }
        if (!match.Success || !int.TryParse(match.Groups["year"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out year))
            return false;
        shortDateExcerpt = match.Groups["rest"].Value.Trim();
        return shortDateExcerpt.Length > 0;
    }

    private static DateTimeOffset? ParseMatch(Match match, DateTimeOffset sentAt, TimeZoneInfo zone)
    {
        var explicitOffset = ParseOffset(match.Groups["offset"].Value);
        if (match.Groups["offset"].Success && explicitOffset is null) return null;
        var reference = explicitOffset is { } offset ? sentAt.ToOffset(offset) : TimeZoneInfo.ConvertTime(sentAt, zone);
        var resolvedDate = ResolveDate(match, DateOnly.FromDateTime(reference.DateTime));
        if (resolvedDate is not { } date || !CalendarWeekdayMatches(match, date)) return null;

        var hour = Number(match, "hour");
        var minute = match.Groups["half"].Success ? 30 : Number(match, "minute");
        var second = Number(match, "second");
        var part = match.Groups["part"].Value;
        var isEvening = part is "晚上" or "傍晚" || match.Groups["relative"].Value == "今晚";
        if (part == "下午" || isEvening)
        {
            if (hour == 0) return null;
            if (hour is >= 1 and < 12) hour += 12;
            else if (hour == 12 && isEvening)
            {
                // "今晚12点"/"晚上12点" usually means midnight at end of day; surface minute!=0 as ambiguous.
                if (minute != 0 || second != 0) return null;
                date = date.AddDays(1);
                hour = 0;
            }
        }
        else if (part == "中午")
        {
            if (hour is >= 1 and <= 4) hour += 12;
            else if (hour is not (>= 11 and <= 16)) return null;
        }
        else if (part == "凌晨" && hour == 12)
        {
            hour = 0;
        }
        if (hour > 23 || minute > 59 || second > 59 || (part is "早上" or "上午" or "凌晨" && hour > 12)) return null;

        var wallTime = date.ToDateTime(new TimeOnly(hour, minute, second), DateTimeKind.Unspecified);
        if (explicitOffset is null && (zone.IsInvalidTime(wallTime) || zone.IsAmbiguousTime(wallTime))) return null;
        var resolved = new DateTimeOffset(wallTime, explicitOffset ?? zone.GetUtcOffset(wallTime));
        // A short date or bare weekday can otherwise silently resolve to the wrong year or week.
        if ((match.Groups["shortMonth"].Success || (match.Groups["weekday"].Success && !match.Groups["week"].Success)) &&
            resolved < sentAt) return null;
        return resolved;
    }

    private static bool CalendarWeekdayMatches(Match match, DateOnly date)
    {
        var named = match.Groups["calendarWeekday"];
        return !named.Success ||
            ((int)date.DayOfWeek + 6) % 7 == "一二三四五六日".IndexOf(named.Value.Replace('天', '日'), StringComparison.Ordinal);
    }

    private static DateOnly? ResolveDate(Match match, DateOnly reference)
    {
        if (match.Groups["year"].Success)
            return new DateOnly(Number(match, "year"), Number(match, "month"), Number(match, "day"));
        if (match.Groups["shortMonth"].Success)
        {
            var month = Number(match, "shortMonth");
            var day = Number(match, "shortDay");
            DateOnly? candidate = TryDate(reference.Year, month, day);
            if (reference.Month >= 11 && month <= 2 &&
                (candidate is null || candidate.Value < reference || !CalendarWeekdayMatches(match, candidate.Value)))
            {
                var nextYear = TryDate(reference.Year + 1, month, day);
                if (nextYear is not null) return nextYear;
            }
            return candidate;
        }
        if (match.Groups["weekday"].Success)
        {
            var monday = reference.AddDays(-(((int)reference.DayOfWeek + 6) % 7));
            var week = match.Groups["week"].Value switch { "下" => 7, "下下" => 14, _ => 0 };
            var weekday = match.Groups["weekday"].Value.Replace('天', '日');
            return monday.AddDays(week + "一二三四五六日".IndexOf(weekday, StringComparison.Ordinal));
        }
        return reference.AddDays(match.Groups["relative"].Value switch { "明天" => 1, "后天" => 2, _ => 0 });
    }

    private static DateOnly? TryDate(int year, int month, int day)
    {
        try { return new DateOnly(year, month, day); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static int Number(Match match, string name) =>
        match.Groups[name].Success ? int.Parse(match.Groups[name].Value, CultureInfo.InvariantCulture) : 0;

    private static TimeSpan? ParseOffset(string text)
    {
        if (text is "Z" or "UTC") return TimeSpan.Zero;
        if (text == "北京时间") return TimeSpan.FromHours(8);
        if (text.StartsWith("UTC", StringComparison.Ordinal)) text = text[3..];
        if (text.Length < 2) return null;
        var fields = text[1..].Split(':');
        var hours = int.Parse(fields[0], CultureInfo.InvariantCulture);
        var minutes = fields.Length == 2 ? int.Parse(fields[1], CultureInfo.InvariantCulture) : 0;
        return hours > 14 || minutes > 59 || (hours == 14 && minutes != 0)
            ? null : TimeSpan.FromMinutes((text[0] == '-' ? -1 : 1) * (hours * 60 + minutes));
    }

    [GeneratedRegex(@"\A(?<year>[0-9]{4})(?:\s*年\s*(?<rest>[0-9]{1,2}\s*月\s*[0-9]{1,2}\s*[日号](?:\s*\(\s*(?:周|星期)[一二三四五六日天]\s*\))?(?:\s*(?:凌晨|早上|上午|中午|下午|傍晚|晚上))?\s*(?:之前|以前|前|截止)?)|(?<sep>[./])(?<rest>[0-9]{1,2}\k<sep>[0-9]{1,2}(?:\s*\(\s*(?:周|星期)[一二三四五六日天]\s*\))?(?:\s*(?:凌晨|早上|上午|中午|下午|傍晚|晚上))?\s*(?:之前|以前|前|截止)?))\z", RegexOptions.CultureInvariant, 250)]
    private static partial Regex ExplicitYearDate();

    [GeneratedRegex(@"\A" + DatePattern + @"(?:\s*(?:凌晨|早上|上午|中午|下午|傍晚|晚上))?\s*(?:之前|以前|前|截止)?\z", RegexOptions.CultureInvariant, 250)]
    private static partial Regex DateExpression();

    [GeneratedRegex(@"\A(?<dateCue>" + DatePattern + @")(?>[T \t\r\n]*)(?:(?<part>凌晨|早上|上午|中午|下午|傍晚|晚上)\s*)?(?<clockCue>(?<hour>[0-9]{1,2})(?::(?<minute>[0-9]{2})(?::(?<second>[0-9]{2}))?|[点时](?:(?<half>半)|(?<minute>[0-9]{1,2})分?|整)?)\s*(?<offset>Z|北京时间|UTC(?:[+-][0-9]{1,2}(?::[0-9]{2})?)?|[+-][0-9]{2}:[0-9]{2})?\s*(?:之前|以前|前|截止)?)\z", RegexOptions.CultureInvariant, 250)]
    private static partial Regex Expression();
}
