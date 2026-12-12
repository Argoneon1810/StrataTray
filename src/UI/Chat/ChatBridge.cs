using System;
using System.Globalization;

namespace StrataTray.UI.Chat
{
    enum ChatMessageKind { Chat, Abort, Saved, Ready, Broken, Escape, Press, Held }

    class ChatMessage
    {
        public readonly ChatMessageKind Kind;
        public readonly int Id;
        public readonly string Value;

        public ChatMessage(ChatMessageKind kind, int id, string value)
        {
            Kind = kind;
            Id = id;
            Value = value;
        }
    }

    // Reads what the page sent: "kind id" on the first line, the value after it. The value is passed on unread.
    static class ChatBridge
    {
        public const int MaxLength = 48 * 1024 * 1024;

        // null for anything that is not a message of ours from the page's own top document.
        public static ChatMessage Read(string source, string host, string text)
        {
            Uri uri;
            if (!Uri.TryCreate(source ?? "", UriKind.Absolute, out uri)) return null;
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || string.IsNullOrEmpty(host) || uri.Host != host) return null;
            if (string.IsNullOrEmpty(text) || text.Length > MaxLength) return null;

            int line = text.IndexOf('\n');
            if (line < 3 || line > 40) return null;
            int space = text.IndexOf(' ', 0, line);
            if (space <= 0) return null;

            int id;
            if (!int.TryParse(text.Substring(space + 1, line - space - 1), NumberStyles.None, CultureInfo.InvariantCulture, out id)) return null;
            ChatMessageKind kind;
            switch (text.Substring(0, space))
            {
                case "chat": kind = ChatMessageKind.Chat; break;
                case "abort": kind = ChatMessageKind.Abort; break;
                case "saved": kind = ChatMessageKind.Saved; break;
                case "ready": kind = ChatMessageKind.Ready; break;
                case "broken": kind = ChatMessageKind.Broken; break;
                case "escape": kind = ChatMessageKind.Escape; break;
                case "press": kind = ChatMessageKind.Press; break;
                case "held": kind = ChatMessageKind.Held; break;
                default: return null;
            }
            return new ChatMessage(kind, id, text.Substring(line + 1));
        }

        public static string Head(int id, int status, string contentType) { return Make("head", id, status.ToString(CultureInfo.InvariantCulture) + " " + contentType); }
        public static string Data(int id, byte[] bytes) { return Make("data", id, Convert.ToBase64String(bytes)); }
        public static string End(int id) { return Make("end", id, ""); }
        public static string Fail(int id, string message) { return Make("fail", id, message); }
        public static string Gate(bool open) { return Make("gate", 0, open ? "open" : "read"); }
        public static string Refresh() { return Make("refresh", 0, ""); }

        static string Make(string kind, int id, string value)
        {
            return kind + " " + id.ToString(CultureInfo.InvariantCulture) + "\n" + value;
        }
    }
}
