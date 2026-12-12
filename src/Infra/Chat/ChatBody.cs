using System.Collections.Generic;
using System.Text;
using System.Web.Script.Serialization;

namespace StrataTray.Infra.Chat
{
    // The request body as the server should get it. Slow for pictures (megabytes of JSON): never on the UI thread.
    class ChatBody
    {
        public readonly byte[] Bytes;
        public readonly bool HasImages;

        ChatBody(byte[] bytes, bool hasImages)
        {
            Bytes = bytes;
            HasImages = hasImages;
        }

        // null when the page's text is not a JSON object.
        public static ChatBody Prepare(string text, string model)
        {
            var json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
            Dictionary<string, object> body;
            try { body = json.DeserializeObject(text) as Dictionary<string, object>; }
            catch { return null; }
            if (body == null) return null;

            if (!string.IsNullOrEmpty(model)) body["model"] = model;
            body.Remove("strata_mcp");           // the server may run MCP tools for requests that carry it

            return new ChatBody(Encoding.UTF8.GetBytes(json.Serialize(body)), FindImages(body));
        }

        static bool FindImages(object body)
        {
            foreach (var message in J.List(J.Get(body, "messages")))
                foreach (var part in J.List(J.Get(message, "content")))
                    if (J.Str(part, "type") == "image_url") return true;
            return false;
        }
    }
}
