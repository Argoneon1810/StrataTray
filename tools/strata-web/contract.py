"""받아온 채팅 화면에서 우리가 기대는 약속을 뽑는다.

약속은 두 가지다.
  - 뽑은 목록(extract): 화면이 부르는 주소, 읽는 health 항목, 저장소 열쇠, 불러오는 파일. 판이 바뀌면 사람이 차이를 본다.
  - 꼭 있어야 하는 것(missing): src/UI/Chat/adapter.js가 쓰는 이름과 요소. 없으면 받지 않는다.
"""
from __future__ import annotations

import re
from pathlib import Path

# (파일, 그 파일에 그대로 있어야 하는 글자). 어댑터가 새 이름에 기대면 여기에도 적는다.
REQUIRED = [
    ("app.js", 'fetch("v1/chat/completions", {method: "POST"'),
    ("app.js", "async function generateReply("),
    ("app.js", "async function loadHealth("),
    ("app.js", "function toast(kind, title, text"),
    ("app.js", "function autosize("),
    ("app.js", "function addFiles(files)"),
    ("app.js", "let health = {"),
    ("app.js", "if (!health.images) return;"),
    ("app.js", "const store = {"),
    ("app.js", 'localStorage.getItem("strata." + k)'),
    ("app.js", "let busy = null;"),
    ("app.js", "busy = {controller, msg: m,"),
    ("app.js", 'let messages = store.get("chat", [])'),
    ("app.js", 'e.name === "AbortError"'),
    ("chats-ui.js", 'store.set("chat", H.cleanMessages(messages))'),
    ("chats-ui.js", "let listOn = false;"),
    ("chats-ui.js", "const chatStore = "),
    ("chats-ui.js", "let chats = [], chat = null"),
    ("app.js", "let attachments = [];"),
    ("app.js", "let pending = null;"),
    ("chats-ui.js", "let panel = null;"),
    ("index.html", 'id="drawer" data-open="false"'),
    ("i18n.js", "root.tr = tr;"),
    ("index.html", '<header class="st-header">'),
    ("index.html", 'id="input"'),
    ("index.html", 'id="composer"'),
    ("index.html", 'id="chat-empty-sub"'),
    # 막는 것들: 여기서 빠지면 준비되기 전에 보낼 길이 생긴다
    ("index.html", 'id="attach-btn"'),
    ("index.html", 'id="new-btn"'),
    ("index.html", 'id="send-btn"'),
    ("app.js", "data-msg-finish"),
    ("app.js", "data-pending-now"),
    ("app.js", "loadHealth().then(loadMcp);"),
    ("app.js", 'health = await (await fetch("health")).json();'),
    ("chats-ui.js", "history-actions"),
    ("chats-ui.js", 'el.id = "history-undo";'),
    ("index.html", 'id="mcp-row"'),
    ("index.html", 'id="s-share"'),
]

# 바깥과 통하는 길. fetch 말고 새로 생기면 그것도 목록에 나온다.
CALL = re.compile(r"\b(?P<kind>fetch|EventSource|WebSocket|sendBeacon|XMLHttpRequest|import)\s*\(")
STORAGE = re.compile(r"\b(?:store\.(?:get|set)|(?:local|session)Storage\.(?:getItem|setItem|removeItem))\(\s*(?P<key>[^,()]+)")
HEALTH = re.compile(r"\bhealth\.([a-z_]+)")
SCRIPT = re.compile(r'<script[^>]+src="([^"]+)"')
CSS_URL = re.compile(r"""url\(\s*["']?([^"')]+)""")
STYLE = re.compile(r'<link[^>]+rel="stylesheet"[^>]+href="([^"]+)"')


def _first_argument(text: str, start: int) -> str:
    """start(여는 괄호 다음)부터 첫 인자의 글자. 따옴표와 괄호 안의 쉼표는 건너뛴다."""
    depth, quote, i = 0, "", start
    while i < len(text):
        c = text[i]
        if quote:
            if c == "\\":
                i += 1
            elif c == quote:
                quote = ""
        elif c in "\"'`":
            quote = c
        elif c in "([{":
            depth += 1
        elif c in ")]}":
            if depth == 0:
                break
            depth -= 1
        elif c == "," and depth == 0:
            break
        i += 1
    return " ".join(text[start:i].split())


def _strip_comments(text: str) -> str:
    """줄 전체가 주석인 줄과 공백 뒤의 줄끝 주석을 뺀다(문자열 안의 '//'는 앞에 공백이 없어 남는다)."""
    return re.sub(r"(?m)(^|\s)//.*$", r"\1", text)


def extract(web: Path) -> dict:
    index = (web / "index.html").read_text(encoding="utf-8")
    scripts = SCRIPT.findall(index)
    calls, storage, health = set(), set(), set()
    for src in scripts:
        name = src.split("/")[-1]
        text = _strip_comments((web / src.removeprefix("web/")).read_text(encoding="utf-8"))
        for m in CALL.finditer(text):
            calls.add(f"{name}: {m['kind']}({_first_argument(text, m.end())})")
        storage.update(m["key"].strip() for m in STORAGE.finditer(text))
        health.update(HEALTH.findall(text))
    styles, assets = STYLE.findall(index), set()
    for src in styles:
        text = (web / src.removeprefix("web/")).read_text(encoding="utf-8")
        assets.update(f"{src.split('/')[-1]}: {url}" for url in CSS_URL.findall(text) if not url.startswith("data:"))
    return {
        "scripts": scripts,
        "styles": styles,
        "assets": sorted(assets),
        "calls": sorted(calls),
        "health": sorted(health),
        "storage": sorted(storage),
    }


def missing(web: Path) -> list[str]:
    out = []
    for name, text in REQUIRED:
        f = web / name
        if not f.is_file() or text not in f.read_text(encoding="utf-8"):
            out.append(f"{name}: {text}")
    return out


def differences(old: dict, new: dict) -> list[str]:
    out = []
    for key in sorted(set(old) | set(new)):
        before, after = old.get(key, []), new.get(key, [])
        if before == after:
            continue
        gone = [x for x in before if x not in after]
        added = [x for x in after if x not in before]
        out += [f"- {key}: {x}" for x in gone] + [f"+ {key}: {x}" for x in added]
        if not gone and not added:
            out.append(f"~ {key}: 순서가 바뀜 {after}")
    return out
