// 채팅 화면(third_party/strata-web)에 문서 시작 때 끼워 넣는 스크립트. 화면 파일은 고치지 않는다.
// 화면의 fetch("v1/chat/completions")만 웹 메시지로 트레이에 넘긴다. 키와 서버 주소는 여기에 오지 않는다.
//
// 메시지는 글자 한 덩이다. 첫 줄 "종류 번호", 둘째 줄부터 값.
//   화면 -> 트레이: chat(본문) abort saved ready broken(어긋난 것) escape press held("보내지않은첨부 원본", 0이나 1)
//   트레이 -> 화면: head("상태 형식") data(base64) end fail(문구) refresh gate("open"이나 "read")
// 2xx가 아닌 서버 응답은 트레이가 head 대신 fail로 보낸다.
// 화면의 어떤 이름에 기대는지는 tools/strata-web/contract.py에 적고 갱신 때마다 확인한다.
(() => {
  "use strict";
  // 이 스크립트는 하위 틀(답 안의 미리보기)에서도 실행된다. 최상위의 자기 이름이 아니면 아무것도 하지 않는다.
  if (window !== window.top || location.protocol !== "https:" ||
      !/^i-[0-9a-f]{16}\.stratatray\.invalid$/.test(location.host) ||
      !window.chrome || !window.chrome.webview) return;

  const CHAT_URL = "v1/chat/completions";
  const MAX_BODY = 48 * 1024 * 1024 - 64;
  const DRAFT_KEY ="stratatray.draft";
  const webview = window.chrome.webview;
  const realFetch = window.fetch.bind(window);
  const post = (type, id, value = "") => webview.postMessage(`${type} ${id}\n${value}`);
  const streams = new Map();
  let lastId = 0;

  // ---------------------------------------------------------------- 대화 요청
  function chatFetch(options) {
    return new Promise((resolve, reject) => {
      const id = ++lastId;
      const stream = {controller: null, resolve, reject};
      const signal = options.signal;
      const stop = () => {
        if (!streams.delete(id)) return;
        post("abort", id);
        const aborted = new DOMException("Aborted", "AbortError");
        if (stream.controller) stream.controller.error(aborted); else reject(aborted);
        reportSaved(id);
      };
      if (signal && signal.aborted) { reject(new DOMException("Aborted", "AbortError")); return; }
      if (signal) signal.addEventListener("abort", stop, {once: true});
      stream.cancel = stop;
      streams.set(id, stream);
      saveDraft();                                        // 화면이 입력칸을 비운 뒤다
      if (options.body.length > MAX_BODY) {               // 트레이는 이보다 긴 메시지를 받지 않는다(ChatBridge.MaxLength)
        streams.delete(id);
        onFail(stream, document.documentElement.lang === "ko"
          ? "보낼 내용이 너무 큽니다. 첨부를 줄이거나 새 채팅을 시작하세요." : "This is too large to send. Remove attachments or start a new chat.");
        reportSaved(id);
        return;
      }
      post("chat", id, options.body);
    });
  }

  window.fetch = (url, options) =>
    url === CHAT_URL && options && options.method === "POST" ? chatFetch(options) : realFetch(url, options);

  function onHead(stream, value) {
    const space = value.indexOf(" ");
    const body = new ReadableStream({
      start(controller) { stream.controller = controller; },
      cancel() { stream.cancel(); },
    });
    stream.resolve(new Response(body, {
      status: Number(value.slice(0, space)),
      headers: {"content-type": value.slice(space + 1)},
    }));
  }

  function onFail(stream, message) {
    if (!stream.controller) {
      stream.resolve(new Response(JSON.stringify({error: {message}}), {
        status: 502, headers: {"content-type": "application/json"},
      }));
      return;
    }
    // 화면은 오류가 나면 받은 글 대신 오류만 그린다. 받은 것이 있으면 멈춤으로 끝내 글을 남기고 이유는 알림으로 보인다.
    const got = busy && (busy.msg.text || busy.msg.reasoning);
    if (!got) { stream.controller.error(new Error(message)); return; }
    stream.controller.error(new DOMException("Aborted", "AbortError"));
    toast("error", tr("toast.requestFailed", "The request failed"), message, 10000);
  }

  webview.addEventListener("message", (event) => {
    if (typeof event.data !== "string") return;
    const line = event.data.indexOf("\n");
    const [type, idText] = (line < 0 ? event.data : event.data.slice(0, line)).split(" ");
    const value = line < 0 ? "" : event.data.slice(line + 1);
    if (type === "refresh") { loadHealth(); return; }
    if (type === "gate") { setLocked(value !== "open"); return; }

    const id = Number(idText);
    const stream = streams.get(id);
    if (!stream) return;
    if (type === "head") onHead(stream, value);
    else if (type === "data") {
      if (stream.controller) stream.controller.enqueue(Uint8Array.from(atob(value), (c) => c.charCodeAt(0)));
    } else if (type === "end") {
      streams.delete(id);
      if (stream.controller) stream.controller.close();
      else onFail(stream, "The server sent no answer.");
      reportSaved(id);
    } else if (type === "fail") {
      streams.delete(id);
      onFail(stream, value);
      reportSaved(id);
    }
  });

  // ---------------------------------------------------------------- 글이 저장됐는지 알리기
  // 화면이 답을 다 처리하고(busy 없음) 마지막 글이 저장소에 있는 것을 본 뒤에만 알린다.
  const sameEnd = (kept) => {
    const last = messages[messages.length - 1];
    if (!last) return true;
    const keptLast = kept && kept.length === messages.length ? kept[kept.length - 1] : null;
    return !!keptLast && keptLast.role === last.role && (keptLast.text || "") === (last.text || "");
  };
  async function isSaved() {
    if (busy || (listOn && !chat)) return false;           // 목록을 켜고 아직 저장소를 읽는 중
    if (!listOn) return sameEnd(store.get("chat", []));
    const kept = (await chatStore.all()).find((c) => c.id === chat.id);
    return sameEnd(kept && kept.messages);
  }
  async function reportSaved(id) {
    for (let i = 0; i < 100; i++) {
      await new Promise((r) => setTimeout(r, 100));
      if (await isSaved()) { post("saved", id); return; }
    }
  }

  // ---------------------------------------------------------------- 버리면 잃는 것
  // 저장소에는 글과 작은 미리보기만 남는다. 보내지 않은 첨부와, 다음 질문에 다시 실려 갈 원본이 있는지 트레이에 알린다.
  const isOriginal = (a) => a.url || typeof a.text === "string";
  const parts = (m) => [...(m.images || []), ...(m.files || [])];
  let reported = "0 0";
  function reportHeld() {
    const unsent = attachments.length > 0 || !!pending || !!panel;      // panel: 답을 고치는 중
    const held = `${unsent ? 1 : 0} ${messages.some((m) => parts(m).some(isOriginal)) ? 1 : 0}`;
    if (held === reported) return;
    reported = held;
    post("held", 0, held);
  }

  // 쓰기 시작할 때 알린다. 보낸 뒤에 알면 느린 모델에서는 이미 오래 기다린 다음이다.
  let warnedLost = false;
  function warnLost() {
    if (warnedLost || !messages.some((m) => parts(m).some((a) => !isOriginal(a)))) return;
    warnedLost = true;
    const ko = document.documentElement.lang === "ko";
    toast("warn", ko ? "앞의 첨부는 전달되지 않습니다" : "Earlier attachments will not be sent",
      ko ? "원본이 남아 있지 않습니다. 그것에 대해 물으려면 다시 붙여 주세요." : "Their contents are gone. Add them again to ask about them.", 10000);
  }

  // ---------------------------------------------------------------- 보내지 않은 글
  const input = () => document.getElementById("input");
  function saveDraft() {
    try {
      if (input().value) localStorage.setItem(DRAFT_KEY, input().value);
      else localStorage.removeItem(DRAFT_KEY);
    } catch (e) { /* 저장소가 막혔으면 초안만 잃는다 */ }
  }
  function restoreDraft() {
    let draft = null;
    try { draft = localStorage.getItem(DRAFT_KEY); } catch (e) { /* 위와 같다 */ }
    if (draft && !input().value) { input().value = draft; autosize(); }
  }

  // ---------------------------------------------------------------- 이미지를 못 읽는 모델에 붙여넣기
  // 화면은 이때 붙여넣기만 말없이 무시한다. 파일로 붙일 때의 안내를 그대로 부른다.
  // 글자가 함께 복사됐으면 글자는 붙으므로 안내하지 않는다.
  function explainPaste(event) {
    const data = event.clipboardData;
    if (health.images || !data || data.types.includes("text/plain")) return;
    const pictures = [...data.files].filter((f) => f.type.startsWith("image/"));
    if (pictures.length) addFiles(pictures.slice(0, 1));
  }

  // ---------------------------------------------------------------- 준비되기 전에는 막기
  // 트레이가 열어 줄 때까지 보내기로 이어지는 것을 모두 막는다. 막힌 동안에도 지난 대화는 읽고 복사할 수 있다.
  const BLOCKED = ["input", "attach-btn", "new-btn", "send-btn"];
  let locked = true;
  function setLocked(on) {
    locked = on;
    document.documentElement.dataset.stratatrayLocked = on ? "1" : "0";
    for (const id of BLOCKED) document.getElementById(id).inert = on;
    if (!on && document.activeElement === document.body) input().focus();   // 다른 것을 만지던 중이면 뺏지 않는다
  }
  for (const type of ["paste", "drop", "dragover", "submit"]) {
    window.addEventListener(type, (event) => {
      if (!locked) return;
      event.preventDefault();
      event.stopImmediatePropagation();
    }, true);
  }
  // 화면은 시작할 때 언어와 저장된 대화를 읽은 뒤 마지막으로 모델 정보를 받는다. 정보가 바뀌면 다 읽은 것이다.
  async function pageStarted() {
    const first = health;
    while (health === first) await new Promise((r) => setTimeout(r, 20));
  }

  // ---------------------------------------------------------------- 이 창에서 되지 않는 것 숨기기
  // 머리줄(상태는 트레이가 보임), "이 PC에서 돈다" 문구, 서버 설정을 바꾸는 스위치, MCP 도구 스위치
  const sheet = new CSSStyleSheet();
  sheet.replaceSync(`
    .st-header, #chat-empty-sub, #mcp-row, .toggle-row:has(#s-share) { display: none !important; }
    [data-stratatray-locked="1"] :is([data-msg-finish], [data-pending-now], .history-actions, #history-undo) { display: none !important; }
    [data-stratatray-locked="1"] :is(#input, #attach-btn, #new-btn, #send-btn) { opacity: .4; }
  `);
  document.adoptedStyleSheets = [...document.adoptedStyleSheets, sheet];

  // ---------------------------------------------------------------- 화면이 이 어댑터와 맞는지
  // busy·messages 같은 이름은 화면의 let 변수라 window에 없다. 불러 보아 없으면 예외가 난다.
  const CHECKS = {
    "#input": () => input(),
    "#composer": () => document.getElementById("composer"),
    "blocked controls": () => BLOCKED.every((id) => document.getElementById(id)),
    "#s-share": () => document.getElementById("s-share"),
    "chat fetch": () => generateReply.toString().includes(`fetch("${CHAT_URL}", {method: "POST"`),
    "loadHealth": () => typeof loadHealth === "function",
    "toast": () => typeof toast === "function",
    "tr": () => typeof tr === "function",
    "autosize": () => typeof autosize === "function",
    "addFiles": () => typeof addFiles === "function",
    "health": () => typeof health.images === "boolean",
    "busy": () => busy === null,
    "attachments": () => Array.isArray(attachments),
    "pending": () => pending === null,
    "messages": () => Array.isArray(messages),
    "store": () => typeof store.get === "function",
    "chatStore": () => typeof chatStore.all === "function",
    "#drawer": () => document.getElementById("drawer"),
    "panel": () => panel === null,
    "listOn": () => typeof listOn === "boolean",
  };
  function broken() {
    return Object.keys(CHECKS).filter((name) => {
      try { return !CHECKS[name](); } catch (e) { return true; }
    });
  }

  document.addEventListener("DOMContentLoaded", () => {
    const wrong = broken();
    if (wrong.length) { post("broken", 0, wrong.join(", ")); return; }
    setLocked(true);
    restoreDraft();
    input().addEventListener("paste", explainPaste);
    input().addEventListener("input", saveDraft);
    input().addEventListener("input", warnLost);
    setInterval(reportHeld, 500);
    // 화면이 보내거나 줄 세우면서 입력칸을 비운 것은 input 사건으로 오지 않는다
    for (const type of ["submit", "keydown", "click"]) document.addEventListener(type, () => setTimeout(saveDraft, 0));
    // 트레이의 메뉴는 이 화면 위의 클릭을 보지 못한다(다른 프로세스의 창이다). 눌렸음을 알려 열린 메뉴를 닫게 한다.
    window.addEventListener("pointerdown", () => post("press", 0), true);
    // 창을 닫는 Esc. 화면이 스스로 쓰는 Esc(설정 닫기, 글 고치기 취소, 한글 조합 취소)는 넘기지 않는다.
    window.addEventListener("keydown", (event) => {
      if (event.key !== "Escape" || event.isComposing || event.keyCode === 229) return;
      if (document.getElementById("drawer").dataset.open === "true" || panel || document.activeElement.closest(".chat-item__input")) return;
      post("escape", 0);
    }, true);
    pageStarted().then(() => post("ready", 0));
  });
})();
