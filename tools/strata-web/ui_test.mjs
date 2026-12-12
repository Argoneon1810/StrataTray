// 받아온 화면과 실제 adapter.js를 임시 프로필의 숨은 Edge에서 시험한다. 트레이와 WebView2가 할 일은 이 파일의 대역이 한다.
//   node ui_test.mjs <화면 폴더> <python>
// 로컬 포트는 흉내 서버와 Edge 조종용뿐이고, 화면은 트레이와 같은 가짜 이름으로 뜬다(요청을 가로채 답함).
import {spawn, spawnSync} from "node:child_process";
import {existsSync, mkdtempSync, readFileSync, rmSync} from "node:fs";
import {tmpdir} from "node:os";
import {dirname, extname, join, normalize, sep} from "node:path";
import {fileURLToPath} from "node:url";

const [webDir, python = "python"] = process.argv.slice(2);
const here = dirname(fileURLToPath(import.meta.url));
const adapter = readFileSync(join(here, "../../src/UI/Chat/adapter.js"), "utf8");
const HOST_A = "i-00000000000000aa.stratatray.invalid", HOST_B = "i-00000000000000bb.stratatray.invalid";
const CSP = "frame-src 'none'; connect-src 'self'";
// 화면이 묻지만 트레이가 404로 답해 기능을 끄는 주소. 이것 말고 실패하는 요청이 있으면 시험이 깨진다.
const OFF = new Set(["/mcp", "/config", "/settings", "/api/expert-heat"]);
const TYPES = {".html": "text/html; charset=utf-8", ".js": "text/javascript; charset=utf-8", ".css": "text/css; charset=utf-8",
  ".json": "application/json; charset=utf-8", ".svg": "image/svg+xml", ".woff2": "font/woff2"};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

let failed = 0, passed = 0;
function ok(condition, name, detail = "") {
  if (condition) passed++; else failed++;
  console.log(`  [${condition ? "PASS" : "FAIL"}] ${name}${condition || detail === "" ? "" : ` (${typeof detail === "string" ? detail : JSON.stringify(detail)})`}`);
}
async function until(check, ms = 8000) {
  for (const end = Date.now() + ms; Date.now() < end; await sleep(50)) { const v = await check(); if (v) return v; }
  return false;
}

// ------------------------------------------------------------------ 흉내 서버
async function startServer() {
  const proc = spawn(python, [join(here, "fake_server.py")], {stdio: ["ignore", "pipe", "inherit"]});
  const port = await new Promise((done, no) => {
    let text = "";
    proc.stdout.on("data", (d) => { text += d; const m = text.match(/PORT (\d+)/); if (m) done(+m[1]); });
    proc.on("error", no);
    setTimeout(() => no(new Error("fake server did not start")), 10000).unref();
  });
  return {proc, base: `http://127.0.0.1:${port}`};
}

// ------------------------------------------------------------------ 숨은 Edge
async function startEdge() {
  const exe = [process.env["ProgramFiles(x86)"], process.env.ProgramFiles].filter(Boolean)
    .map((p) => join(p, "Microsoft/Edge/Application/msedge.exe")).find(existsSync);
  if (!exe) throw new Error("Edge not found");
  const profile = mkdtempSync(join(tmpdir(), "strata-web-test-"));
  const proc = spawn(exe, ["--headless=new", "--remote-debugging-port=0", `--user-data-dir=${profile}`, "--no-first-run",
    "--disable-sync", "--disable-extensions", "--window-size=340,466", "about:blank"], {stdio: ["ignore", "ignore", "pipe"]});
  const port = await new Promise((done, no) => {
    let text = "";
    proc.stderr.on("data", (d) => { text += d; const m = text.match(/ws:\/\/[^:]+:(\d+)/); if (m) done(+m[1]); });
    proc.on("error", no);
    setTimeout(() => no(new Error("Edge did not start")), 20000).unref();
  });
  const tab = (await (await fetch(`http://127.0.0.1:${port}/json`)).json()).find((t) => t.type === "page");
  const ws = new WebSocket(tab.webSocketDebuggerUrl);
  await new Promise((r) => { ws.onopen = r; });
  return {proc, profile, ws};
}

