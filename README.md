# 🖥️ TerkirdoComputer (테르키르도컴퓨터)

<div align="center">

### Zero-Dependency .NET 10 C# Windows Desktop & 2D/3D Game Pure Real-Time I/O Engine (v2.1.0)

[![Framework](https://img.shields.io/badge/Framework-.NET%2010.0-purple.svg)](https://dotnet.microsoft.com/)
[![Version](https://img.shields.io/badge/Version-v2.1.0-blue.svg)](#)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6.svg)](#)
[![Tools](https://img.shields.io/badge/Tools-25%20Atomic%20Tools-success.svg)](#-25-tool-pure-real-time-io-suite)
[![Protocols](https://img.shields.io/badge/Protocols-MCP%20%7C%20REST%20%7C%20WebSocket%20%7C%20TKSM-orange.svg)](#-핵심-아키텍처--v210-주요-필러)

</div>

---

## 📖 프로젝트 개요

**TerkirdoComputer**는 AI 에이전트, Python 비전 루프(OpenCV / NumPy / PyTorch), 또는 C# 클라이언트가 **Windows 데스크톱 애플리케이션과 2D/3D 게임(DirectX / Unity / Unreal / RawInput)**을 저지연으로 관측하고 정밀 제어할 수 있도록 설계된 **순수 C# .NET 10 기반 단일 실행 바이너리(`terkirdocomputer.exe`) CUA(Computer Use Agent) 엔진 (`v2.1.0`, 25-Tool Suite)**입니다.

Node.js나 외부 PowerShell 프로세스 스폰 없이 **FlaUI.UIA3**, **Win32 P/Invoke**, **DirectX 11 DXGI 1.2 GPU Desktop Duplication(3-Slot POH Frame Ring + GDI 자동 폴백)**을 단일 인프로세스로 통합하여, **MCP Stdio**, **Hot-Plug Skill + REST API (Swagger UI + `/discover` + RFC 7807 Zero-500 경계)**, **Full-Duplex WebSocket (`/ws/control`)**, **Zero-Copy 공유 메모리(`TKSM`)**, 그리고 **단독 CLI**를 모두 지원합니다.

> **Pure Real-Time I/O 철학**: `TerkirdoComputer`는 초고속 **픽셀/프레임 출력 + 선언적 타임슬라이스/생체모방 하드웨어 입력 + 저수준 신호 반사(Signal Reflex)**에 집중합니다. OCR·템플릿 매칭·YOLO 등 고수준 인식 로직은 호출자(Python/C#/LLM)가 공유 메모리(`TKSM`)나 WebSocket 바이너리 스트림(`TKRF`) 위에서 자유롭게 실행할 수 있습니다.

---

## ⚡ 핵심 아키텍처 & v2.1.0 주요 필러

### 1. Zero-Bitmap POH DXGI 프레임 링 (`DxgiFrameRing.cs` · `DxgiCapture.cs`)
- **3-슬롯 지연 할당 POH 상주 링 + 임시 오버플로**: `.NET` Pinned Object Heap(`POH`) 기반 고정 버퍼와 힙 할당 `0 B`의 `ref struct DxgiFrameLease`로 LOH 파편화 및 매 틱 `System.Drawing.Bitmap`(`HBITMAP`) 생성·복사 오버헤드를 제거합니다.
- **1-패스 AVX2 알파 정규화 리드백 & `FrameGeneration` 단락 평가**: `Vector256<byte>` 단일 패스 리드백으로 스테이징 메모리 버스 트래픽을 `-50%` 절감하고, 단조 증가 `FrameGeneration` 및 모니터별 실표면 `SurfaceFrameGeneration` 단락 평가(Static-Frame Short-Circuiting)로 정적 화면의 불필요한 복사·해시 연산을 완전히 생략합니다.

### 2. Tool #25 선언적 타임슬라이스 매트릭스 (`execute_timeslices` · `POST /api/actions/timeslices` · CLI `timeslices` · WS `op: "execute_timeslices"`)
- **QPC 에포크 스케줄링 & `Set-Diff` 홀드 연속성 (`TimesliceEngine.cs`)**: `8..1000ms` 고정/가변 주기 슬라이스 배열에 대해 집합 차연산(`release = active - desired`, `press = desired - active`)을 수행하고 단일 `SendInput` 원자적 스트림으로 주입하여 이동키·마우스 버튼(`lmb`/`rmb`/`mmb`, 방향키와 완전 분리, `0xA0..0xA5` 좌/우 수식키 지원) 유지 중 시점 회전·단발 `tap`·휠 입력 시 끊김을 제거합니다.
- **무오차 `SplitEvenly` 3D 카메라 회전 & 무블로킹 `handoff_grace_ms`**: 배치 전체 상대 회전량(`total_delta_x`, `total_delta_y`)을 누적 반올림 오차 `0`으로 균등 분배하며, 배치 완료 즉시 `ActionLock`을 반환하면서 `handoff_grace_ms`(`0..2000ms`, `handoff_release_keys` 지원) 동안 홀드를 유지해 다음 추론 배치로 `0` `KEYUP`/`KEYDOWN` 무손실 승계합니다(일반 입력 도구 진입 시 자동 회수).

### 3. PID 인지형 `FocusInterlock` & `ensure_fresh_after_focus` (`FocusInterlock.cs` · `ScreenCapture.cs`)
- **4-Case PID 인지형 포커스 인터락**: 하드웨어 실행 중 외부 창으로 포커스가 이탈하면 `focus_policy`(`abort` | `pause_and_resume` | `ignore`)에 따라 홀드 안전 해제·일시정지(`16ms` 폴링)·복귀 재주입을 수행하며, `allow_same_pid: true`(기본값)로 동일 프로세스 내 모달/팝업 대화상자 전환 오탐을 방지합니다.
- **포커스 직후 실표면 신선 프레임 펌프 (`ensure_fresh_after_focus`)**: 창 포커스 전환 직후 대상 모니터의 `SurfaceFrameGeneration`(`LastPresentTime > 0`) 전진을 능동 펌핑하여 전환 이전의 스테일 프레임 캡처를 방지합니다(`execute_timeslices`, `manage_window`, `get_app_state`, `probe_screen`, `capture_screen` 지원).

### 4. 물리 `Ctrl+F12` 비상 브레이크 (`PanicBrake.cs`)
- **Zero-Theft 하드웨어 패닉 브레이크**: `RegisterHotKey` 전역 단축키 독점 없이 활성 실행 및 홀드 유지 구간에서만 `GetAsyncKeyState` 최상위 비트(`0x8000`)로 물리 `Ctrl+F12` 입력을 감지합니다(유휴 시 IDE/앱 단축키 간섭 `0%`).
- **합성 자가 발동 차단 & 즉시 해제**: 모든 키 주입 경로에서 `EnsureNotReservedPanicChord`로 합성 `Ctrl+F12` 조합을 사전 차단(`400 reserved-chord`)하며, 물리 브레이크 발동 시 2단계 `ActiveInputTracker.ReleaseAll()` 긴급 해제 및 모든 활성 `/ws/control` 세션에 `emergency_stopped` 이벤트를 브로드캐스트합니다.

### 5. 정형화된 PID 탐색 & Zero-500 RFC 7807 REST 하드닝 (`RestEndpoints.cs` · `ProblemDetails.cs`)
- **`GET /api/apps` 구조화 `items` & CLI `list-apps [--json]`**: 기존 `apps`/`raw` 하위 호환을 유지하면서 무파싱 정형 메타데이터 배열 `items`(`pid`, `target`, `processName`, `windowTitle`, `hwnd`)를 반환합니다.
- **문자열 결합 없는 `?pid=` 별칭 라우트 & 전역 RFC 7807 예외 경계**: `GET /api/apps/state?pid=`, `GET /api/apps/screenshot?pid=`, `POST /api/windows/manage`를 제공하여 URL 경로 보간 오조립(`pid:`)을 방지하고, 전역 RFC 7807 `ProblemDetails` 미들웨어로 잘못된 입력·락 타임아웃을 결정론적 `400`/`404`/`408`/`409`로 매핑합니다(미처리 Kestrel `500` `0`건).
- **PowerShell `$targetPid` 주의사항**: PowerShell의 `$PID`는 현재 `powershell.exe` 호스트 PID를 담는 읽기 전용 자동변수이므로 스크립트에서는 항상 `$targetPid` 등 별도 변수명을 사용해야 합니다.

### 6. 120Hz Signal Reflex, `/ws/control` (`32B TKRF`), `TKSM` (`64B Seqlock`) & 생체모방 `humanize`
- **120Hz Signal Reflex (`wait_for` · `probe_screen`)**: `ActionLock` 외부에서 `1~240 Hz`(기본 `120 Hz`, 사전 컴파일 무할당 스캔)로 픽셀 RGB/FNV-1a 해시/무게중심을 감시하고 조건 충족 시 인프로세스(`<2ms`)로 `@centroid` 자동 반응(`on_match`)을 수행합니다.
- **Full-Duplex WebSocket (`WS /ws/control`) & Zero-Copy 공유 메모리 (`manage_shared_frame`)**: 단일 에이전트 원자적 인계(`Close 4001 SessionSuperseded`)와 32B 리틀엔디안 `TKRF` 바이너리 프레임 스트림, 그리고 로컬(`127.0.0.1`) 전용 `<0.05ms` `Local\TerkirdoFrame_<32hex>` 64B `TKSM` Seqlock 더블 버퍼(`owner_pid` 워치독 내장)를 지원합니다.
- **3단계 입력 전달 & 생체모방 `humanize` (`HumanizedPhysics.cs`)**: `app_post`(포커스 비간섭 백그라운드 제어), `stealth`(~35ms 마이크로 스왑), `hardware`(전경 게임 RawInput/`SendInput` + 60–120Hz QPC `follow_trajectory`) 및 Flash & Hogan Minimum-Jerk + Cubic Bezier 기반 `humanize`(`none | subtle | natural | fast`)를 제공합니다.

---

## 🧰 25-Tool Pure Real-Time I/O Suite

| 카테고리 (개수) | 도구명 | 주요 역할 |
| :--- | :--- | :--- |
| **관측·캔버스·비전 프로브 & 120Hz 반사 (5)** | `list_apps`, `get_app_state`, `query`, `probe_screen`, `wait_for` | 실행 중 창 정형 열거(`items`), 순수 게임 캔버스(`client_only`) 및 UIA 트리 조회, `<1ms` RGB/FNV-1a/무게중심 프로브, `120Hz` 신호 대기 및 `<2ms` `@centroid` 자동 반응 |
| **Zero-Copy 공유 메모리 링 (1)** | `manage_shared_frame` | `Local\TerkirdoFrame_*` 64B `TKSM` Seqlock 더블 버퍼 시작/중지/상태 조회 (`owner_pid` 워치독 및 `FrameGeneration` 단락 평가) |
| **선언적 타임슬라이스·콤보 & 안전 제어 (3)** | `execute_timeslices`, `batch_actions`, `release_inputs` | QPC 스케줄링 다중 입력 타임슬라이스(`Set-Diff`, `SplitEvenly`, `handoff_grace_ms`, `FocusInterlock`, `Ctrl+F12` `PanicBrake`), 최대 200스텝 배치 매크로, 모든 홀드 긴급 해제 |
| **포인터·궤적·3D 카메라·키보드 & `humanize` (10)** | `click`, `move_mouse`, `follow_trajectory`, `drag`, `scroll`, `type_text`, `press_key`, `set_value`, `select_text`, `perform_secondary_action` | `client`/`window`/`screen` 좌표계, 엄격한 `pid` 격리, `humanize` 생체역학 궤적, 60–120Hz QPC 웨이포인트, RawInput 3D 카메라 회전, 단일 `KEYEVENTF_UNICODE` 타이핑 및 UIA 값 주입 |
| **OS 클립보드 (2)** | `get_clipboard`, `set_clipboard` | UTF-16 텍스트 및 PNG 이미지 원자적 읽기/쓰기 (`paste: true` 즉시 붙여넣기 지원) |
| **창 관리 (1)** | `manage_window` | `focus`, `minimize`, `maximize`, `restore`, `move`, `resize` 6대 원자적 창 제어 (`150ms` PID-HWND 캐시 및 `ensure_fresh_after_focus`) |
| **멀티모니터 & ROI 캡처 (1)** | `capture_screen` | DXGI 1.2 POH 링 GPU 캡처 + GDI 폴백, `<3~5ms` ROI 부분 영역 캡처, `ensure_fresh_after_focus`, 무손실/저지연 바이너리 스트리밍 |
| **프로세스 수명주기 (2)** | `launch_app`, `close_app` | 따옴표 안전 고속 실행(Win11 MSIX 실행 앨리어스 자식 핸드오프) 및 `WM_CLOSE` 정상 종료(+ 강제 종료 폴백) |

---

## 🚀 빌드 및 빠른 시작

### 요구 사항
- **OS**: Windows 10 / 11 (x64)
- **SDK**: [.NET 10 SDK](https://dotnet.microsoft.com/)

### 소스 빌드 및 단일 실행 파일 패키징
`TerkirdoComputer.csproj`는 기본적으로 `win-x64` Self-Contained + `PublishSingleFile=true` + `PublishReadyToRun=true` 계약을 내장하고 있습니다.

```powershell
# 디버그/릴리스 빌드
dotnet build TerkirdoComputer.csproj -c Release

# 단일 독립 실행 파일 생성 (publish/terkirdocomputer.exe)
dotnet publish TerkirdoComputer.csproj -c Release -o publish
```

---

### [트랙 1] MCP Stdio 연동
원클릭 자동 등록 명령으로 각 AI 클라이언트에 MCP 서버를 바로 연결할 수 있습니다:
```powershell
.\terkirdocomputer.exe install-codex-mcp
.\terkirdocomputer.exe install-claude-mcp
.\terkirdocomputer.exe install-gemini-mcp
.\terkirdocomputer.exe install-opencode-mcp
```

수동 JSON 설정이 필요한 클라이언트(Cursor, Windsurf, Claude Desktop 등)는 아래와 같이 등록합니다:
```json
{
  "mcpServers": {
    "terkirdo-computer": {
      "command": "C:\\path\\to\\terkirdocomputer.exe",
      "args": ["mcp"]
    }
  }
}
```

---

### [트랙 2] Hot-Plug 스킬 + REST API & WebSocket 데몬
에이전트 설정 재부팅 없이 데몬을 띄워 REST API, WebSocket(`/ws/control`), Swagger UI를 즉시 사용할 수 있습니다.

```powershell
# 1. 로컬 데몬 기동 (기본 포트 5005, Swagger UI: http://127.0.0.1:5005/swagger)
.\terkirdocomputer.exe serve --port 5005

# (선택) 원격 에이전트/Docker/WSL 접속 허용 시
.\terkirdocomputer.exe serve --port 7836 --allow-remote --token my-secret-token

# 2. 에이전트 스킬 디렉터리에 SKILL.md 배포
.\terkirdocomputer.exe install-skill
```

#### 탐색(Discovery) 및 호출 예시 (`?pid=` 무결합 라우트 & `timeslices`)
데몬 기동 시 `~/.terkirdo/serve.url`, `~/.terkirdo/serve.port`, `~/.terkirdo/serve.token` 파일이 생성되며, `GET /discover` 엔드포인트를 통해 활성 URL을 조회할 수 있습니다.

> **PowerShell 변수 주의**: PowerShell에서 `$PID`는 현재 셸 프로세스 ID를 담는 읽기 전용 상수 자동변수이므로, 대상 앱 PID를 저장할 때는 반드시 `$targetPid`(또는 `$gamePid`)를 사용하세요.

```bash
TOKEN=$(cat ~/.terkirdo/serve.token)
BASE_URL=$(curl -s http://127.0.0.1:5005/discover | grep -o '"activeUrl":"[^"]*' | cut -d'"' -f4)

# 1. 실행 중인 앱 목록 조회 (구조화된 items[].pid, target, processName, windowTitle, hwnd 포함)
curl -s -H "Authorization: Bearer $TOKEN" "$BASE_URL/api/apps"

# 2. 문자열 결합 없는 ?pid= 쿼리 라우트로 순수 클라이언트 캔버스 스냅샷 & 스크린샷 조회
curl -s -H "Authorization: Bearer $TOKEN" "$BASE_URL/api/apps/state?pid=12345&client_only=true&include_ax=false"
curl -s -H "Authorization: Bearer $TOKEN" "$BASE_URL/api/apps/screenshot?pid=12345&client_only=true&format=jpg" -o frame.jpg

# 3. JSON 바디 기반 창 포커스 전환 + 포커스 직후 신선 프레임 보장
curl -s -X POST -H "Content-Type: application/json" -H "Authorization: Bearer $TOKEN" \
  "$BASE_URL/api/windows/manage" \
  -d '{"pid": 12345, "action": "focus", "ensure_fresh_after_focus": true}'

# 4. 선언적 타임슬라이스 실행 (W+LShift 홀드 유지 + 3D 카메라 회전 SplitEvenly + 단발 Space 탭 + 100ms 핸드오프)
curl -s -X POST -H "Content-Type: application/json" -H "Authorization: Bearer $TOKEN" \
  "$BASE_URL/api/actions/timeslices" \
  -d '{
    "pid": 12345,
    "slice_ms": 33.3333,
    "total_delta_x": 180,
    "total_delta_y": -12,
    "focus_policy": "abort",
    "allow_same_pid": true,
    "handoff_grace_ms": 100,
    "slices": [
      {"hold": ["w", "lshift"]},
      {"hold": ["w", "lshift"], "tap": ["space"]},
      {"hold": ["w", "lshift"]}
    ]
  }'
```

---

### [트랙 3] 단독 CLI 실행
```powershell
# 환경 진단 (DPI 인식, 권한, DXGI 지원 여부)
.\terkirdocomputer.exe doctor --json

# 영구 설정 관리 (input.humanize, vision.waitPollHz 등)
.\terkirdocomputer.exe config list

# 구조화된 JSON 앱 목록 조회 및 클라이언트 캔버스 스냅샷 ($PID 대신 $targetPid 사용)
.\terkirdocomputer.exe list-apps --json
$targetPid = 12345
.\terkirdocomputer.exe snapshot "pid:$targetPid" --client-only

# 선언적 타임슬라이스 실행 (Set-Diff 연속 홀드 + FocusInterlock + Ctrl+F12 PanicBrake)
.\terkirdocomputer.exe timeslices --pid $targetPid --slice-ms 33.33 `
  --total-delta-x 120 --focus-policy abort --handoff-grace-ms 100 `
  --slices '[{"hold":["w"]},{"hold":["w"],"tap":["e"]}]'

# 120Hz 픽셀/영역 신호 대기 후 @centroid 자동 클릭
.\terkirdocomputer.exe wait-for --pid $targetPid --coordinate-space client --poll-hz 120 `
  --regions '[{"label":"orb","x":0,"y":0,"width":320,"height":180,"target_hex":"#FF3355","min_match_count":20}]' `
  --on-match '{"type":"click","target":"@centroid:orb","click_method":"hardware"}'

# 모든 홀드 입력 긴급 해제
.\terkirdocomputer.exe release-inputs
```

---

## 🛡️ 보안 및 안전 설계
- **기본 루프백 격리 (`127.0.0.1`)**: 명시적으로 `--allow-remote`를 지정하지 않는 한 외부 네트워크 접근을 차단합니다.
- **Host 헤더 및 Origin 검증**: 비루프백 Host 헤더(DNS Rebinding) 및 `/ws/control`의 비인가/`null` Origin 요청(CSWSH)을 `403 Forbidden`으로 차단합니다.
- **256비트 암호학적 Bearer 토큰**: `Authorization: Bearer <TOKEN>` 또는 `X-Terkirdo-Token: <TOKEN>` 헤더로만 인증하며, URL 쿼리 문자열(`?token=`) 전달은 보안상 `400 Bad Request`로 거부합니다.
- **전역 RFC 7807 예외 경계 (Zero-500)**: 모든 클라이언트 인자 오류·잘못된 `pid:` 구문·락 타임아웃·포커스 인터럽트를 자기교정 힌트가 포함된 정형 JSON(`400`/`404`/`408`/`409`)으로 반환합니다.
- **3계층 총순서 락 & 물리 안전장치**: `ActionLock`(35s 정렬) -> `ReleaseDispatchGate` -> `SyncRoot` 단방향 락 순서, PID 인지형 `FocusInterlock`, 그리고 유휴 단축키 탈취가 없는 물리 `Ctrl+F12` `PanicBrake`로 합성 입력 누수를 원천 차단합니다.
- **공유 메모리 로컬 한정**: `manage_shared_frame`(`/api/vision/shared-frame/*`)은 `127.0.0.1` 로컬 호출만 허용합니다.

---

## 🏗️ 디렉터리 구조

```text
TerkirdoComputer/
├── Program.cs                        # 진입점 (UTF-8 스트림 및 CLI 실행)
├── TerkirdoComputer.csproj           # .NET 10 단일 파일(ReadyToRun Self-Contained) 프로젝트 정의
├── Cli/
│   ├── CommandLineParser.cs          # CLI 서브커맨드 라우터 (mcp, serve, list-apps --json, timeslices 등)
│   └── Installers.cs                 # MCP 클라이언트 및 SKILL.md 원클릭 인스톨러
├── Core/
│   ├── Models.cs                     # 스냅샷, RunningAppItem, 타임슬라이스, 비전/궤적 도메인 모델
│   ├── OcuConfig.cs                  # 영구 설정 관리 (~/.terkirdo/config.json)
│   ├── ProblemDetails.cs             # RFC 7807 호환 구조화 오류 응답 모델
│   └── TextSelectionResolver.cs      # 텍스트 선택 범위 해석기
├── Mcp/
│   ├── McpServer.cs                  # JSON-RPC 2.0 Stdio MCP 서버 (v2.1.0)
│   ├── ProtocolModels.cs             # MCP 프로토콜 모델
│   └── ToolHandlers.cs               # 25개 원자적 도구 정의 및 실행 핸들러
├── Rest/
│   ├── ActionLock.cs                 # SemaphoreSlim 기반 하드웨어 액션 직렬화 잠금 (35s 정렬)
│   ├── RestEndpoints.cs              # REST (?pid= 별칭 포함) + 전역 RFC 7807 예외 경계 + /ws/control 라우팅
│   ├── RestServer.cs                 # Kestrel 인프로세스 데몬 및 5005 인도인접 게이트웨이 호스트
│   ├── SwaggerDocHelper.cs           # OpenAPI 3.0.3 스펙(v2.1.0) 및 Swagger UI 생성기
│   ├── TokenManager.cs               # 256비트 Bearer 토큰 및 메타데이터 파일 관리
│   └── WebSocketControlHub.cs        # Full-Duplex WS 제어 + 32B TKRF 스트리머 + emergency_stopped 브로드캐스트
├── Windows/
│   ├── ActiveInputTracker.cs         # 홀드 소유권(Manual/Timeslice), ReleaseDispatchGate, Post-ActionLock 핸드오프
│   ├── AutomationService.cs          # FlaUI.UIA3 UI 트리 순회, ListAppItems 정형 열거, 캔버스 스냅샷 서비스
│   ├── ClipboardService.cs           # UTF-16 텍스트 / PNG 이미지 클립보드 제어
│   ├── DxgiCapture.cs                # DirectX 11 DXGI 1.2 GPU 캡처 + 1-패스 AVX2 리드백 + 모니터 토폴로지 캐시
│   ├── DxgiFrameRing.cs              # 3-슬롯 POH 프레임 링, ref struct DxgiFrameLease & FrameGeneration 단락 평가
│   ├── FocusInterlock.cs             # 4-Case PID 인지형 포커스 인터락 (abort / pause_and_resume / allow_same_pid)
│   ├── FramePool.cs                  # 64 MiB 버킷 정렬 고빈도 프레임 메모리 풀
│   ├── HumanizedPhysics.cs           # Minimum-Jerk + Bezier 생체모방 물리 엔진
│   ├── InputInjector.cs              # 3단계 입력 주입 (app_post / stealth / hardware) 및 단일 UNICODE 타이핑
│   ├── NativeMethods.cs              # Win32 API P/Invoke 및 DPI/UIPI/응답성 가드 유틸리티
│   ├── PanicBrake.cs                 # 물리 Ctrl+F12 비상 브레이크 및 EnsureNotReservedPanicChord 차단기
│   ├── PrecisionTimer.cs             # 60Hz–120Hz 단조 증가 QPC & 고해상도 커널 대기 정밀 타이머
│   ├── ProcessManager.cs             # 프로세스 실행(Win11 MSIX 자식 핸드오프) 및 정상/강제 종료 관리
│   ├── ScreenCapture.cs              # DXGI + GDI 폴백 멀티모니터/ROI 캡처 & SurfaceFrameGeneration 신선도 펌프
│   ├── ScreenProbe.cs                # <1ms 무할당 사전 컴파일 RGB / FNV-1a 해시 / 무게중심 비전 프로브
│   ├── SharedFrameStreamService.cs   # 64B TKSM Seqlock 공유 메모리 프레임 스트리머
│   ├── TimesliceEngine.cs            # QPC 선언적 타임슬라이스 매트릭스, Set-Diff, SplitEvenly 엔진
│   ├── VisionWaitService.cs          # 120Hz 비차단 무할당 신호 대기 및 <2ms @centroid 반사
│   └── WindowManager.cs              # 150ms PID-HWND 캐시, 엄격한 pid: 파서 및 창 상태/위치/크기 제어
└── Skills/
    └── terkirdo-computer-use/
        └── SKILL.md                  # AI 에이전트용 전체 API·프로토콜·방어형 PID 레시피 상세 가이드
```

---

## 📚 상세 문서
모든 REST/WebSocket/TKSM 바이너리 스펙, 방어형 PID 조회 및 타임슬라이스 레시피, 전체 CLI 옵션 및 오류 코드는 [Skills/terkirdo-computer-use/SKILL.md](Skills/terkirdo-computer-use/SKILL.md)에서 확인할 수 있습니다.
