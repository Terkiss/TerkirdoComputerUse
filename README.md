# 🖥️ TerkirdoComputer (테르키르도컴퓨터)

<div align="center">

### Zero-Dependency .NET 10 C# Windows Desktop & 2D/3D Game Pure Real-Time I/O Engine (v2.3.0)

[![Framework](https://img.shields.io/badge/Framework-.NET%2010.0-purple.svg)](https://dotnet.microsoft.com/)
[![Version](https://img.shields.io/badge/Version-v2.3.0-blue.svg)](#)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%20%2F%2011%20(x64)-0078D6.svg)](#)
[![Tools](https://img.shields.io/badge/Tools-26%20Atomic%20Tools-success.svg)](#-26-tool-pure-real-time-io-suite)
[![Protocols](https://img.shields.io/badge/Protocols-MCP%20%7C%20REST%20%7C%20WebSocket%20(TKRF%2FTKIN)%20%7C%20TKSM-orange.svg)](#-핵심-아키텍처--v22--v23-주요-필러)

</div>

---

## 📖 프로젝트 개요

**TerkirdoComputer**는 AI 에이전트, VLM 컴퓨터 유즈 정책, Python 비전 루프(OpenCV / NumPy / PyTorch), 또는 C# 클라이언트가 **Windows 데스크톱 애플리케이션, 가려진 GPU 백그라운드 창, 그리고 2D/3D 게임(DirectX / Unity / Unreal / RawInput)**을 저지연으로 관측하고 정밀 제어할 수 있도록 설계된 **순수 C# .NET 10 기반 단일 실행 바이너리(`terkirdocomputer.exe`) CUA(Computer Use Agent) 엔진 (`v2.3.0`, 26-Tool Pure Real-Time I/O Engine Suite)**입니다.

Node.js나 외부 PowerShell 프로세스 스폰 없이 **FlaUI.UIA3**, **Win32 P/Invoke**, **Zero-NuGet COM WinRT `Windows.Graphics.Capture`(WGC)**, **DirectX 11 DXGI 1.2 GPU Desktop Duplication(3-Slot POH Frame Ring + GDI 자동 폴백)**을 단일 인프로세스로 통합하여, **MCP Stdio**, **Hot-Plug Skill + REST API (Swagger UI + `/discover` + RFC 7807 Zero-500 경계)**, **Full-Duplex WebSocket (`/ws/control` `TKRF` 프레임 + `TKIN` 바이너리 입력)**, **Zero-Copy 공유 메모리(`TKSM`)**, 그리고 **단독 CLI(`daemon status|stop|restart`, `cursor-state` 포함)**를 모두 지원합니다.

> **Pure Real-Time I/O 철학**: `TerkirdoComputer`는 초고속 **픽셀/프레임 출력 + 선언적 타임슬라이스/생체모방/32B `TKIN` 하드웨어 입력 + 저수준 신호 반사(Signal Reflex)**에 집중합니다. OCR·템플릿 매칭·YOLO·VLM 그라운딩 등 고수준 인식 로직은 호출자(Python/C#/LLM)가 공유 메모리(`TKSM`), WebSocket 바이너리 스트림(`TKRF`/`TKIN`), 또는 6-좌표계 REST/MCP 위에서 자유롭게 실행할 수 있습니다.

---

## ⚡ 핵심 아키텍처 & v2.2 / v2.3 주요 필러

### 1. [v2.3] 32바이트 리틀엔디안 `"TKIN"` 바이너리 WebSocket 입력 & `Utf8JsonReader` 제로카피 (`TkinProtocol.cs` · `WebSocketControlHub.cs`)
- **0 B/frame 정상 상태 무할당 입력 (`struct.pack("<IBBHIiihBB6BH", ...)`)**: `/ws/control` opcode `0x2`로 32바이트 `TKIN`(`Magic=0x4E494B54`, `Version=1`, `Op=0x01..0x08|0xFF`, `Flags`, `TargetPid`, `X`, `Y`, `WheelDelta`, `ButtonMask`, `VkCount`, `VkCodes[0..5]`, `Seq`) 바이너리 패킷을 수신하여 60–240Hz 게임 에이전트의 JSON 직렬화·GC 오버헤드를 제거합니다.
- **교차 소유권 `Ctrl+F12` 차단 & `tkin_ack`/`tkin_error`**: 모든 `TKIN` 패킷은 `PanicBrake` 예약 코드 검사와 선택적 `FocusInterlock`을 거치며, 텍스트 JSON 경로 역시 `Utf8JsonReader` 제로카피 파싱으로 고속 처리됩니다.

### 2. [v2.3] 인증된 루프백 데몬 수명주기 제어 (`DaemonControlService.cs` · `daemon status|stop|restart`)
- **CLI 수명주기 명령**: `terkirdocomputer.exe daemon status | stop | restart [--port <n>] [--timeout-ms <ms>] [--force] [--json]` (종료 코드 `0` 정상, `1` 오류, `2` 사용법, `3` 미실행, `4` 인증/3요소 프로세스 신원 불일치). 항상 `127.0.0.1` 루프백만 호출(Anti-SSRF)하며 `restart` 시 토큰을 argv가 아닌 `TERKIRDO_TOKEN` 환경변수로 안전하게 전파합니다.
- **루프백 전용 Bearer 인증 HTTP API**: `GET /api/daemon/status` 및 `POST /api/daemon/stop` (`instanceId` 검증, `202 Accepted`, WS 드레인 -> 홀드 해제 -> 공유 프레임 종료 -> Kestrel 종료 순서, 비루프백 `403`, 불일치 `409`, 드레인 중 `503`).

### 3. [v2.3] `Core/BuildInfo.cs` 단일 버전 SSOT & `UnifiedToolRegistry` 모듈 분해 (`Mcp/`)
- `Core/BuildInfo.cs`(`Version = "2.3.0"`, `ToolCount = 26`, `SuiteLabel = "26-Tool Pure Real-Time I/O Engine Suite"`)를 단일 진실 공급원으로 두고 CLI·MCP·OpenAPI·REST 버전 드리프트를 원천 제거합니다.
- `Mcp/UnifiedToolRegistry.cs`와 도메인별 분할 핸들러로 26개 도구의 스키마·디스패치 계약을 모듈화하여 유지보수성과 검증성을 높였습니다.

### 4. [v2.2] Tool #26 `get_cursor_state`, `include_cursor` & Copy-On-Overlay `draw_cursor` (`CursorService.cs`)
- **전용 무잠금 커서 조회**: `get_cursor_state` (`GET /api/vision/cursor`, CLI `cursor-state`, WS `op: "get_cursor_state"`)로 OS 커서 좌표, `mode`(`ui` | `locked3d` | `hidden`), `shape`(`arrow`, `ibeam`, `hand` 등)를 `ActionLock` 대기 없이 6개 좌표계로 즉시 조회합니다.
- **기본 메타데이터 & 선택적 커서 오버레이**: `get_app_state`, `capture_screen`, `probe_screen`은 기본으로 커서 메타데이터(`include_cursor: true`)를 포함하며, `draw_cursor: true`(`OcuConfig` `image.drawCursor`, 기본 `false`) 지정 시 DXGI/TKSM 원본 버퍼를 오염시키지 않는 Copy-On-Overlay 방식으로 스크린샷에 커서 레티클을 합성합니다.

### 5. [v2.2] 6-좌표계(`coordinate_space`) & `X-Terkirdo-*` 스크린샷 지오메트리 헤더 (`CoordinateTransform.cs`)
- **`window | client | screen | image | normalized | vlm1000`**: VLM 표준 `[0..1000]`(`vlm1000`), `[0.0..1.0]`(`normalized`), 다운스케일된 이미지 픽셀(`image` + `image_width`/`image_height` 오버라이드)을 모든 입력·비전·커서 도구에서 네이티브 지원합니다.
- **권위 있는 `X-Terkirdo-*` HTTP 헤더 & RFC 7807 좌표 검증**: 스크린샷 응답마다 `X-Terkirdo-Image-Width/Height`, `X-Terkirdo-Scale-X/Y`, `X-Terkirdo-Capture-Width/Height`, `X-Terkirdo-Coordinate-Space`, `X-Terkirdo-Capture-Backend`, `X-Terkirdo-Origin-X/Y`, `X-Terkirdo-Cursor-X/Y/Mode`를 방출하고, 범위 초과(`400 coordinate-out-of-range`)·지오메트리 누락(`400 image-geometry-missing`)·창 이동/리사이즈 드리프트(`409 stale-image-geometry`)를 결정론적으로 차단합니다.

### 6. [v2.2] Zero-NuGet COM `WgcCapture` 가려진 GPU 창 캡처 & `capture_backend` (`WgcCapture.cs`)
- **`capture_backend: auto | wgc | dxgi | print_window`** (`OcuConfig` `capture.backend`):
  - `auto` 모드: 비가림 창은 `dxgi -> wgc -> print_window -> gdi`, 다른 창에 가려진 DirectX/Electron/CEF GPU 창은 `wgc -> print_window -> dxgi -> gdi`로 자동 라우팅하여 포커스를 뺏지 않고 선명하게 캡처합니다.
  - 명시적 백엔드 지정 시 Fail-Closed(`422 unsupported-capture-backend`, `409 window-minimized`, `400 invalid-capture-backend`)를 보장합니다.

### 7. [v2.0–v2.1] Zero-Bitmap POH DXGI 링, 선언적 타임슬라이스, `FocusInterlock`, `Ctrl+F12` `PanicBrake` & 120Hz `wait_for`
- **Zero-Bitmap POH DXGI 프레임 링 (`DxgiFrameRing.cs` · `DxgiCapture.cs`)**: 3-슬롯 POH 링 + 1-패스 AVX2 알파 정규화 + `FrameGeneration` 단락 평가.
- **선언적 타임슬라이스 (`execute_timeslices` · `TimesliceEngine.cs`)**: QPC 에포크 스케줄링, `Set-Diff` 홀드 연속성, 무오차 `SplitEvenly` 3D 회전, 무블로킹 `handoff_grace_ms`, PID 인지형 `FocusInterlock`, Zero-Theft 물리 `Ctrl+F12` `PanicBrake`.
- **120Hz Signal Reflex (`wait_for`), `32B TKRF` WS 스트림, `64B TKSM` 공유 메모리 & `humanize`**: `ActionLock` 외부 `120Hz` 신호 감시 + `<2ms` `@centroid` 반응, `<0.05ms` 공유 메모리, Minimum-Jerk + Bezier 생체모방 입력.

---

## 🧰 26-Tool Pure Real-Time I/O Suite

| 카테고리 (개수) | 도구명 | 주요 역할 |
| :--- | :--- | :--- |
| **관측·커서·캔버스·비전 프로브 & 120Hz 반사 (6)** | `list_apps`, `get_app_state`, `get_cursor_state`, `query`, `probe_screen`, `wait_for` | 실행 중 창 정형 열거(`items`), 순수 게임 캔버스(`client_only`) + `capture_backend`(WGC/DXGI) + `draw_cursor`, **Tool #26 `get_cursor_state`**(무잠금 커서 좌표/모드/형태), UIA 트리 조회, `<1ms` RGB/FNV-1a/무게중심 프로브, `120Hz` 신호 대기 및 `<2ms` `@centroid` 자동 반응 |
| **Zero-Copy 공유 메모리 링 (1)** | `manage_shared_frame` | `Local\TerkirdoFrame_*` 64B `TKSM` Seqlock 더블 버퍼 시작/중지/상태 조회 (`owner_pid` 워치독 및 `FrameGeneration` 단락 평가) |
| **선언적 타임슬라이스·콤보 & 안전 제어 (3)** | `execute_timeslices`, `batch_actions`, `release_inputs` | QPC 스케줄링 다중 입력 타임슬라이스(`Set-Diff`, `SplitEvenly`, `handoff_grace_ms`, `FocusInterlock`, `Ctrl+F12` `PanicBrake`), 최대 200스텝 배치 매크로, 모든 홀드 긴급 해제 |
| **포인터·궤적·3D 카메라·키보드 & `humanize` (10)** | `click`, `move_mouse`, `follow_trajectory`, `drag`, `scroll`, `type_text`, `press_key`, `set_value`, `select_text`, `perform_secondary_action` | 6-좌표계(`window`/`client`/`screen`/`image`/`normalized`/`vlm1000`), 엄격한 `pid` 격리, `humanize` 생체역학 궤적, 60–120Hz QPC 웨이포인트, RawInput 3D 카메라 회전, 단일 `KEYEVENTF_UNICODE` 타이핑 및 UIA 값 주입 |
| **OS 클립보드 (2)** | `get_clipboard`, `set_clipboard` | UTF-16 텍스트 및 PNG 이미지 원자적 읽기/쓰기 (`paste: true` 즉시 붙여넣기 지원) |
| **창 관리 (1)** | `manage_window` | `focus`, `minimize`, `maximize`, `restore`, `move`, `resize` 6대 원자적 창 제어 (`150ms` PID-HWND 캐시 및 `ensure_fresh_after_focus`) |
| **멀티모니터 & ROI 캡처 (1)** | `capture_screen` | DXGI 1.2 POH 링 + Zero-NuGet WGC + GDI 폴백, `<3~5ms` ROI 부분 영역 캡처, `capture_backend`, `include_cursor`/`draw_cursor`, `ensure_fresh_after_focus` |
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

---

### [트랙 2] Hot-Plug 스킬 + REST API & WebSocket 데몬
```powershell
# 1. 로컬 데몬 기동 및 수명주기 제어 (Swagger UI: http://127.0.0.1:5005/swagger)
.\terkirdocomputer.exe serve --port 5005
.\terkirdocomputer.exe daemon status --json
.\terkirdocomputer.exe daemon restart --timeout-ms 5000
.\terkirdocomputer.exe daemon stop --timeout-ms 5000

# 2. 에이전트 스킬 디렉터리에 SKILL.md 배포
.\terkirdocomputer.exe install-skill
```

---

### [트랙 3] 단독 CLI 실행
```powershell
# 환경 진단 및 영구 설정 관리 (image.drawCursor, capture.backend, input.humanize 등)
.\terkirdocomputer.exe doctor --json
.\terkirdocomputer.exe config list

# 구조화된 JSON 앱 목록, 커서 상태, WGC 가려진 창 스냅샷 ($PID 대신 $targetPid 사용)
.\terkirdocomputer.exe list-apps --json
$targetPid = 12345
.\terkirdocomputer.exe cursor-state --pid $targetPid --coordinate-space vlm1000
.\terkirdocomputer.exe snapshot --pid $targetPid --client-only --capture-backend wgc --draw-cursor

# 데몬 상태 확인 / 재시작 / 중지
.\terkirdocomputer.exe daemon status --json
.\terkirdocomputer.exe daemon stop --timeout-ms 5000

# 선언적 타임슬라이스 실행 및 긴급 해제
.\terkirdocomputer.exe timeslices --pid $targetPid --slice-ms 33.33 `
  --total-delta-x 120 --focus-policy abort --handoff-grace-ms 100 `
  --slices '[{"hold":["w"]},{"hold":["w"],"tap":["e"]}]'
.\terkirdocomputer.exe release-inputs
```

---

## 🏗️ 디렉터리 구조

```text
TerkirdoComputer/
├── Program.cs                        # 진입점 (UTF-8 스트림 및 CLI 실행)
├── TerkirdoComputer.csproj           # .NET 10 단일 파일(ReadyToRun Self-Contained) 프로젝트 정의
├── Cli/
│   ├── CommandLineParser.cs          # CLI 라우터 (mcp, serve, daemon, cursor-state, list-apps --json, timeslices 등)
│   └── Installers.cs                 # MCP 클라이언트 및 SKILL.md 원클릭 인스톨러
├── Core/
│   ├── BuildInfo.cs                  # v2.3.0 단일 버전·도구 수(26)·SuiteLabel SSOT
│   ├── CoordinateTransform.cs        # 6-좌표계(window|client|screen|image|normalized|vlm1000) 변환 및 지오메트리 검증
│   ├── Models.cs                     # 스냅샷, CursorState, RunningAppItem, 타임슬라이스, 비전/궤적 도메인 모델
│   ├── OcuConfig.cs                  # 영구 설정 관리 (~/.terkirdo/config.json; image.drawCursor, capture.backend 포함)
│   ├── ProblemDetails.cs             # RFC 7807 호환 구조화 오류 응답 모델
│   └── TextSelectionResolver.cs      # 텍스트 선택 범위 해석기
├── Mcp/
│   ├── McpServer.cs                  # JSON-RPC 2.0 Stdio MCP 서버 (v2.3.0)
│   ├── ProtocolModels.cs             # MCP 프로토콜 모델
│   ├── ToolSchemaBuilder.cs          # 26개 도구 JSON Schema 생성기
│   ├── UnifiedToolRegistry.cs        # 26개 도구 모듈형 레지스트리 및 도메인별 핸들러 라우팅
│   ├── ToolHandlers.cs               # ToolHandlers 진입점 및 호환 파사드
│   ├── ToolHandlers.Input.cs         # 입력·타임슬라이스·궤적·배치 도메인 핸들러
│   ├── ToolHandlers.Observation.cs   # 관측·커서·비전 프로브·120Hz 대기·공유 메모리 핸들러
│   └── ToolHandlers.OsAndUia.cs      # UIA 쿼리·클립보드·창·프로세스 도메인 핸들러
├── Rest/
│   ├── ActionLock.cs                 # SemaphoreSlim 기반 하드웨어 액션 직렬화 잠금 (35s 정렬)
│   ├── DaemonControlService.cs       # 인증된 루프백 데몬 상태/중지/재시작 수명주기 컨트롤러
│   ├── RestContracts.cs              # REST 요청/응답 DTO 및 계약 모델
│   ├── RestEndpoints.cs              # REST 루트 라우터 + Host/Origin·Bearer 인증 미들웨어 + /ws/control
│   ├── Endpoints/                    # 도메인별 분할 REST 엔드포인트 (AppAndCapture / Action / OsAndDaemon)
│   ├── RestServer.cs                 # Kestrel 인프로세스 데몬 및 5005 로컬 게이트웨이 호스트
│   ├── SwaggerDocHelper.cs           # OpenAPI 3.0.3 스펙(v2.3.0) 및 Swagger UI 생성기
│   ├── TkinProtocol.cs               # 32B 리틀엔디안 TKIN 바이너리 입력 프로토콜 파서/검증기
│   ├── TokenManager.cs               # 256비트 Bearer 토큰 및 serve.json 3요소 신원 메타데이터 관리
│   └── WebSocketControlHub.cs        # Full-Duplex WS 제어 + 32B TKRF 스트리머 + 32B TKIN 무할당 입력 + Utf8JsonReader
├── Windows/
│   ├── ActiveInputTracker.cs         # 홀드 소유권(Manual/Timeslice), ReleaseDispatchGate, Post-ActionLock 핸드오프
│   ├── AutomationService.cs          # FlaUI.UIA3 UI 트리 순회, ListAppItems, GetCursorState, 캔버스 스냅샷 서비스
│   ├── ClipboardService.cs           # UTF-16 텍스트 / PNG 이미지 클립보드 제어
│   ├── CursorService.cs              # 실시간 OS 커서 위치·형태·모드(ui|locked3d|hidden) 및 Copy-On-Overlay 합성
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
│   ├── ScreenCapture.cs              # DXGI + WGC + PrintWindow + GDI 라우팅 캡처 & SurfaceFrameGeneration 신선도 펌프
│   ├── ScreenProbe.cs                # <1ms 무할당 사전 컴파일 RGB / FNV-1a 해시 / 무게중심 비전 프로브
│   ├── SharedFrameStreamService.cs   # 64B TKSM Seqlock 공유 메모리 프레임 스트리머
│   ├── TimesliceEngine.cs            # QPC 선언적 타임슬라이스 매트릭스, Set-Diff, SplitEvenly 엔진
│   ├── VisionWaitService.cs          # 120Hz 비차단 무할당 신호 대기 및 <2ms @centroid 반사
│   ├── WgcCapture.cs                 # Zero-NuGet COM WinRT Windows.Graphics.Capture 가려진 GPU 창 캡처
│   └── WindowManager.cs              # 150ms PID-HWND 캐시, 엄격한 pid: 파서 및 창 상태/위치/크기 제어
└── Skills/
    └── terkirdo-computer-use/
        └── SKILL.md                  # AI 에이전트용 전체 API·프로토콜·방어형 PID·TKIN·데몬 레시피 상세 가이드
```

---

## 📚 상세 문서
모든 REST/WebSocket/TKRF/TKIN/TKSM 바이너리 스펙, 6-좌표계 및 WGC 캡처, 데몬 수명주기, 방어형 PID 조회 및 타임슬라이스 레시피, 전체 CLI 옵션 및 오류 코드는 [Skills/terkirdo-computer-use/SKILL.md](Skills/terkirdo-computer-use/SKILL.md)에서 확인할 수 있습니다.