class Page {
  constructor(ws, serverBase) {
    Object.assign(this, {ws, base: serverBase, next: 0, waiting: new Map(), posted: [], problems: [], aborts: new Map(), images: true, mode: "bridge", opens: true, healthDelay: 0});
    ws.onmessage = (e) => this.receive(JSON.parse(e.data));
  }
  send(method, params = {}) {
    const id = ++this.next;
    this.ws.send(JSON.stringify({id, method, params}));
    return new Promise((done, no) => this.waiting.set(id, {done, no}));
  }
  receive(m) {
    if (m.id) {
      const w = this.waiting.get(m.id);
      this.waiting.delete(m.id);
      if (m.error) w.no(new Error(m.error.message)); else w.done(m.result);
    } else if (m.method === "Fetch.requestPaused") this.serve(m.params).catch((e) => this.problems.push(`serve ${e.message}`));
    else if (m.method === "Runtime.bindingCalled") this.fromPage(m.params.payload);
    else if (m.method === "Runtime.exceptionThrown") {
      const d = m.params.exceptionDetails;
      this.problems.push(`exception ${d.exception?.description || d.text}`);
    } else if (m.method === "Runtime.consoleAPICalled" && ["error", "assert"].includes(m.params.type)) {
      this.problems.push(`console ${m.params.args.map((a) => a.value || a.description).join(" ")}`);
    } else if (m.method === "Log.entryAdded" && m.params.entry.level === "error") {
      const {text, url} = m.params.entry;
      const own = url && new URL(url).host.endsWith(".stratatray.invalid");
      if (!(own && OFF.has(new URL(url).pathname) && text.includes("404"))) this.problems.push(`log ${text} ${url || ""}`);
    }
  }
  async open(setup = "") {
    await this.send("Page.enable");
    await this.send("Runtime.enable");
    await this.send("Log.enable");
    await this.send("Runtime.addBinding", {name: "__toTray"});
    await this.send("Emulation.setDeviceMetricsOverride", {width: 340, height: 466, deviceScaleFactor: 1, mobile: false});
    await this.send("Fetch.enable", {patterns: [{urlPattern: "*"}]});
    await this.send("Page.addScriptToEvaluateOnNewDocument", {source: `(() => {
      const listeners = [];
      window.__fromTray = (data) => listeners.forEach((f) => f({data}));
      window.chrome = window.chrome || {};
      window.chrome.webview = {postMessage: (m) => __toTray(m), addEventListener: (t, f) => listeners.push(f)};
    })();` + setup});
    await this.send("Page.addScriptToEvaluateOnNewDocument", {source: adapter});
  }
  // 트레이의 ChatAssets가 할 일: 자기 이름의 화면 파일, health, metrics만. 나머지 주소는 404, 다른 호스트는 403
  async serve({requestId, request}) {
    const url = new URL(request.url);
    const answer = (status, type, body, headers = []) => this.send("Fetch.fulfillRequest", {requestId, responseCode: status,
      responseHeaders: [{name: "Content-Type", value: type}, ...headers], body: Buffer.from(body).toString("base64")});
    if (!["http:", "https:"].includes(url.protocol)) return this.send("Fetch.continueRequest", {requestId});
    if (!url.host.endsWith(".stratatray.invalid")) return answer(403, "text/plain", "");
    if (url.pathname === "/health") await sleep(this.healthDelay);
    if (url.pathname === "/health")
      return answer(200, TYPES[".json"], JSON.stringify({model: "fake-model", family: null, images: this.images, image_generation: false}));
    if (url.pathname === "/metrics") return answer(200, TYPES[".json"], JSON.stringify({live: {state: "idle"}}));
    const rel = url.pathname === "/" ? "index.html" : url.pathname.startsWith("/web/") ? url.pathname.slice(5)
      : url.pathname.startsWith("/fonts/") ? url.pathname.slice(1) : null;      // tokens.css의 ../fonts 는 /fonts/ 가 된다
    const file = rel && normalize(join(webDir, rel));
    if (!file || !file.startsWith(normalize(webDir) + sep) || !existsSync(file)) return answer(404, "text/plain", "");
    let body = readFileSync(file);
    if (rel === "app.js" && this.mode === "renamed") body = Buffer.from(body.toString().replace('fetch("v1/chat/completions"', 'fetch("v1/chat/renamed"'));
    return answer(200, TYPES[extname(file)] || "application/octet-stream", body,
      this.mode === "nocsp" ? [] : [{name: "Content-Security-Policy", value: CSP}]);
  }
  toPage(text) { return this.eval(`__fromTray(${JSON.stringify(text)})`); }
  // 트레이의 ChatBridge와 HttpChatTransport가 할 일
  async fromPage(text) {
    const line = text.indexOf("\n"), [type, id] = text.slice(0, line).split(" "), value = text.slice(line + 1);
    this.posted.push({type, id, value, at: Date.now()});
    if (type === "abort") this.aborts.get(id)?.abort();
    if (type !== "chat") return;
    const abort = new AbortController();
    this.aborts.set(id, abort);
    try {
      const r = await fetch(`${this.base}/v1/chat/completions`, {method: "POST", body: value, signal: abort.signal, headers: {"content-type": "application/json"}});
      if (!r.ok) { await this.toPage(`fail ${id}\n서버 응답 ${r.status}`); return; }
      await this.toPage(`head ${id}\n${r.status} ${r.headers.get("content-type")}`);
      for await (const chunk of r.body) await this.toPage(`data ${id}\n${Buffer.from(chunk).toString("base64")}`);
      await this.toPage(`end ${id}\n`);
    } catch (e) {
      if (!abort.signal.aborted) await this.toPage(`fail ${id}\n답을 받는 중 연결이 끊겼습니다`);
    }
  }
  async eval(expression) {
    const r = await this.send("Runtime.evaluate", {expression, awaitPromise: true, returnByValue: true});
    if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description || r.exceptionDetails.text);
    return r.result.value;
  }
  has(type, since = 0) { return this.posted.slice(since).find((m) => m.type === type); }
  async go(host, query = "?lang=ko") {
    const since = this.posted.length;
    await this.send("Page.navigate", {url: `https://${host}/${query}`});
    const said = await until(() => this.has("ready", since) || this.has("broken", since));
    if (said?.type === "ready" && this.opens) await this.toPage("gate 0\nopen");      // ChatCoordinator가 할 일
    return said;
  }
  type(text) {
    return this.eval(`(() => { const i = document.getElementById("input"); i.focus(); i.value = ${JSON.stringify(text)};
      i.dispatchEvent(new Event("input", {bubbles: true})); })()`);
  }
  async say(text) {
    const since = this.posted.length;
    await this.type(text);
    await this.eval(`document.getElementById("composer").requestSubmit()`);
    return since;
  }
  idle(ms = 8000) { return until(() => this.eval("!busy"), ms); }
  shown() { return this.eval(`document.getElementById("chat").innerText`); }
  visible(selector) { return this.eval(`!!document.querySelector(${JSON.stringify(selector)})?.offsetParent`); }
}

