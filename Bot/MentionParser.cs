using System.Text;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace AITelegramBot;

/// <summary>
/// Разбор упоминаний бота в сообщениях групп: «@бот, вопрос», «@бот» без текста,
/// ответ на сообщение бота и text_mention без username.
/// </summary>
public static class MentionParser
{
    public static bool IsMentioned(Message msg, long botId, string botUsername)
    {
        if (botId != 0 && msg.ReplyToMessage?.From?.Id == botId) return true;

        var text = msg.Text ?? msg.Caption ?? "";
        if (!string.IsNullOrEmpty(botUsername) &&
            text.Contains("@" + botUsername, StringComparison.OrdinalIgnoreCase))
            return true;

        var entities = msg.Entities ?? msg.CaptionEntities;
        if (entities is { } list)
        {
            foreach (var e in list)
            {
                if (e.Type == MessageEntityType.TextMention && e.User?.Id == botId) return true;
                if (e.Type == MessageEntityType.Mention && e.Offset >= 0 && e.Offset + e.Length <= text.Length)
                {
                    var mention = text.Substring(e.Offset, e.Length);
                    if (mention.Equals("@" + botUsername, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        return false;
    }

    /// <summary>
    /// Убирает из текста упоминание бота (и разметку text_mention):
    /// «@бот, что такое X» → «что такое X». Если остаётся только пунктуация — пустая строка.
    /// </summary>
    public static string Strip(Message msg, long botId, string botUsername)
    {
        var text = msg.Text ?? msg.Caption ?? "";
        if (text.Length == 0) return "";

        var ranges = new List<(int Start, int Length)>();
        var entities = msg.Entities ?? msg.CaptionEntities;
        if (entities is { } list)
        {
            foreach (var e in list)
            {
                if (e.Type is not (MessageEntityType.Mention or MessageEntityType.TextMention)) continue;
                if (e.Offset < 0 || e.Offset + e.Length > text.Length) continue;

                var piece = text.Substring(e.Offset, e.Length);
                var isBot = e.Type == MessageEntityType.TextMention
                    ? e.User?.Id == botId
                    : string.Equals(piece, "@" + botUsername, StringComparison.OrdinalIgnoreCase);
                if (isBot) ranges.Add((e.Offset, e.Length));
            }
        }

        // упоминание могло прийти без разметки (например, в подписи к медиа)
        if (ranges.Count == 0 && !string.IsNullOrEmpty(botUsername))
        {
            var needle = "@" + botUsername;
            var from = 0;
            int idx;
            while ((idx = text.IndexOf(needle, from, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                ranges.Add((idx, needle.Length));
                from = idx + needle.Length;
            }
        }

        if (ranges.Count == 0) return text.Trim();

        var sb = new StringBuilder(text);
        foreach (var (start, length) in ranges.OrderByDescending(r => r.Start))
            sb.Remove(start, length);

        var cleaned = sb.ToString().Trim()
            .TrimStart(',', ':', ';', '-', '—', '–', '!', '?', '.', ' ');

        // после удаления упоминания могло остаться двойное пробел-место
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned, @"[ \t]{2,}", " ");
        return cleaned.Trim();
    }
}
