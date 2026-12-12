using System;
using System.Globalization;
using System.IO;
using System.Text;
using StrataTray.Domain;
using StrataTray.Domain.Chat;

namespace StrataTray.Infra.Chat
{
    // Diagnostic lines only: no conversation, picture, key or address. Never throws into the chat.
    class ChatLog
    {
        readonly object gate = new object();
        readonly string path;
        readonly long maxBytes;

        public ChatLog(string path, long maxBytes = 256 * 1024)
        {
            this.path = path;
            this.maxBytes = maxBytes;
        }

        public static string DefaultPath
        {
            get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StrataTray", "chat.log"); }
        }

        public void Request(string instanceId, ServerKind kind, int status, long ms, long sent, long received, string outcome)
        {
            Write(string.Join(" ", new[]
            {
                "request", Clean(instanceId), kind.ToString(), "status=" + status, "ms=" + ms,
                "sent=" + sent, "received=" + received, Clean(outcome)
            }));
        }

        public void Surface(string instanceId, string errorKind)
        {
            Write("surface " + Clean(instanceId) + " " + Clean(errorKind));
        }

        static string Clean(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s ?? "")
                if (sb.Length < 80) sb.Append(char.IsControl(c) || c == ' ' ? '_' : c);
            return sb.ToString();
        }

        void Write(string text)
        {
            lock (gate)
            {
                try
                {
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ", CultureInfo.InvariantCulture) + text + "\r\n";
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var file = new FileInfo(path);
                    if (file.Exists && file.Length + line.Length > maxBytes)
                    {
                        File.Delete(path + ".1");
                        File.Move(path, path + ".1");
                    }
                    File.AppendAllText(path, line, new UTF8Encoding(false));
                }
                catch { }
            }
        }
    }
}
