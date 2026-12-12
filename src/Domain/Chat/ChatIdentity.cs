using System;
using System.Security.Cryptography;
using System.Text;

namespace StrataTray.Domain.Chat
{
    // The page's host name decides where its chats are kept, so it follows the instance ID and not its address or key.
    // adapter.js refuses to run under any other shape of name.
    static class ChatIdentity
    {
        public static string HostFor(string instanceId)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(instanceId ?? ""));
                var hex = new StringBuilder(16);
                for (int i = 0; i < 8; i++) hex.Append(hash[i].ToString("x2"));
                return "i-" + hex + ".stratatray.invalid";
            }
        }
    }
}
