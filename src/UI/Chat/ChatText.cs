using System.Collections.Generic;
using System.Globalization;
using StrataTray.Domain;
using StrataTray.Domain.Chat;

namespace StrataTray.UI.Chat
{
    enum ChatAction { None, SwitchServer, Retry, OpenSettings, InstallRuntime, OpenFull, Reopen }

    // Every sentence the chat shows.
    static class ChatText
    {
        public const string Opening = "채팅을 여는 중";
        public const string Asking = "모델 정보를 확인하는 중";
        public const string Searching = "서버를 찾는 중입니다.";
        public const string NoServer = "켜져 있는 Strata가 없습니다.";
        public const string Died = "채팅 화면이 멈춰서 닫았습니다.\n저장된 글은 남아 있습니다.";
        public const string SettingsChanged = "서버 설정이 바뀌어 답을 멈췄습니다. 다시 보내세요.";
        public const string LicenseTitle = "StrataTray 라이선스";

        public const string NotReady = "아직 보낼 수 없습니다. 위의 안내가 사라진 뒤 다시 보내세요.";
        public const string NotSaved = "저장되지 않은 대화 · 저장 단추로 파일에 남기세요";
        public const string SaveCancelled = "저장하지 않았습니다.";

        public static string AskBeforeApplying(IList<string> lost, IList<string> split)
        {
            string text = "";
            if (lost.Count > 0)
                text += "다음 서버의 채팅에 받는 중이거나 아직 보지 않은 답, 보내지 않은 글이나 첨부가 있습니다. 저장하면 사라집니다.\n  " + string.Join(", ", lost) + "\n\n";
            if (split.Count > 0)
                text += "다음 기본 서버와 같은 주소를 등록했습니다. 앞으로의 채팅은 새 대화로 시작하고, 지난 대화는 등록한 항목을 지우면 다시 보입니다.\n  " + string.Join(", ", split) + "\n\n";
            return text + "그래도 저장할까요?";
        }

        public static string ModelChanged(string model) { return "모델이 바뀌었습니다: " + model; }

        public static string Broken(string names)
        {
            return "담은 채팅 화면이 이 버전과 맞지 않아 쓸 수 없습니다. (" + names + ")";
        }

        public static string SurfaceUnavailable(string reason)
        {
            switch (reason)
            {
                case "runtime": return "이 PC에 WebView2 런타임이 없어 채팅을 쓸 수 없습니다.";
                case "platform": return "채팅은 64비트 Windows(x64)와 .NET Framework 4.6.2 이상에서 쓸 수 있습니다.";
                case "loader": return "채팅 부품을 풀어 둘 자리에 쓰지 못했습니다. 백신이나 폴더 권한을 확인하세요.\n%LOCALAPPDATA%\\StrataTray\\webview2";
                default: return "채팅 화면을 열지 못했습니다. (" + reason + ")\n대화가 저장되는 폴더를 쓸 수 있는지 확인하세요.\n%LOCALAPPDATA%\\StrataTray\\chat";
            }
        }