// ------------------------------------------------------------------ 시험
const PNG = `(async () => { const c = document.createElement("canvas"); c.width = c.height = 64;
  c.getContext("2d").fillRect(0, 0, 64, 64); return new File([await new Promise((r) => c.toBlob(r, "image/png"))], "a.png", {type: "image/png"}); })()`;
const paste = `(async () => { const t = new DataTransfer(); t.items.add(await ${PNG});
  document.getElementById("input").dispatchEvent(new ClipboardEvent("paste", {clipboardData: t, bubbles: true, cancelable: true})); })()`;

async function testLayout(p) {
  console.log("화면");
  ok((await p.go(HOST_A))?.type === "ready", "화면이 뜨고 어댑터가 준비됐다고 알림", p.posted);
  ok(await until(() => p.eval(`health.model === "fake-model"`)), "health를 읽음");
  ok(await p.eval(`document.activeElement.id === "input"`), "뜬 직후 입력칸에 초점");
  ok(await p.eval(`document.documentElement.lang === "ko"`), "한국어");
  ok(await p.visible("#input") && await p.visible("#new-btn") && await p.visible("#attach-btn"), "입력칸, 새 채팅, 첨부가 보임");
  ok(!await p.visible(".st-header") && !await p.visible("#chat-empty-sub"), "머리줄과 '이 PC' 문구가 안 보임");
  const escape = async (init = "") => {
    const since = p.posted.length;
    await p.eval(`document.getElementById("input").dispatchEvent(new KeyboardEvent("keydown", {key: "Escape", bubbles: true, ${init}}))`);
    await sleep(100);
    return !!p.has("escape", since);
  };
  const pressAt = async (id) => {
    const since = p.posted.length;
    const [x, y] = await p.eval(`(() => { const r = document.getElementById("${id}").getBoundingClientRect(); return [r.left + r.width / 2, r.top + 10]; })()`);
    for (const type of ["mousePressed", "mouseReleased"]) await p.send("Input.dispatchMouseEvent", {type, x, y, button: "left", clickCount: 1});
    await sleep(100);
    return p.posted.slice(since).filter((m) => m.type === "press").length;
  };
  ok(await pressAt("chat") === 1 && await pressAt("input") === 1, "빈 곳과 입력칸을 누르면 트레이에 알림");
  ok(await pressAt("input") === 1, "이미 초점이 있는 곳을 눌러도 알림");
  ok(await escape(), "Esc를 트레이에 알림");
  ok(!await escape("isComposing: true"), "한글 조합 중의 Esc는 알리지 않음");
  await p.eval(`openDrawer(true)`);
  await sleep(300);
  ok(!await escape() && await p.eval(`document.getElementById("drawer").dataset.open === "false"`), "설정이 열려 있으면 Esc는 설정만 닫음");
  await p.eval(`openDrawer(true)`);
  await sleep(300);
  ok(!await p.visible("#s-share") && !await p.visible("#mcp-row") && await p.visible("#s-temp"), "설정에서 '다른 앱에도 쓰기'와 MCP만 안 보임");
  await p.eval(`openDrawer(false)`);
  ok(await p.eval(`document.documentElement.scrollWidth <= 340 && document.body.scrollWidth <= 340`), "폭 340에서 가로 넘침 없음");
  ok(await p.eval(`(() => { const r = document.getElementById("send-btn").getBoundingClientRect(); return r.right <= 340 && r.bottom <= innerHeight; })()`), "보내기 단추가 창 안에 있음");
}

