# StrataTray

[Strata](https://github.com/Niko1221/Strata) 서버의 상태를 Windows 알림 영역(트레이)에서 보여 주고, 작은 창에서 바로 대화할 수 있게 하는 프로그램입니다.

*A Windows tray monitor and mini chat window for a [Strata](https://github.com/Niko1221/Strata) server. The tray's own menus and windows are in Korean; the chat page follows the Windows display language.*

## 무엇을 하나

| 모양 | 하는 일 |
|---|---|
| 트레이 아이콘 | 아이콘 색이 지금 고른 서버의 모델 상태를 나타냅니다. 다른 서버도 돌고 있으면 아이콘에 함께 표시됩니다. |
| 작은 창 | 아이콘을 누르면 트레이 위에 카드 2개 또는 4개로 상태 값을 보여 줍니다. |
| 작은 창의 채팅 탭 | Strata의 채팅 화면을 그대로 띄웁니다. 키와 인증서는 트레이만 알고, 화면은 바깥으로 연결하지 않습니다. |
| 전체 보기 | Strata의 Monitor 페이지를 Edge 앱 창으로 엽니다. |

같은 PC에서 도는 Strata 앱(`127.0.0.1:47831`)과 Strata Launch(`127.0.0.1:8080`)는 설정 없이 찾아 붙습니다. 다른 PC나 다른 포트의 서버는 설정 창에서 주소를 더합니다.

## 필요한 것

- Windows와 .NET Framework 4.5 이상 (Windows 10·11에는 들어 있습니다)
- 채팅 탭을 쓰려면 Microsoft Edge WebView2 런타임. 없으면 채팅 탭에 설치 안내가 나옵니다.
- 연결할 Strata 서버

## 빌드하고 실행하기

아직 미리 빌드한 파일을 배포하지 않습니다. 소스에서 빌드합니다. Visual Studio나 .NET SDK는 필요 없습니다. Windows에 들어 있는 C# 컴파일러(`csc.exe`)를 씁니다.

1. 이 저장소를 받습니다.
   ```
   git clone <이 저장소의 주소>
   cd StrataTray
   ```
2. 빌드합니다. 처음 빌드할 때는 아래 "외부 파일"을 받아 오므로 인터넷 연결이 필요합니다.
   ```
   build.cmd
   ```
3. 같은 폴더에 생긴 `StrataTray.exe`를 실행합니다. 트레이에 아이콘이 나타납니다.
4. 자동으로 찾은 서버가 없거나 키가 필요하면, 아이콘을 오른쪽 클릭해 설정을 엽니다. 설정 창의 "Windows 시작 시 함께 실행"을 켜면 로그인할 때 함께 켜집니다.

## 저장하는 것

| 자리 | 내용 |
|---|---|
| `%APPDATA%\StrataTray\settings.json` | 설정. API 키는 Windows 사용자 계정으로 암호화(DPAPI)해 저장하므로 다른 계정이나 다른 PC에서는 풀리지 않습니다. |
| `%LOCALAPPDATA%\StrataTray\` | 채팅 화면의 데이터와 채팅 기록(`chat.log`) |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | "Windows 시작 시 함께 실행"을 켰을 때만 씁니다. |

## 외부 파일

빌드할 때 아래 두 가지를 exe 안에 넣습니다. 저장소에는 받을 곳과 파일마다의 SHA-256을 적은 `LOCK.json`만 있고, `build.cmd`와 `test.cmd`가 폴더가 비어 있으면 `tools/build/fetch.ps1`로 받아 와 해시를 맞춰 봅니다. 하나라도 다르면 빌드가 멈춥니다.

| 폴더 | 무엇 | 받는 곳 |
|---|---|---|
| `third_party/strata-web` | Strata의 채팅 화면 | Strata 저장소의 정해진 커밋 |
| `third_party/webview2` | Microsoft WebView2 SDK | NuGet `Microsoft.Web.WebView2` |

Strata 화면의 판을 바꿀 때는 `python tools/strata-web/update.py --tag <태그>`를 씁니다. 바뀐 화면이 트레이와 주고받는 약속을 비교하고 화면 시험을 돌린 뒤에만 바꿉니다(Python과 Node.js가 필요합니다).

## 개발

- 시험: `test.cmd`. 코드를 층(`Shared`, `Domain`, `Infra`, `UI`)마다 따로 컴파일해 서로 넘지 말아야 할 참조가 없는지 확인한 뒤, 단위 시험을 돌립니다.
- 코드는 C# 5 문법으로 씁니다. Windows에 들어 있는 컴파일러가 그 판까지만 받기 때문입니다.

| 폴더 | 내용 |
|---|---|
| `src/Shared` | 어느 층에서나 쓰는 작은 도구 |
| `src/Domain` | 서버·상태·채팅의 규칙. 화면과 네트워크를 모릅니다. |
| `src/Infra` | 서버와의 통신, 설정 저장 |
| `src/UI` | 트레이 메뉴, 작은 창, 설정 창, 채팅 화면 |
| `src/App` | 위를 조립하고 기동하는 곳 |
| `tests` | 단위 시험 |

## 라이선스

StrataTray는 [MIT 라이선스](LICENSE)입니다. exe에 함께 들어가는 Strata 채팅 화면(MIT, 안의 KaTeX는 MIT, Outfit 글꼴은 SIL OFL)과 Microsoft WebView2 SDK의 라이선스는 트레이 메뉴의 "라이선스…"에서 볼 수 있습니다.
