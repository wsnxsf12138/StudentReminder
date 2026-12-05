using System.Globalization;
using StudentReminder.Core;

namespace StudentReminder.QqLocal.Adapter;

/// <summary>Maps a raw <see cref="QqMessage"/> into the unified <see cref="NormalizedMessage"/> contract.</summary>
public static class QqMessageMapper
{
    public static NormalizedMessage Map(QqMessage message, string accountId, string conversationId,
        string conversationName, bool group, DateTimeOffset receivedAt)
    {
        var text = message.Text.Length <= MessageValidation.MaxTextLength
            ? message.Text
            : message.Text[..(char.IsHighSurrogate(message.Text[MessageValidation.MaxTextLength - 1])
                ? MessageValidation.MaxTextLength - 1 : MessageValidation.MaxTextLength)];
        var senderId = !string.IsNullOrEmpty(message.SenderQq) && message.SenderQq != "0"
            ? message.SenderQq
            : !string.IsNullOrEmpty(message.SenderUid) ? message.SenderUid
            : "unknown";
        return MessageValidation.Normalize(new NormalizedMessage
        {
            Source = "qq",
            Adapter = "qqlocal",
            AccountId = accountId,
            ConversationId = Cap(conversationId, 512),
            ConversationName = string.IsNullOrWhiteSpace(conversationName) ? conversationId : conversationName,
            ConversationType = group ? "group" : "private",
            MessageId = message.MsgId == 0 ? null : Cap(message.MsgId.ToString(CultureInfo.InvariantCulture), 512),
            SenderId = Cap(senderId, 512),
            SenderName = message.Sender,
            SentAt = NormalizeTimestamp(message.CreateTime, receivedAt),
            ReceivedAt = receivedAt,
            ContentType = "text",
            Text = text,
        });
    }

    private static string Cap(string value, int limit) =>
        value.Length <= limit ? value : value[..limit];

    private static DateTimeOffset NormalizeTimestamp(long raw, DateTimeOffset fallback)
    {
        if (raw is >= 1_000_000_000_000L and <= 99_999_999_999_999L)
            return DateTimeOffset.FromUnixTimeMilliseconds(raw);
        if (raw is >= 0 and <= 253_402_300_799L)
            return DateTimeOffset.FromUnixTimeSeconds(raw);
        return fallback;
    }
}