async function testAttachAndStream(p, log) {
  console.log("첨부와 조각");
  await p.eval(paste);
  ok(await until(() => p.eval(`attachments.some((a) => a.kind === "image")`)), "이미지 붙여넣기");
  await p.eval(`addFiles([new File(["note: 42"], "n.txt", {type: "text/plain"})])`);
  ok(await until(() => p.eval(`attachments.some((a) => a.kind === "file")`)), "텍스트 파일 첨부");
  const since = await p.say("안녕 hello");
  const seen = new Set();
  await until(async () => { seen.add(await p.eval(`(messages.at(-1) || {}).text || ""`)); return p.eval("!busy"); });
  ok(seen.size >= 5, "조각이 따로 나타남", [...seen]);
  ok((await p.shown()).includes("w0 w1 w2 w3 w4 w5"), "답이 화면에 보임");
  const sent = (await log()).at(-1);
  ok(sent.text.includes("안녕 hello") && sent.text.includes("note: 42") && sent.parts.includes("image_url"), "글, 파일, 이미지가 서버에 감", sent);
  ok(!sent.keys.includes("strata_mcp"), "strata_mcp를 보내지 않음");
  ok(!!await until(() => p.has("saved", since)), "답이 끝난 뒤 saved");
  ok(p.has("saved", since)?.id === p.has("chat", since)?.id, "saved의 번호가 그 요청의 것");
}

async function testStop(p, log) {
  console.log("멈춤");
  const since = await p.say("[slow] 길게");
  await until(() => p.eval(`(messages.at(-1).text || "").includes("w2")`));
  ok(!p.has("saved", since), "받는 중에는 saved가 오지 않음");
  await p.eval(`document.getElementById("stop-btn").click()`);
  ok(await p.idle(2000), "화면이 멈춤");
  ok(!!await until(() => p.has("abort", since)), "트레이에 멈춤을 알림");
  ok(!!await until(async () => (await log()).at(-1).outcome === "client gone"), "서버까지 끊김");
  ok(!!await until(() => p.has("saved", since)), "멈춘 글도 saved");
}

