using System;
using System.IO;
using System.Reflection;
using System.Text;
using StrataTray.Domain.Chat;

namespace StrataTray.UI.Chat
{
    class ChatReply
    {
        public readonly int Status;
        public readonly string Reason, ContentType, ExtraHeaders;
        public readonly byte[] Body;

        public ChatReply(int status, string reason, string contentType, byte[] body, string extraHeaders)
        {
            Status = status;
            Reason = reason;
            ContentType = contentType;
            Body = body ?? new byte[0];
            ExtraHeaders = extraHeaders;
        }

        public string Headers
        {
            get { return "Content-Type: " + ContentType + "\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff" + ExtraHeaders; }
        }
    }

    // Hands out the embedded chat page, untouched. Every other address of the page's own host gets a 404.
    class ChatAssets
    {
        // frame-src: the page's own cage for previews. connect-src: what request interception does not see (WebSocket).
        const string Csp = "\r\nContent-Security-Policy: frame-src 'none'; connect-src 'self'";

        readonly Func<string, byte[]> load;

        public ChatAssets(Func<string, byte[]> load = null)
        {
            this.load = load ?? Resource;
        }

        public static byte[] Resource(string name)
        {
            using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name))
            {
                if (s == null) return null;
                using (var copy = new MemoryStream())
                {
                    s.CopyTo(copy);
                    return copy.ToArray();
                }
            }
        }

        public string Adapter()
        {
            byte[] bytes = load("chat/adapter.js");
            if (bytes == null) throw new InvalidOperationException("adapter.js is not embedded");
            return Encoding.UTF8.GetString(bytes);
        }

        // path: the address's absolute path, still percent-encoded.
        public ChatReply Get(string path)
        {
            string name = NameFor(path);
            byte[] body = name != null ? load(name) : null;
            return body != null ? new ChatReply(200, "OK", TypeOf(name), body, Csp) : NotFound();
        }

        static string NameFor(string path)
        {
            if (string.IsNullOrEmpty(path) || path.IndexOfAny(new[] { '%', '\\', ':' }) >= 0 || path.Contains("..")) return null;
            if (path == "/") return "strata/web/index.html";
            if (path.StartsWith("/web/", StringComparison.Ordinal)) return "strata" + path;
            if (path.StartsWith("/fonts/", StringComparison.Ordinal)) return "strata/web" + path;   // tokens.css asks for ../fonts
            return null;
        }

        static string TypeOf(string name)
        {
            switch (Path.GetExtension(name))
            {
                case ".html": return "text/html; charset=utf-8";
                case ".js": return "text/javascript; charset=utf-8";
                case ".css": return "text/css; charset=utf-8";
                case ".json": return "application/json; charset=utf-8";
                case ".svg": return "image/svg+xml";
                case ".woff2": return "font/woff2";
                default: return "application/octet-stream";
            }
        }

        public static ChatReply NotFound() { return new ChatReply(404, "Not Found", "text/plain", null, ""); }
        public static ChatReply Forbidden() { return new ChatReply(403, "Forbidden", "text/plain", null, ""); }

        public static ChatReply Health(ChatServerState state)
        {
            string model = state.Model.Length > 0 ? state.Model : "Strata";
            return Json("{\"model\":" + Quote(model) + ",\"family\":" + (state.Family.Length > 0 ? Quote(state.Family) : "null")
                + ",\"images\":" + (state.AcceptsImages ? "true" : "false") + ",\"image_generation\":false}");
        }

        public static ChatReply Metrics() { return Json("{\"live\":{\"state\":\"idle\"}}"); }

        static ChatReply Json(string text) { return new ChatReply(200, "OK", "application/json; charset=utf-8", Encoding.UTF8.GetBytes(text), ""); }

        // This layer has no JSON library (test.cmd's UI gate), and needs only strings.
        internal static string Quote(string s)
        {
            var sb = new StringBuilder("\"");
            foreach (char c in s)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < ' ' || c > '~' || c == '<') sb.Append('\\').Append('u').Append(((int)c).ToString("x4"));
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }
    }
}
