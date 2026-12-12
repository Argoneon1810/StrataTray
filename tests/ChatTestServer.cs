using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

namespace StrataTray.Tests
{
    class ChatTestRequest
    {
        public string Method, Path, Head;
        public byte[] Body;
        public string Text { get { return Encoding.UTF8.GetString(Body); } }
        public bool HasHeader(string name) { return Head.IndexOf("\r\n" + name + ":", StringComparison.OrdinalIgnoreCase) >= 0; }
    }

    // A raw loopback server: the handler writes whatever bytes it wants, so a test can stream, stall, cut or reset.
    class ChatTestServer : IDisposable
    {
        readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        readonly X509Certificate2 certificate;
        readonly Action<ChatTestRequest, Stream, Socket> handler;
        volatile bool stopped;

        public readonly List<ChatTestRequest> Requests = new List<ChatTestRequest>();
        public readonly string BaseUrl;

        public ChatTestServer(Action<ChatTestRequest, Stream, Socket> handler, X509Certificate2 certificate = null)
        {
            this.handler = handler;
            this.certificate = certificate;
            listener.Start();
            BaseUrl = (certificate != null ? "https" : "http") + "://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port;
            new Thread(Accept) { IsBackground = true }.Start();
        }

        public ChatTestRequest[] Copy() { lock (Requests) return Requests.ToArray(); }

        void Accept()
        {
            while (!stopped)
            {
                TcpClient client;
                try { client = listener.AcceptTcpClient(); } catch { return; }
                new Thread(delegate()
                {
                    try { using (client) Serve(client); } catch { }
                }) { IsBackground = true }.Start();
            }
        }

        void Serve(TcpClient client)
        {
            client.NoDelay = true;
            Stream stream = client.GetStream();
            if (certificate != null)
            {
                var tls = new SslStream(stream);
                tls.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                stream = tls;
            }
            var head = new List<byte>();
            int b;
            while ((b = stream.ReadByte()) >= 0)
            {
                head.Add((byte)b);
                int n = head.Count;
                if (n >= 4 && head[n - 1] == 10 && head[n - 2] == 13 && head[n - 3] == 10 && head[n - 4] == 13) break;
            }
            if (b < 0) return;
            var r = new ChatTestRequest { Head = Encoding.ASCII.GetString(head.ToArray()) };
            string[] first = r.Head.Split(new[] { "\r\n" }, StringSplitOptions.None)[0].Split(' ');
            r.Method = first[0];
            r.Path = first[1];
            int length = 0;
            foreach (string line in r.Head.Split(new[] { "\r\n" }, StringSplitOptions.None))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)) length = int.Parse(line.Substring(15));
            r.Body = new byte[length];
            for (int at = 0, n; at < length && (n = stream.Read(r.Body, at, length - at)) > 0; at += n) { }
            lock (Requests) Requests.Add(r);
            handler(r, stream, client.Client);
        }

        public static void Write(Stream stream, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush();
        }

        public static void Reply(Stream stream, int status, string body, string extraHead = "")
        {
            Write(stream, "HTTP/1.1 " + status + " X\r\nContent-Type: application/json\r\nContent-Length: " + Encoding.UTF8.GetByteCount(body)
                + "\r\n" + extraHead + "Connection: close\r\n\r\n" + body);
        }

        public static void StartEvents(Stream stream)
        {
            Write(stream, "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nTransfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        }

        public static void Event(Stream stream, string data)
        {
            string text = "data: " + data + "\n\n";
            Write(stream, Encoding.UTF8.GetByteCount(text).ToString("x") + "\r\n" + text + "\r\n");
        }

        public static void EndEvents(Stream stream)
        {
            Event(stream, "[DONE]");
            Write(stream, "0\r\n\r\n");
        }

        public static void Reset(Socket socket)
        {
            socket.LingerState = new LingerOption(true, 0);
            socket.Close();
        }

        public static X509Certificate2 SelfSigned()
        {
            using (var key = RSA.Create())
            {
                key.KeySize = 2048;
                var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using (var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1)))
                    return new X509Certificate2(cert.Export(X509ContentType.Pfx));   // SslStream needs the key in a key container
            }
        }

        public void Dispose()
        {
            stopped = true;
            try { listener.Stop(); } catch { }
        }
    }
}