async function testFailures(p) {
  console.log("실패");
  for (const status of [401, 403, 404, 409, 413, 502]) {
    await p.say(`[${status}] 오류`);
    await p.idle();
    ok((await p.eval(`messages.at(-1).error`)) === `서버 응답 ${status}`, `${status}의 문구가 대화에 그대로 보임`, await p.eval(`messages.at(-1).error`));
  }
  const since = await p.say("[drop] 도중 끊김");
  await p.idle();
  ok(/w0 w1 w2/.test((await p.shown()).split("[drop]")[1] || ""), "도중 끊김: 받은 데까지 화면에 남음");
  ok((await p.eval(`document.getElementById("toasts").innerText`)).includes("연결이 끊겼습니다"), "도중 끊김: 이유가 보임");
  ok(!!await until(() => p.has("saved", since)), "도중 끊김: saved");
  await p.say("[drop0] 받은 것 없음");
  await p.idle();
  ok((await p.shown()).includes("연결이 끊겼습니다"), "받은 것 없이 끊김: 문구가 대화에 보임");
}

async function testKeptText(p) {
  console.log("글과 초안");
  const count = await p.eval("messages.length");
  ok(await p.eval(`localStorage.getItem("stratatray.draft") === null`), "보낸 뒤 초안이 비워짐");
  await p.type("쓰다 만 글");
  await p.go(HOST_A);
  ok(await p.eval("messages.length") === count && (await p.shown()).includes("안녕 hello"), "다시 열어도 글이 남음");
  ok(await p.eval(`document.getElementById("input").value === "쓰다 만 글"`), "초안 되살리기");
  await p.go(HOST_B);
  ok(await p.eval("messages.length") === 0 && await p.eval(`document.getElementById("input").value === ""`), "이름이 다르면 대화와 초안이 안 보임");
  await p.go(HOST_A);
  await p.eval(`document.getElementById("new-btn").click()`);
  ok(await p.eval("messages.length") === 0, "새 채팅");
  await p.eval(`document.getElementById("input").value = ""; settings.chatList = true; store.set("sampling", settings)`);
  await p.go(HOST_A);
  ok(!!await until(() => p.eval("listOn && chat !== null")), "대화 목록을 켬");
  const since = await p.say("목록에 남길 글");
  ok(!!await until(() => p.has("saved", since)), "대화 목록을 켜도 saved");
  await p.go(HOST_A);
  ok(!!await until(async () => (await p.shown()).includes("목록에 남길 글")), "대화 목록을 켜도 다시 열면 글이 남음");
}

