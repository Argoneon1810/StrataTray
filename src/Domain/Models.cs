using System;
using System.Net;

namespace StrataTray.Domain
{
    class TlsPin
    {
        public static readonly TlsPin None = new TlsPin("", "");

        public readonly string Authority;
        public readonly string Sha256;

        public TlsPin(string authority, string sha256)
        {
            Authority = (authority ?? "").Trim().ToLowerInvariant();
            Sha256 = (sha256 ?? "").Trim();
        }

        public bool IsEmpty
        {
            get { return Authority.Length == 0 || Sha256.Length == 0; }
        }

        public bool SameAs(TlsPin other)
        {
            if (other == null) return IsEmpty;
            return string.Equals(Authority, other.Authority, StringComparison.Ordinal)
                && string.Equals(Sha256, other.Sha256, StringComparison.OrdinalIgnoreCase);
        }
    }

    class RejectedCertInfo
    {
        public string Authority, Subject, Issuer, Sha256, Problems;
        public DateTime NotBefore, NotAfter;
    }

    class ConnectionTarget
    {
        public readonly string BaseUrl;
        public readonly string ApiKey;
        public readonly TlsPin Pin;

        public ConnectionTarget(string baseUrl, string apiKey)
            : this(baseUrl, apiKey, TlsPin.None)
        {
        }

        public ConnectionTarget(string baseUrl, string apiKey, TlsPin pin)
        {
            BaseUrl = baseUrl ?? "";
            ApiKey = apiKey ?? "";
            Pin = pin ?? TlsPin.None;
        }

        public bool SameConnectionAs(ConnectionTarget other)
        {
            return other != null
                && string.Equals(BaseUrl, other.BaseUrl, StringComparison.Ordinal)
                && string.Equals(ApiKey, other.ApiKey, StringComparison.Ordinal)
                && Pin.SameAs(other.Pin);
        }

        // "host:port", lower case: the key a pinned certificate belongs to.
        public static string AuthorityOf(string baseUrl)
        {
            Uri uri;
            return Uri.TryCreate(baseUrl ?? "", UriKind.Absolute, out uri) ? uri.Authority.ToLowerInvariant() : "";
        }

        // IPv6-safe lowercase host name (without brackets for IPv6 literals, e.g. "::1").
        public static string HostOf(string baseUrl)
        {
            Uri uri;
            if (!Uri.TryCreate(baseUrl ?? "", UriKind.Absolute, out uri)) return "";
            string host = (uri.Host ?? "").Trim().ToLowerInvariant();
            if (host.Length >= 2 && host[0] == '[' && host[host.Length - 1] == ']')
                host = host.Substring(1, host.Length - 2);
            IPAddress ip;
            if (IPAddress.TryParse(host, out ip))
                return ip.ToString().ToLowerInvariant();
            return host;
        }

        public static int PortOf(string baseUrl)
        {
            Uri uri;
            return Uri.TryCreate(baseUrl ?? "", UriKind.Absolute, out uri) ? uri.Port : 0;
        }

        public static bool IsLoopback(string baseUrl)
        {
            string host = HostOf(baseUrl);
            if (host == "127.0.0.1" || host == "localhost" || host == "::1") return true;
            IPAddress ip;
            return IPAddress.TryParse(host, out ip) && ip.Equals(IPAddress.IPv6Loopback);
        }

        // Comparison-only normalized key folding loopback aliases (127.0.0.1, localhost, [::1]) into 127.0.0.1.
        public static string CanonicalKey(string baseUrl)
        {
            string norm = NormalizeBase(baseUrl);
            if (norm.Length == 0) return "";
            Uri uri;
            if (!Uri.TryCreate(norm, UriKind.Absolute, out uri)) return "";
            string scheme = uri.Scheme.ToLowerInvariant();
            string path = (uri.AbsolutePath ?? "").TrimEnd('/');
            if (IsLoopback(norm))
            {
                string portPart = uri.IsDefaultPort ? "" : ":" + uri.Port;
                return scheme + "://127.0.0.1" + portPart + path;
            }
            return scheme + "://" + uri.Authority.ToLowerInvariant() + path;
        }

        // Accepts "127.0.0.1:8080", "https://host:port/", ".../v1/chat/completions", ".../#monitor"
        // and returns scheme://host:port (plus any reverse-proxy prefix) with no trailing slash.
        public static string NormalizeBase(string input)
        {
            var s = (input ?? "").Trim();
            if (s.Length == 0) return "";
            if (s.IndexOf("://", StringComparison.Ordinal) < 0) s = "http://" + s;
            Uri uri;
            if (!Uri.TryCreate(s, UriKind.Absolute, out uri)) return "";
            var path = uri.AbsolutePath;
            string[] cuts = { "/v1", "/metrics", "/status", "/health", "/api" };
            foreach (var c in cuts)
            {
                int i = path.IndexOf(c, StringComparison.OrdinalIgnoreCase);
                if (i >= 0 && (i + c.Length == path.Length || path[i + c.Length] == '/')) path = path.Substring(0, i);
            }
            return (uri.Scheme + "://" + uri.Authority + path).TrimEnd('/');
        }
    }
}
