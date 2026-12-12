"""Strata의 채팅 화면을 정한 태그에서 받아 third_party/strata-web에 둔다. 손으로 고치지 않는다.

    python tools/strata-web/update.py --tag v0.2.23      받기 -> 약속 비교 -> 화면 시험 -> 교체
    python tools/strata-web/update.py --check            네트워크 없이 LOCK.json과 파일만 비교

끝 코드: 0 됨, 1 실패, 2 약속이 달라져 멈춤(사람이 보고 --accept-contract를 붙여 다시).
어느 경우든 실패하면 third_party/strata-web은 그대로다. 시험을 건너뛰는 길은 없다.
"""
from __future__ import annotations

import argparse
import datetime
import hashlib
import io
import json
import re
import shutil
import subprocess
import sys
import tarfile
import tempfile
import urllib.request
from pathlib import Path, PurePosixPath

sys.path.insert(0, str(Path(__file__).resolve().parent))
import contract  # noqa: E402

ROOT = Path(__file__).resolve().parents[2]
TARGET = ROOT / "third_party" / "strata-web"
UI_TEST = Path(__file__).resolve().parent / "ui_test.mjs"
REPO = "Niko1221/Strata"
WEB_PREFIX = "terminal/serve/web/"
# 화면과 함께 배포할 때 딸려 있어야 하는 라이선스: 파일, 그 안에 있어야 하는 글자
LICENSES = {
    "LICENSE": "MIT License",
    "web/fonts/OFL.txt": "SIL Open Font License",
    "web/vendor/katex/LICENSE": "MIT License",
}


class Stop(Exception):
    def __init__(self, message: str, code: int = 1):
        super().__init__(message)
        self.code = code


def download(url: str, accept: str = "*/*") -> bytes:
    request = urllib.request.Request(url, headers={"User-Agent": "strata-web-update", "Accept": accept})
    with urllib.request.urlopen(request, timeout=120) as response:
        data = response.read()
        length = response.headers.get("Content-Length")
        if length and int(length) != len(data):
            raise Stop(f"받다가 끊김: {url}")
        return data


def resolve_commit(tag: str) -> str:
    sha = download(f"https://api.github.com/repos/{REPO}/commits/{tag}", "application/vnd.github.sha").decode().strip()
    if not re.fullmatch(r"[0-9a-f]{40}", sha):
        raise Stop(f"태그 {tag}의 커밋을 알 수 없음")
    return sha


def unpack(archive: bytes, dest: Path) -> None:
    """화면 폴더와 LICENSE만 꺼낸다. 보통 파일이 아니거나 폴더를 벗어나는 이름이 있으면 멈춘다."""
    with tarfile.open(fileobj=io.BytesIO(archive), mode="r:gz") as tar:
        for member in tar:
            path = member.name.partition("/")[2]
            if path == "LICENSE":
                name = path
            elif path.startswith(WEB_PREFIX):
                name = "web/" + path[len(WEB_PREFIX):]
            else:
                continue
            if member.isdir():
                continue
            if not member.isfile() or ".." in PurePosixPath(name).parts or re.search(r'[\\:*?"<>|]', name):
                raise Stop(f"꺼낼 수 없는 이름이나 종류: {member.name}")
            out = dest / name
            out.parent.mkdir(parents=True, exist_ok=True)
            out.write_bytes(tar.extractfile(member).read())


def hashes(folder: Path) -> dict[str, str]:
    return {f.relative_to(folder).as_posix(): hashlib.sha256(f.read_bytes()).hexdigest()
            for f in sorted(folder.rglob("*")) if f.is_file() and f != folder / "LOCK.json"}


def read_lock() -> dict | None:
    lock = TARGET / "LOCK.json"
    return json.loads(lock.read_text(encoding="utf-8")) if lock.is_file() else None


def check_files() -> dict:
    """담은 파일이 기록과 같은지. 어댑터가 기대는 이름은 보지 않는다(새 화면에 맞춰 먼저 고쳤을 수 있다)."""
    lock = read_lock()
    if lock is None:
        raise Stop("LOCK.json이 없음")
    now = hashes(TARGET)
    wrong = [f"없음: {f}" for f in lock["files"] if f not in now]
    wrong += [f"기록에 없음: {f}" for f in now if f not in lock["files"]]
    wrong += [f"내용이 다름: {f}" for f in now if f in lock["files"] and now[f] != lock["files"][f]]
    if wrong:
        raise Stop("받아온 화면이 기록과 다름\n  " + "\n  ".join(wrong))
    return lock


