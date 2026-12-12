using System;
using System.Collections.Generic;
using StrataTray.Domain;
using StrataTray.Domain.Chat;
using StrataTray.UI.Chat;

namespace StrataTray.App
{
    // What the chat with one instance consists of. Only ChatCoordinator touches it, on the UI thread (Kind is also read by workers).
    class ChatSession
    {
        public readonly string Id;
        public InstanceDescriptor Descriptor;
        public IChatServerInfo Info;
        public IChatTransport Transport;

        public IChatSurface Surface;          // null once discarded, or never opened
        public bool Ready;                    // the page has read everything it needs, the model's information included
        public bool Asking;                   // the server is being asked about its model
        public bool Usable;                   // it answered once, so the page may be written in; never taken back while the page lives
        public ChatFailure Why;               // why it is not usable yet
        public string Notice = "";            // shown instead of the page
        public ChatAction[] NoticeActions;

        public readonly Dictionary<int, IChatCall> Calls = new Dictionary<int, IChatCall>();
        public bool SavePending;              // an answer ended and the page has not said it is saved
        public bool Unread;                   // an answer ended out of sight
        public bool Unsent, Originals;        // what discarding the page would lose: see adapter.js
        public DateTime LastEnd = DateTime.MinValue, HiddenAt = DateTime.MinValue, PostponedUntil = DateTime.MinValue;
        public int Postponed;

        public string Band = "";
        public ChatAction BandAction;
        public string Model = "";
        public string RosterKey = "";
        volatile int kind;

        public ChatSession(string id) { Id = id; }

        public ServerKind Kind
        {
            get { return (ServerKind)kind; }
            set { kind = (int)value; }
        }
    }
}
