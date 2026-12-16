using System.Buffers;
using System.Net;
using System.Text;

namespace SuperSearch;

public static class HtmlText
{
    public static string Inner(ReadOnlySpan<char> html)
    {
        if (html.IsEmpty) return "";

        var buffer = ArrayPool<char>.Shared.Rent(html.Length);
        int length = 0;
        bool inTag = false;

        try
        {
            for (int i = 0; i < html.Length; i++)
            {
                char c = html[i];

                if (inTag)
                {
                    if (c == '>') inTag = false;
                    continue;
                }

                if (c == '<')
                {
                    inTag = true;
                    if (length > 0 && buffer[length - 1] != ' ') buffer[length++] = ' ';
                    continue;
                }

                if (c == '\r' || c == '\n' || c == '\t')
                {
                    if (length > 0 && buffer[length - 1] != ' ') buffer[length++] = ' ';
                    continue;
                }

                if (c < ' ') continue;

                buffer[length++] = c;
            }

            if (length == 0) return "";

            var raw = new string(buffer, 0, length);
            var decoded = raw.IndexOf('&') >= 0 ? WebUtility.HtmlDecode(raw) : raw;
            return Collapse(decoded);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    public static string Collapse(string value)
    {
        int firstDouble = -1;
        for (int i = 1; i < value.Length; i++)
        {
            if (value[i] != ' ') continue;
            if (value[i - 1] == ' ')
            {
                firstDouble = i;
                break;
            }
        }

        string trimmed = value.Trim();
        if (firstDouble < 0) return trimmed;

        var sb = new StringBuilder(trimmed.Length);
        bool space = false;
        foreach (char c in trimmed)
        {
            if (c == ' ')
            {
                if (space) continue;
                space = true;
            }
            else
            {
                space = false;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Truncate(string value, int max)
    {
        if (value.Length <= max) return value;
        return string.Concat(value.AsSpan(0, max).TrimEnd(), "…");
    }

    static readonly string[] Tails = { "阅读更多", "Read more", "展开全文", "查看更多", "显示更多" };

    public static string TrimTail(string text)
    {
        if (text.Length == 0) return text;

        foreach (var tail in Tails)
        {
            int at = text.LastIndexOf(tail, StringComparison.OrdinalIgnoreCase);
            if (at < 20) continue;

            var head = text[..at].TrimEnd(' ', '…', '.', '·', '-', '—', '、', ',', ';');
            if (head.Length >= 20) return head;
        }

        return text;
    }
}