def check() -> None:
    lock = check_files()
    gone = contract.missing(TARGET / "web")
    if gone:
        raise Stop("담은 화면에 어댑터가 기대는 것이 없음\n  " + "\n  ".join(gone))
    print(f"맞음: {lock['tag']} ({lock['commit'][:12]}), 파일 {len(lock['files'])}개")


def verify_licenses(folder: Path) -> None:
    for name, text in LICENSES.items():
        f = folder / name
        if not f.is_file() or text not in " ".join(f.read_text(encoding="utf-8").split()):
            raise Stop(f"라이선스가 없거나 달라짐: {name}")


def run_ui_test(web: Path) -> None:
    result = subprocess.run(["node", str(UI_TEST), str(web), sys.executable])
    if result.returncode != 0:
        raise Stop("화면 시험 실패. 담은 화면은 그대로다")


def swap(staged: Path) -> None:
    """이름만 바꿔 갈아 끼운다. 새것을 넣지 못하면 앞의 것을 되돌린다."""
    old = TARGET.with_name(".strata-web.old")
    if old.exists():
        raise Stop(f"앞선 갱신의 찌꺼기가 있음. 확인하고 치운 뒤 다시: {old}")
    had = TARGET.exists()
    if had:
        TARGET.rename(old)
    try:
        staged.rename(TARGET)
    except OSError:
        if had:
            old.rename(TARGET)
        raise
    if had:
        shutil.rmtree(old)


def update(tag: str, accept_contract: bool) -> None:
    if not re.fullmatch(r"v\d+\.\d+\.\d+", tag):
        raise Stop("태그는 vX.Y.Z 모양")
    if TARGET.exists():
        check_files()                                      # 손댄 화면 위에 덮지 않는다
    old = read_lock()
    TARGET.parent.mkdir(parents=True, exist_ok=True)
    # 이름 바꾸기로 갈아 끼우려면 같은 드라이브여야 한다
    staged = Path(tempfile.mkdtemp(prefix=".strata-web.new-", dir=TARGET.parent))
    try:
        commit = resolve_commit(tag)
        print(f"{tag} = {commit}. 받는 중(저장소 전체, 수십 MB)...", flush=True)
        unpack(download(f"https://codeload.github.com/{REPO}/tar.gz/{commit}"), staged)
        verify_licenses(staged)

        gone = contract.missing(staged / "web")
        if gone:
            raise Stop("어댑터가 기대는 것이 없어짐. adapter.js와 contract.py를 먼저 맞춘다\n  " + "\n  ".join(gone), 2)
        agreed = contract.extract(staged / "web")
        changed = contract.differences(contract.extract(TARGET / "web"), agreed) if old else []
        if changed:
            print("약속이 달라짐\n  " + "\n  ".join(changed))
            if not accept_contract:
                raise Stop("차이를 보고 받아들이려면 --accept-contract를 붙여 다시", 2)

        run_ui_test(staged / "web")

        files = hashes(staged)
        if old and (old["tag"], old["commit"], old["files"], old["contract"]) == (tag, commit, files, agreed):
            print("이미 같은 판. 바꾼 것 없음")
            return
        lock = {"repo": f"https://github.com/{REPO}", "tag": tag, "commit": commit,
                "fetched": datetime.datetime.now(datetime.timezone.utc).isoformat(timespec="seconds"),
                "files": files, "contract": agreed}
        (staged / "LOCK.json").write_bytes((json.dumps(lock, ensure_ascii=False, indent=1) + "\n").encode("utf-8"))
        swap(staged)
        print(f"바꿈: {old['tag'] if old else '없음'} -> {tag}, 파일 {len(files)}개. git diff를 보고 커밋한다")
    finally:
        if staged.exists():
            shutil.rmtree(staged)


def main() -> int:
    parser = argparse.ArgumentParser(description="Strata 채팅 화면 받아오기")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--tag")
    mode.add_argument("--check", action="store_true")
    parser.add_argument("--accept-contract", action="store_true")
    args = parser.parse_args()
    try:
        if args.check:
            check()
        else:
            update(args.tag, args.accept_contract)
        return 0
    except Stop as e:
        print(f"멈춤: {e}", file=sys.stderr)
        return e.code
    except (OSError, tarfile.TarError, EOFError) as e:
        print(f"실패: {type(e).__name__}: {e}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    sys.stderr.reconfigure(encoding="utf-8")
    sys.exit(main())