async function testGate(p, log) {
  console.log("준비되기 전에는 막기");
  const key = (type, name, code) => p.send("Input.dispatchKeyEvent", {type, key: name, code: name, windowsVirtualKeyCode: code, text: name === "Enter" ? "\r" : undefined});
  const click = (id) => p.eval(`(() => { const r = document.getElementById("${id}").getBoundingClientRect(); return [r.left + r.width / 2, r.top + r.height / 2]; })()`)
    .then(async ([x, y]) => { for (const type of ["mousePressed", "mouseReleased"]) await p.send("Input.dispatchMouseEvent", {type, x, y, button: "left", clickCount: 1}); });
  const before = (await log()).length;
  const tryAll = async (when) => {
    const count = await p.eval("messages.length");
    await click("input");
    ok(!await p.eval(`document.activeElement === document.getElementById("input")`), `${when}: 입력칸에 들어가지 못함`);
    await p.send("Input.insertText", {text: "몰래"});
    await key("keyDown", "Enter", 13);
    await p.eval(paste);
    await p.eval(`(() => { const t = new DataTransfer(); t.items.add(new File(["x"], "n.txt", {type: "text/plain"}));
      for (const id of ["chat", "composer"]) document.getElementById(id).dispatchEvent(new DragEvent("drop", {dataTransfer: t, bubbles: true, cancelable: true})); })()`);
    await click("send-btn");
    await click("new-btn");
    await p.eval(`document.getElementById("composer").requestSubmit()`);
    await sleep(400);
    ok(await p.eval("attachments.length === 0 && !busy") && await p.eval("messages.length") === count, `${when}: 붙이기, 놓기, 보내기, 새 채팅이 모두 안 됨`);
    ok(await p.eval(`!document.getElementById("input").value.includes("몰래")`), `${when}: 글이 들어가지 않음`);
  };

  // 지난 대화가 있는 상태에서 느린 서버로 연다
  await p.eval(`settings.chatEdit = true; settings.chatList = false; store.set("sampling", settings);
    store.set("chat", [{role: "user", text: "지난 질문", images: [], files: []}, {role: "assistant", text: "지난 답", reasoning: "생각"},
      {role: "user", text: "둘째", images: [], files: []}, {role: "assistant", text: "", reasoning: "멈춘 생각", stopped: true}])`);
  p.opens = false;
  p.healthDelay = 2500;
  const since = p.posted.length, t0 = Date.now();
  await p.send("Page.navigate", {url: `https://${HOST_A}/?lang=ko`});
  await until(() => p.eval(`document.readyState === "complete" && messages.length === 4`));
  ok(!p.has("ready", since), "모델 정보가 오기 전에는 준비됐다고 하지 않음");
  await tryAll("정보를 기다리는 동안");
  ok(!!await until(() => p.has("ready", since)) && p.has("ready", since).at - t0 >= 2400, "모델 정보가 온 뒤에 준비됨");
  p.healthDelay = 0;

  await tryAll("읽기만 될 때");
  ok((await p.shown()).includes("지난 답") && await p.visible("[data-msg-copy]"), "읽기만 될 때: 지난 대화가 보이고 복사할 수 있음");
  ok(!await p.visible("[data-msg-finish]") && !await p.visible(".history-actions"), "읽기만 될 때: 다시 묻는 단추가 안 보임");
  ok((await log()).length === before, "막힌 동안 서버에 간 요청 없음");

  await p.toPage("gate 0\nopen");
  ok(await p.eval(`document.activeElement.id === "input"`), "열리면 입력칸에 초점");
  ok(await p.visible(".history-actions"), "열리면 다시 묻는 단추가 보임");
  await p.eval(paste);
  ok(!!await until(() => p.eval("attachments.length === 1")), "열리자마자 붙여넣기가 됨");
  await p.eval("attachments = []; renderAttachments()");
  await p.toPage("gate 0\nread");
  await tryAll("다시 막을 때");
  p.opens = true;

  // 대화 목록을 켠 사용자: 목록을 다 읽기 전에 쓴 글이 덮어써지던 것
  await p.eval(`settings.chatEdit = false; settings.chatList = true; store.set("sampling", settings); store.set("chat", [])`);
  await p.go(HOST_A);
  ok(await p.eval("listOn && chat !== null"), "준비됐다고 할 때는 저장된 목록을 다 읽음");
  const count = await p.eval("messages.length");
  await p.say("열자마자 보낸 글");
  await p.idle();
  ok(await p.eval("messages.length") === count + 2, "열자마자 보낸 글이 사라지지 않음");
}

