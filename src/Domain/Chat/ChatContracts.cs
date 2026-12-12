using System;
using System.Threading;

namespace StrataTray.Domain.Chat
{
    enum ChatFailure
    {
        None,
        NoTarget,            // nothing to talk to (still searching, or no server is alive)
        Unreachable,
        GatewayDown,         // 502, 503, 504: a proxy answered, Strata did not
        ServerError,         // any other 5xx
        Unexpected,          // a redirect or any other 4xx
        NoModel,
        NoImages,
        KeyRejected,
        Forbidden,
        NotFound,
        Certificate,
        TooLarge,
        Interrupted,         // the answer broke off
        SurfaceUnavailable   // no WebView2 on this PC
    }

    // What went wrong, without wording: the UI layer owns the sentences. ServerText never holds the key or the address.
    class ChatProblem
    {
        public readonly ChatFailure Failure;
        public readonly ServerKind Kind;
        public readonly int Status;             // 0 when no HTTP answer came back
        public readonly string ServerText;
        public readonly long Size;              // TooLarge only
        public readonly long Limit;

        public ChatProblem(ChatFailure failure, ServerKind kind, int status = 0, string serverText = "", long size = 0, long limit = 0)
        {
            Failure = failure;
            Kind = kind;
            Status = status;
            ServerText = serverText ?? "";
            Size = size;
            Limit = limit;
        }
    }

    class ChatServerState
    {
        public readonly ServerKind Kind;
        public readonly string Model;           // the name to put in a request; "" when unknown
        public readonly string Family;          // "" when unknown
        public readonly bool? Images;           // null when the server does not say
        public readonly bool ModelMissing;      // the server answered and has no model to talk to
        public readonly ChatFailure Failure;    // why talking cannot work now; None also when the server just does not tell

        public ChatServerState(ServerKind kind, string model, string family, bool? images, bool modelMissing, ChatFailure failure = ChatFailure.None)
        {
            Failure = failure == ChatFailure.None && modelMissing ? ChatFailure.NoModel : failure;
            Kind = kind;
            Model = model ?? "";
            Family = family ?? "";
            Images = images;
            ModelMissing = modelMissing;
        }

        public static ChatServerState Unknown(ServerKind kind, ChatFailure failure = ChatFailure.None)
        {
            return new ChatServerState(kind, "", "", null, false, failure);
        }

        // A wrong "no" would block pictures that work; a wrong "yes" is refused by the server in plain sight.
        public bool AcceptsImages { get { return Images != false; } }
    }

    // One bound server's model name and abilities. Blocking: call it off the UI thread.
    interface IChatServerInfo
    {
        ChatServerState Read(CancellationToken ct);
    }

    // Called on a background thread, in order: Head, Data..., then End or Fail. Fail may come first. Nothing comes after Abort returns
    // except a call that had already begun.
    interface IChatListener
    {
        void Head(int status, string contentType);
        void Data(byte[] bytes);
        void End();
        void Fail(ChatProblem problem);
    }

    interface IChatCall
    {
        void Abort();
    }

    // One bound server's conversation channel. Disposing it aborts what is still running.
    interface IChatTransport : IDisposable
    {
        IChatCall Send(string body, IChatListener listener);
    }

    enum ChatTheme { Light, Dark }

    // The chat page on the screen. All members and events are UI-thread only.
    interface IChatSurface : IDisposable
    {
        void Open(string host, string language, ChatTheme theme);
        void ShowPage();
        void HidePage();
        void FocusInput();
        void SetTheme(ChatTheme theme);
        void Post(string message);

        event Action Ready;
        event Action<string> Broken;               // the page and adapter.js do not match: what is missing
        event Action<int, string> ChatRequested;   // id, body as the page wrote it
        event Action<int> AbortRequested;
        event Action<int> Saved;
        event Action<bool, bool> Held;             // has unsent attachments, has originals that only the open page keeps
        event Action Pressed;                      // the mouse went down on the page: open menus cannot see that
        event Action EscapePressed;
        event Action<Action<ChatServerState>> InfoRequested;   // answer on the UI thread, now or later
        event Action<string> Died;                 // the error's kind
        event Action<string> OpenFailed;           // a reason for ChatText.SurfaceUnavailable
    }
}
