using StudentReminder.Core;

namespace StudentReminder.WxLocal.Adapter;

/// <summary>Maps a raw <see cref="WxMessage"/> into the unified <see cref="NormalizedMessage"/> contract.</summary>
public static class WxMessageMapper
{
    public static NormalizedMessage Map(WxMessage message, string accountId, string conversationId,
        DateTimeOffset receivedAt, string? conversationName = null)
    {
        var text = message.Text.Length <= MessageValidation.MaxTextLength
            ? message.Text
            : message.Text[..(char.IsHighSurrogate(message.Text[MessageValidation.MaxTextLength - 1])
                ? MessageValidation.MaxTextLength - 1 : MessageValidation.MaxTextLength)];
        return MessageValidation.Normalize(new NormalizedMessage
        {
            Source = "wechat",
            Adapter = "wxlocal",
            AccountId = accountId,
            ConversationId = Cap(conversationId, 512),
            ConversationName = string.IsNullOrWhiteSpace(conversationName) ? conversationId : conversationName,
            ConversationType = conversationId.EndsWith("@chatroom", StringComparison.Ordinal) ? "group" : "private",
            MessageId = string.IsNullOrWhiteSpace(message.ServerId) || message.ServerId == "0" ? null : Cap(message.ServerId, 512),
            SenderId = string.IsNullOrEmpty(message.SenderWxid) ? "unknown" : Cap(message.SenderWxid, 512),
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