async function testHeld(p) {
  console.log("버리면 잃는 것");
  const held = async (want, since) => !!await until(() => p.posted.slice(since).some((m) => m.type === "held" && m.value === want));
  const warned = async () => (await p.eval(`document.getElementById("toasts").innerText`)).includes("앞의 첨부는 전달되지 않습니다");
  await p.eval(`settings.chatList = false; store.set("sampling", settings); store.set("chat", [])`);
  await p.go(HOST_A);
  let since = p.posted.length;
  await p.eval(paste);
  ok(await held("1 0", since), "붙여 둔 이미지가 있다고 알림");
  since = p.posted.length;
  await p.say("이미지 질문");
  ok(await held("0 1", since), "보낸 뒤에는 원본이 있다고 알림");
  await until(() => p.has("saved", since));
  await p.type("이어서");
  ok(!await warned(), "원본이 있으면 경고하지 않음");
  await p.type("");
  since = p.posted.length;
  await p.go(HOST_A);
  await sleep(900);
  ok(!p.has("held", since), "다시 열어 원본이 없으면 있다고 하지 않음");
  ok(!await warned(), "열기만 해서는 경고하지 않음");
  await p.type("이어서");
  ok(await warned(), "쓰기 시작하면 다시 붙이라고 알림");
  await p.eval(`document.getElementById("toasts").innerHTML = ""`);
  await p.type("이어서 더");
  ok(!await warned(), "한 번만 알림");
  await p.eval(`document.getElementById("new-btn").click(); document.getElementById("toasts").innerHTML = ""`);
  since = p.posted.length;
  await p.eval(`addFiles([new File(["x"], "n.txt", {type: "text/plain"})])`);
  ok(await held("1 0", since), "텍스트 파일도 같음");
  await p.eval("attachments = []; renderAttachments()");
  ok(await held("0 0", since), "떼면 없다고 알림");

  // 다음 차례에 보내려고 세워 둔 글(첨부 없음)
  await p.eval(`settings.whileBusy = "queue"; settings.chatEdit = true; store.set("sampling", settings)`);
  await p.say("[slow] 먼저");
  await until(() => p.eval(`(messages.at(-1).text || "").includes("w1")`));
  since = p.posted.length;
  await p.say("세워 둔 글");
  ok(await p.eval("!!pending") && await held("1 0", since), "세워 둔 글이 있다고 알림");
  await p.eval(`document.getElementById("stop-btn").click()`);
  await p.idle();
  ok(await p.eval("!!pending") && await p.visible("[data-pending-now]"), "멈춘 뒤 세워 둔 글이 남음");
  await p.toPage("gate 0\nread");
  ok(!await p.visible("[data-pending-now]"), "막히면 세워 둔 글의 보내기가 안 보임");
  await p.toPage("gate 0\nopen");
  since = p.posted.length;
  await p.eval("releasePending()");
  ok(await held("0 0", since), "되돌리면 없다고 알림");
  since = p.posted.length;
  await p.eval(`[...document.querySelectorAll(".history-actions button")].find((b) => b.textContent === tr("hist.editAnswer", "Edit answer")).click()`);
  ok(await p.eval("!!panel") && await held("1 0", since), "답을 고치는 중이라고 알림");
  await p.eval(`closePanel(); settings.whileBusy = "wait"; settings.chatEdit = false; store.set("sampling", settings)`);

  // 트레이가 받지 못할 만큼 큰 요청
  since = p.posted.length;
  await p.eval(`document.getElementById("new-btn").click(); attachments = [{kind: "image", name: "big", url: "data:image/png;base64," + "A".repeat(51e6)}]`);
  await p.say("너무 큼");
  ok(await p.idle(8000) && (await p.eval("messages.at(-1).error")).includes("너무 큽니다"), "너무 큰 요청은 기다리지 않고 알림");
  ok(!p.has("chat", since) && !!await until(() => p.has("saved", since)), "보내지 않고, 저장됐다고 알림");
  await p.eval(`document.getElementById("new-btn").click(); document.getElementById("toasts").innerHTML = ""`);
  await p.type("");
}

async function testPictures(p) {
  console.log("이미지 불가와 refresh");
  p.images = false;
  await p.toPage("refresh 0\n");
  ok(!!await until(() => p.eval("health.images === false")), "refresh 뒤 이미지 가능 여부가 바뀜");
  await p.eval(`document.getElementById("toasts").innerHTML = ""`);
  await p.eval(`(async () => addFiles([await ${PNG}]))()`);
  ok(await p.eval(`attachments.length === 0 && document.getElementById("toasts").innerText.length > 0`), "파일로 붙이면 보내기 전에 알림");
  ok((await p.eval(`document.getElementById("attach-btn").title`)).length > 0, "첨부 단추의 안내");
  const toasts = () => p.eval(`document.querySelectorAll("#toasts .st-toast").length`);
  const clear = () => p.eval(`document.getElementById("toasts").innerHTML = ""`);
  await clear();
  await p.eval(paste);
  ok(await toasts() === 1 && await p.eval("attachments.length === 0"), "붙여넣으면 한 번 알림");
  await clear();
  await p.eval(paste.replace(`document.getElementById("input")`, (found) => `t.items.add("글자", "text/plain"); ${found}`));
  ok(await toasts() === 0, "글자가 함께 있으면 알리지 않음");
  p.images = true;
  await p.toPage("refresh 0\n");
  ok(!!await until(() => p.eval("health.images === true")), "다시 가능");
  await p.eval(paste);
  ok(!!await until(() => p.eval("attachments.length === 1")) && await toasts() === 0, "가능할 때 붙여넣기는 한 번만 붙고 안내 없음");
  await p.eval("attachments = []; renderAttachments()");
}

