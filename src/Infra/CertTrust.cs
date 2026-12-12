using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using StrataTray.Domain;

namespace StrataTray.Infra
{
    // Stateless per-request TLS certificate pin evaluator (no global ServicePointManager state).
    static class CertTrust
    {
        public static RemoteCertificateValidationCallback CreateCallback(TlsPin pin, Action<RejectedCertInfo> onRejected)
        {
            return delegate(object sender, X509Certificate cert, X509Chain chain, SslPolicyErrors errors)
            {
                if (errors == SslPolicyErrors.None) return true;
                var req = sender as HttpWebRequest;
                if (cert == null || req == null || req.RequestUri == null) return false;
                string authority = req.RequestUri.Authority.ToLowerInvariant();
                return Evaluate(authority, cert, chain, errors, pin, onRejected);
            };
        }

        internal static bool Evaluate(
            string authority,
            X509Certificate cert,
            X509Chain chain,
            SslPolicyErrors errors,
            TlsPin pin,
            Action<RejectedCertInfo> onRejected)
        {
            if (errors == SslPolicyErrors.None) return true;
            if (cert == null || string.IsNullOrEmpty(authority)) return false;

            string normAuthority = authority.ToLowerInvariant();
            string hash = Fingerprint(cert);
            if (pin != null && !pin.IsEmpty && hash.Length > 0
                && string.Equals(normAuthority, pin.Authority, StringComparison.Ordinal)
                && string.Equals(hash, pin.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (onRejected != null)
            {
                var c2 = new X509Certificate2(cert);
                var problems = new List<string>();
                if ((errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                    problems.Add("인증서의 이름이 접속한 주소와 다르다");
                if ((errors & SslPolicyErrors.RemoteCertificateChainErrors) != 0 && chain != null)
                {
                    foreach (var st in chain.ChainStatus)
                    {
                        if (st.Status == X509ChainStatusFlags.UntrustedRoot || st.Status == X509ChainStatusFlags.PartialChain)
                            problems.Add("Windows가 아는 발급 기관이 서명하지 않았다 (자체 서명 인증서일 수 있다)");
                        else if (st.Status == X509ChainStatusFlags.NotTimeValid)
                            problems.Add("유효 기간이 지났거나 아직 시작되지 않았다");
                        else if (st.Status == X509ChainStatusFlags.Revoked)
                            problems.Add("발급 기관이 폐기한 인증서다");
                        else if (st.Status != X509ChainStatusFlags.NoError)
                            problems.Add(st.StatusInformation.Trim());
                    }
                }
                onRejected(new RejectedCertInfo
                {
                    Authority = normAuthority,
                    Subject = c2.Subject,
                    Issuer = c2.Issuer,
                    Sha256 = hash,
                    NotBefore = c2.NotBefore,
                    NotAfter = c2.NotAfter,
                    Problems = string.Join("\n", Distinct(problems))
                });
            }
            return false;
        }

        public static string Fingerprint(X509Certificate cert)
        {
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(cert.GetRawCertData())).Replace("-", ":");
        }

        static string[] Distinct(List<string> items)
        {
            var seen = new List<string>();
            foreach (var i in items) if (!seen.Contains(i)) seen.Add(i);
            return seen.ToArray();
        }
    }
}
