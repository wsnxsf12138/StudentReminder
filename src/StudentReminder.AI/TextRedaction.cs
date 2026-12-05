using System.Text;
using System.Text.RegularExpressions;

namespace StudentReminder.AI;

public static partial class AnalysisText
{
    public static string Prepare(string text)
    {
        string sanitized;
        try { sanitized = Sensitive().Replace(text, "[已隐藏]"); }
        catch (RegexMatchTimeoutException) { return "[内容已隐藏]"; }
        var length = Math.Min(sanitized.Length, Core.AiLimits.MaxTextLength);
        if (length < sanitized.Length && char.IsHighSurrogate(sanitized[length - 1])) length--;
        return sanitized[..length];
    }

    public static bool IsRelevant(string text) => Terms().IsMatch(text) ||
        (Timing().IsMatch(text) && Action().IsMatch(text));

    public static bool HasProtectedSignal(string text) => IsRelevant(text) || ProtectedTime().IsMatch(text);
    public static bool IsContextFollowUp(string text) => FollowUp().IsMatch(text);
    public static bool IsImportantNotice(string text) => ImportantNotice().IsMatch(text);

    [GeneratedRegex("重要|务必|必须|全体|所有人|统一|必填|逾期|上交|提交|填报|登记表", RegexOptions.CultureInvariant)]
    private static partial Regex ImportantNotice();

    [GeneratedRegex(@"补充|还是|改到|改成|延期|取消|照旧|按刚才|^\s*[0-9]{1,2}(?:[点时]|[:：][0-5][0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex FollowUp();

    [GeneratedRegex(@"\d{1,2}(?:[点时]|[:：][0-5]\d)|\d{4}-\d{1,2}-\d{1,2}|\d{1,2}月\d{1,2}[日号]|(?:周|星期)[一二三四五六日天]|今天|明天|后天|今晚|改到|取消|延后|提前|照旧|顺延|推迟", RegexOptions.CultureInvariant)]
    private static partial Regex ProtectedTime();

    [GeneratedRegex(
        @"(?:(?:https?|weixin)://|mailto:)[^\s<>，。；！、]+|" +
        @"(?<![A-Za-z0-9_.+-])(?:www\.|(?:wjx\.cn|docs\.qq\.com|jinshuju\.net)/)[^\s<>，。；！、]+|" +
        @"(?<![A-Za-z0-9_.+-])[A-Za-z0-9_.+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)*\.[A-Za-z]{2,}(?![A-Za-z0-9_])|" +
        @"(?<![A-Za-z0-9_])(?:wxid_[A-Za-z0-9_]+|sk-[A-Za-z0-9_-]{8,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,})(?![A-Za-z0-9_])|" +
        @"(?<![0-9])(?:[1-9][0-9]{16}[0-9Xx]|(?:\+?86[ -]?|0086[ -]?)?1[3-9][0-9](?:[ -]?[0-9]{4}){2})(?![0-9])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex Sensitive();

    [GeneratedRegex("作业|补测|考试|测验|报告|提交|截止|报名|预约|抢票|抢名额|候补|缴费|开会|会议|讲座|报告会|学术报告|签到|竞赛|班会|改期|延期|取消|通知|公告|公示|通告|活动|问卷|填报|信息采集|登记表|打印|上交|材料收集", RegexOptions.CultureInvariant)]
    private static partial Regex Terms();

    [GeneratedRegex(@"明天|后天|今晚|周[一二三四五六日天]|[0-9]{1,2}(?:点|月|:[0-9]{2})", RegexOptions.CultureInvariant)]
    private static partial Regex Timing();

    [GeneratedRegex("交|到|带|参加|集合|完成|召开|领取|上传|填写|准备|记得", RegexOptions.CultureInvariant)]
    private static partial Regex Action();
}