async function testGuards(p) {
  console.log("경계");
  const before = p.posted.length;
  ok(await p.eval(`(() => { const f = document.createElement("iframe"); f.srcdoc = "<p>x</p>"; document.body.append(f);
    return new Promise((r) => { f.onload = () => { const w = f.contentWindow; r(!!w.chrome.webview && /native code/.test(w.fetch.toString())); f.remove(); }; }); })()`), "하위 틀에서 어댑터가 멈춤");
  ok(p.posted.length === before, "하위 틀이 보낸 메시지 없음");
  ok(p.problems.length === 0, "여기까지 화면 콘솔 오류 0건", p.problems);
  ok(await p.eval(`new Promise((r) => { document.addEventListener("securitypolicyviolation", (e) => r(e.effectiveDirective === "connect-src"), {once: true});
    try { new WebSocket("wss://example.invalid/"); } catch (e) { r(false); } setTimeout(() => r(false), 2000); })`), "connect-src가 바깥 연결을 막음");
  await p.send("Page.navigate", {url: "https://other.stratatray.invalid/?lang=ko"});
  await until(() => p.eval(`location.host === "other.stratatray.invalid" && document.readyState === "complete"`));
  ok(await p.eval(`/native code/.test(fetch.toString())`) && p.posted.length === before, "다른 이름에서 어댑터가 멈춤");
  // CSP가 없어 같은 이름의 틀이 열리더라도 어댑터의 최상위 검사가 막아야 한다
  p.mode = "nocsp";
  await p.go(HOST_B);
  ok(await p.eval(`(() => { const f = document.createElement("iframe"); f.src = location.href; document.body.append(f);
    return new Promise((r) => { f.onload = () => { const w = f.contentWindow; r(w.location.host === location.host && /native code/.test(w.fetch.toString())); f.remove(); }; }); })()`), "같은 이름의 틀에서도 어댑터가 멈춤");
  p.mode = "renamed";
  const wrong = await p.go(HOST_B);
  ok(wrong?.type === "broken" && wrong.value.includes("chat fetch"), "대화 부름의 이름이 바뀌면 어긋났다고 알림", wrong);
  p.mode = "bridge";
}

const server = await startServer();
let edge;
try {
  edge = await startEdge();
  const p = new Page(edge.ws, server.base);
  const log = async () => (await fetch(`${server.base}/log`)).json();
  await p.open();
  await testLayout(p);
  await testAttachAndStream(p, log);
  await testStop(p, log);
  await testFailures(p);
  await testKeptText(p);
  await testGate(p, log);
  await testHeld(p);
  await testPictures(p);
  await testGuards(p);
  await p.send("Browser.close").catch(() => {});
} catch (e) {
  ok(false, "시험이 끝까지 돎", e.stack);
} finally {
  server.proc.kill();
  if (edge) {
    // Browser.close 뒤에도 딸린 프로세스가 잠깐 파일을 쥐고 있다
    if (edge.proc.exitCode === null) spawnSync("taskkill", ["/pid", String(edge.proc.pid), "/T", "/F"], {stdio: "ignore"});
    const gone = await until(() => {
      try { rmSync(edge.profile, {recursive: true, force: true}); return true; } catch (e) { return false; }
    }, 15000);
    if (!gone) console.log(`임시 프로필을 지우지 못함: ${edge.profile}`);
  }
}
console.log(`화면 시험: ${passed} 통과, ${failed} 실패`);
process.exit(failed ? 1 : 0);