        // The sentence inside the conversation. It ends with where to go next: the page has no button of ours.
        public static string For(ChatProblem p)
        {
            switch (p.Failure)
            {
                case ChatFailure.NoTarget: return NoServer;
                case ChatFailure.Unreachable: return "서버에 닿지 못했습니다. 서버가 켜져 있는지 확인하세요.";
                case ChatFailure.GatewayDown: return "앞의 프록시는 살아 있지만 Strata가 답하지 않습니다. 그 PC의 Strata가 켜져 있는지 확인하세요.";
                case ChatFailure.ServerError: return "서버가 오류를 냈습니다. (" + p.Status + Said(p) + ")";
                case ChatFailure.Unexpected: return "예상하지 못한 응답입니다. 주소가 맞는지 확인하세요. (" + p.Status + Said(p) + ")";
                case ChatFailure.NoModel: return "모델이 올라가 있지 않습니다. Strata에서 모델을 올린 뒤 다시 보내세요.";
                case ChatFailure.NoImages: return "이 모델은 이미지를 읽지 못합니다. 이미지를 빼고 보내거나 모델을 바꾸세요.";
                case ChatFailure.KeyRejected: return "API 키가 거부됐습니다. 설정에서 키를 확인하세요.";
                case ChatFailure.Forbidden: return "서버나 프록시가 요청을 거절했습니다. (403" + Said(p) + ")";
                case ChatFailure.NotFound:
                    return p.Kind == ServerKind.Legacy
                        ? "이 버전의 Strata는 /v1 대화를 지원하지 않을 수 있습니다. 프록시가 있다면 /v1을 넘기는지 확인하세요."
                        : "이 주소에서 /v1 대화를 찾지 못했습니다. 프록시가 /v1을 넘기는지 확인하세요.";
                case ChatFailure.Certificate: return "인증서가 등록한 것과 다르거나 신뢰되지 않아 보내지 않았습니다. 설정에서 인증서를 확인하세요.";
                case ChatFailure.TooLarge:
                    return p.Limit > 0
                        ? "보낼 내용이 너무 큽니다. (" + Mb(p.Size) + ", 한도 " + Mb(p.Limit) + ") 첨부를 줄이거나 새 채팅을 시작하세요."
                        : "보낼 내용이 너무 커서 서버가 받지 않았습니다. (" + Mb(p.Size) + ") 첨부를 줄이거나 새 채팅을 시작하세요.";
                case ChatFailure.Interrupted: return "답을 받는 중 연결이 끊겼습니다. 받은 데까지 남깁니다.";
                default: return SurfaceUnavailable("runtime");
            }
        }

        public static ChatAction ActionFor(ChatFailure failure)
        {
            switch (failure)
            {
                case ChatFailure.NoTarget:
                case ChatFailure.Unreachable:
                case ChatFailure.GatewayDown:
                case ChatFailure.NoModel: return ChatAction.SwitchServer;
                case ChatFailure.KeyRejected:
                case ChatFailure.Certificate: return ChatAction.OpenSettings;
                default: return ChatAction.None;
            }
        }

        // The one line above the chat; clicking it does the action.
        public static string Band(ChatFailure failure)
        {
            switch (ActionFor(failure))
            {
                case ChatAction.SwitchServer: return failure == ChatFailure.NoModel ? "모델 없음 · 다른 서버 고르기 ▾" : "서버 연결 안 됨 · 다른 서버 고르기 ▾";
                case ChatAction.OpenSettings: return failure == ChatFailure.Certificate ? "인증서 확인 필요 · 설정 열기" : "API 키 거부됨 · 설정 열기";
                default: return "";
            }
        }

        // While the chat can only be read, because it could not work when it was opened.
        public static ChatAction LockAction(ChatFailure failure)
        {
            return ActionFor(failure) == ChatAction.OpenSettings ? ChatAction.OpenSettings : ChatAction.Retry;
        }

        public static string LockBand(ChatFailure failure)
        {
            if (LockAction(failure) == ChatAction.OpenSettings) return Band(failure);
            return failure == ChatFailure.NoModel ? "읽기만 가능 · 모델 없음 · 다시 시도" : "읽기만 가능 · 서버 연결 안 됨 · 다시 시도";
        }

        public static string Label(ChatAction action)
        {
            switch (action)
            {
                case ChatAction.SwitchServer: return "다른 서버 고르기";
                case ChatAction.Retry: return "다시 시도";
                case ChatAction.OpenSettings: return "설정 열기";
                case ChatAction.InstallRuntime: return "설치 안내 열기";
                case ChatAction.OpenFull: return "전체 모니터 열기";
                case ChatAction.Reopen: return "다시 열기";
                default: return "";
            }
        }

        static string Said(ChatProblem p) { return p.ServerText.Length > 0 ? ": " + p.ServerText : ""; }

        static string Mb(long bytes) { return (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + "MB"; }
    }
}
