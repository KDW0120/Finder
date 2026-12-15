# DualPane Finder — 오프라인·인트라넷 개발 작업지시서 (v2.0 정밀 명세판)

> **문서 목적**: 외부 인터넷·디자인 툴(Stitch)·외부 CDN에 접근할 수 없는 인트라넷/폐쇄망 환경에서, **본 문서 하나만으로** Windows용 듀얼 파일 탐색기 **DualPane Finder**의 **픽셀 단위 레이아웃, 텍스트 크기, 버튼 배치, 줄바꿈(개행) 방지 규칙, UI·UX, 전체 기능, 단일 EXE 빌드 결과물**을 100% 동일하게 재현하기 위한 완전 자립형 명세서입니다.

---

## 1. 프로젝트 개요 및 실행·빌드 환경

### 1.1 제품 요약
- **제품명**: `DualPane — 듀얼 파일 탐색기` (`DualPaneFinder.exe`)
- **대상 OS**: Windows 10 / Windows 11 (x64)
- **핵심 컨셉**: 왼쪽·오른쪽 50:50 듀얼 패널 기반의 고가독성 Windows 파일 관리 유틸리티 (폴더 트리 사이드바 없음).
- **주요 기능**:
  - Windows 탐색기 실제 OS 아이콘 표시 (`SHGetFileInfoW` + 메모리 캐시)
  - 멀티 탭 워크스페이스, 패널별 방문 히스토리 뒤로 가기(`Alt+←`), 홈 위치 지정/이동, 즐겨찾기, UNC 공유(`\\서버`) 열람
  - 다중 동시 복사·이동·삭제, 내부 드래그앤드롭 + **창 밖 외부 앱 끌어 놓기(`OLE DoDragDrop`)**, Windows 클립보드 파일 복사/붙여넣기
  - **타임스탬프 이중 백업** (최대 2곳 동시 저장, 초 단위 `_YYYYMMDD_HHmmss`, 폴더 백업 방식: **무압축 ISO 9660+Joliet `.iso` 생성** / **폴더째 복사** 선택)
  - **Windows 네이티브 ISO 마운트/해제** (마운트 시 해당 패널 즉시 열기, 해제 시 각 패널 홈 위치 자동 복귀, 드롭박스 인라인 `eject` 해제 버튼)
  - 우클릭 무압축(Store) ZIP 압축하기 및 압축풀기(`.zip`/`.7z`/`.rar`/`.tar`/`.gz`/`.tgz`)
  - 모든 작업 완료 후 시스템 자동 종료 예약 및 취소

### 1.2 오프라인·인트라넷 필수 제약 조건
1. **외부 CDN 사용 절대 금지**: Tailwind CDN, Google Fonts, Google Material Symbols 웹폰트 등에 의존하지 않습니다.
   - CSS는 순수 CSS Custom Properties(변수)와 바닐라 CSS로만 작성합니다.
   - 폰트는 Windows 기본 내장 폰트 스택(`"Malgun Gothic"`, `"Segoe UI"`, `"Consolas"`)을 기본으로 사용합니다.
   - 모든 UI 아이콘은 **인라인 SVG**(`viewBox="0 0 24 24"`, `fill: currentColor`)로 내장합니다. (단, 파일 목록/드래그 고스트의 파일·폴더 아이콘은 Win32 `SHGetFileInfoW`로 추출한 20×20 PNG Data URL을 우선 렌더링하고 실패 시 인라인 SVG로 폴백)
2. **단일 실행 파일(`dist\DualPaneFinder.exe`) 빌드**:
   - 컴파일러: Windows 기본 내장 `.NET Framework 4.x` `C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe`
   - **C# 5 문법 엄격 준수**: `$""` 문자열 보간, `?.` 널 조건부 연산자, `nameof(...)`, `out var`, 식 본문 멤버(`=>`) 사용 금지.
   - 참조 어셈블리: `System.dll`, `System.Core.dll`, `System.IO.Compression.dll`, `System.Drawing.dll`, `System.Windows.Forms.dll`, `System.Web.Extensions.dll`, `Microsoft.VisualBasic.dll`
   - UI 호스트: `Microsoft.Web.WebView2` (`Core.dll`, `WinForms.dll`, `runtimes\win-x64\native\WebView2Loader.dll`)를 `/resource:`로 EXE 내부에 임베딩:
     - 앱 시작 시 `AppDomain.CurrentDomain.AssemblyResolve`로 매니지드 DLL 로드
     - `WebView2Loader.dll`은 `%LOCALAPPDATA%\DualPaneFinder\native\<버전>\`에 자동 추출 후 Win32 `LoadLibrary` 선로드
     - `src\ui\index.html`은 임베디드 리소스(`DualPaneFinder.index.html`)로 내장 후 `NavigateToString` 로드
3. **자체 전자서명 미적용**: 빌드 산출물은 서명 없는 순수 `dist\DualPaneFinder.exe` 단일 파일로 출력합니다.

### 1.3 프로젝트 디렉토리 구조
```text
Finder/
├─ build.ps1                 # 아이콘 생성(app.ico) + csc.exe 단일 EXE 빌드 스크립트
├─ assets/
│  └─ app.ico                # 빌드 시 자동 생성 (16, 32, 48, 256px PNG-in-ICO)
├─ src/
│  ├─ Program.cs             # DPI 설정, 임베디드 WebView2 로더, --smoke-test 진입점
│  ├─ Models.cs              # DTO(DriveEntry, MountedIsoEntry, FileEntry 등) 및 AppSettings
│  ├─ IsoWriter.cs           # 순수 C# 무압축 스트리밍 ISO 9660 Level 3 + Joliet(UTF-16BE) 작성기
│  ├─ FileService.cs         # 파일시스템·UNC·SHGetFileInfo 아이콘·ISO 마운트/해제·전송·백업·압축 서비스
│  ├─ MainForm.cs            # 프레임리스 WinForms 창, OLE DoDragDrop 외부 드래그, WebView2 RPC 브릿지
│  └─ ui/
│     └─ index.html          # 오프라인 단일 HTML(순수 CSS + 마크업 + 인라인 SVG + JS)
├─ vendor/webview2/extracted/ # WebView2 SDK DLL 3종 (사내 반입/로컬 배치)
└─ dist/
   └─ DualPaneFinder.exe     # 최종 단일 실행 파일
```

---

## 2. 디자인 시스템 명세 — "DualPane Warm Forest"

### 2.1 시각 철학
- **Minimalism + Soft Technical**: 따뜻한 미색(`#F9FAF7`) 캔버스 위에 **Forest Green(`#00652C`, 주 작업/복사/활성 원본/ISO)**, **Warm Amber(`#904D00`, 이동/압축/주의)**, **Crimson Red(`#BA1A1A`, 삭제/마운트 해제)** 로 작업 성격을 명확히 구분합니다.
- 무거운 그림자 대신 **표면 톤 계층**과 **1px 저대비 외곽선(`--outline-variant`)**을 사용합니다.

### 2.2 색상 토큰 (Light / Dark)

| CSS 변수 | 역할 | Light (`:root`) | Dark (`html.dark`) |
|---|---|---|---|
| `--primary` | 활성 원본 패널, 복사, 주요 액션, 백업/ISO/압축풀기 아이콘 | `#00652C` | `#79DB8D` |
| `--on-primary` | Primary 위 텍스트/아이콘 | `#FFFFFF` | `#003916` |
| `--primary-container` | Primary 호버/강조 배경 | `#15803D` | `#15803D` |
| `--on-primary-container` | Primary Container 위 텍스트 | `#D3FFD5` | `#D3FFD5` |
| `--secondary` | 이동, 폴더/압축하기 강조, 드래그 이동 | `#904D00` | `#FFB77D` |
| `--on-secondary` | Secondary 위 텍스트 | `#FFFFFF` | `#4D2600` |
| `--secondary-container` | 이동 배지/보조 컨테이너 | `#FE932C` | `#D97707` |
| `--on-secondary-container` | Secondary Container 위 텍스트 | `#663500` | `#3C1C00` |
| `--tertiary` | 보조 포인트 (PDF 폴백 아이콘 등) | `#97344A` | `#FFB2BD` |
| `--error` | 삭제 버튼, 마운트 해제(`eject`), 오류 상태 | `#BA1A1A` | `#FFB4AB` |
| `--on-error` | Error 위 텍스트 | `#FFFFFF` | `#690005` |
| `--error-container` | 삭제 경고 박스, 삭제/해제 호버 배경 | `#FFDAD6` | `#93000A` |
| `--on-error-container` | Error Container 위 텍스트 | `#93000A` | `#FFDAD6` |
| `--background` / `--surface` | 앱 기본 캔버스 | `#F9FAF7` | `#111413` |
| `--surface-container-lowest` | 활성 파일 테이블, 입력창, 모달, 팝오버 | `#FFFFFF` | `#0C0F0D` |
| `--surface-container-low` | 타이틀바, 비활성 패널, 안내 박스 | `#F3F4F1` | `#191C1B` |
| `--surface-container` | 비활성 탭, 호버 배경 | `#EDEEEB` | `#1D201F` |
| `--surface-container-high` | 탭 호버 배경 | `#E7E8E6` | `#282B29` |
| `--surface-container-highest` | 프로그레스 트랙, 최상위 중립 표면 | `#E2E3E0` | `#333534` |
| `--on-surface` | 기본 본문 텍스트 | `#191C1B` | `#E2E3E0` |
| `--surface-variant` | 선택 행 강조, 활성 배지, 원형 아이콘 배지 | `#DAE6D7` | `#253828` |
| `--on-surface-variant` | 보조 텍스트, 메타 정보, 비활성 아이콘 | `#3F493F` | `#BECABC` |
| `--outline` | 강한 테두리 | `#6F7A6E` | `#889487` |
| `--outline-variant` | 기본 1px 구분선/테두리 | `#BECABC` | `#3F493F` |
| `--scrim` | 모달 백드롭 | `rgba(25, 28, 27, 0.42)` | `rgba(0, 0, 0, 0.58)` |
| `--shadow-modal` | 모달/팝오버 그림자 | `0 12px 32px rgba(25,28,27,0.16)` | `0 12px 36px rgba(0,0,0,0.5)` |
| `--shadow-menu` | 컨텍스트 메뉴 그림자 | `0 8px 24px rgba(25,28,27,0.14)` | `0 8px 24px rgba(0,0,0,0.45)` |
| `--drop-move-bg` | 드래그 이동 대상 하이라이트 | `rgba(144, 77, 0, 0.11)` | `rgba(255, 183, 125, 0.16)` |
| `--drop-copy-bg` | 드래그 복사 대상 하이라이트 | `rgba(0, 101, 44, 0.11)` | `rgba(121, 219, 141, 0.16)` |

### 2.3 오프라인 폰트 스택·반경·모션 토큰
```css
--font-display: "Atkinson Hyperlegible", "Noto Sans KR", "Malgun Gothic", "Segoe UI", sans-serif;
--font-body: "Cabin", "Noto Sans KR", "Malgun Gothic", "Segoe UI", sans-serif;
--font-mono: "Source Code Pro", "Consolas", "D2Coding", monospace;

--radius-sm: 4px;       /* 체크박스, 배지, 탭 닫기, 창 제어, 컨텍스트 메뉴 행 */
--radius-default: 6px;  /* 버튼, 입력창, 아이콘 버튼, 라디오 카드, 안내 박스 */
--radius-md: 10px;      /* 좌/우 패널, 모달 카드, 드라이브 팝오버, 컨텍스트 메뉴, 작업 대기열 */
--radius-lg: 14px;
--radius-full: 9999px;  /* 원형 모달 아이콘 배지(40px), 프로그레스 바, 카운트 필 */

--t-state: 100ms ease-out;
--t-enter: 180ms cubic-bezier(0.2, 0, 0, 1);
--t-exit: 140ms cubic-bezier(0.3, 0, 1, 1);
```
- **전역 리셋 필수**:
  - `*, *::before, *::after { box-sizing: border-box; margin: 0; padding: 0; }`
  - `button, input, select { font-family: inherit; }` (미지정 시 Windows 기본 `Gulim`/`Arial`로 깨지고 버튼 폭이 달라짐!)
  - `.tabular-nums { font-variant-numeric: tabular-nums; }` — 파일 크기, 수정 날짜, 여유 공간, 진행률, 속도, 카운트에 필수 적용.

### 2.4 앱 아이콘(`assets/app.ico`) 생성 규격
- 크기: `16×16`, `32×32`, `48×48`, `256×256` 멀티 해상도 PNG-in-ICO
- 그래픽 구성:
  - 외곽 6% 여백, 반경 20% 둥근 사각형 배경 `#00652C`
  - 내부 20% 여백 안에 좌/우 2개 세로 패널 사각형(간격 8%): 왼쪽 `#F9FAF7`, 오른쪽 `#D3FFD5` (알파 235)
  - 왼쪽 패널 상단 22% 위치에 주황색 강조 바 `#FE932C` (너비 64%, 높이 9%)

---

## 3. 픽셀 정밀 레이아웃 · 타이포그래피 · 개행 방지 규격서

> **중요 (폐쇄망 UI 불일치 방지 섹션)**: 아래 치수·폰트·`white-space: nowrap`·`flex-shrink: 0`·`min-width: 0` 규칙을 그대로 지켜야 한글 텍스트의 의도치 않은 줄바꿈(개행), 버튼 찌그러짐, 드롭박스/팝업 너비 어긋남이 발생하지 않습니다.

### 3.1 전체 화면 와이어프레임 (최신 버튼 위치 기준)

```text
┌─────────────────────────────────────────────────────────────────────────────────────────────────┐
│ [로고 24px] [탭1: C:\ ↔ D:\ ×] [+]               (드래그 여백)           [🌙] [─] [❐] [×]      │ ← 커스텀 타이틀바 (min-h 40px)
├─────────────────────────────────────────────────────────────────────────────────────────────────┤
│ 파일 작업 (16px/700)                    │ [☐ 👁 숨김 파일 표시]                                  │ ← 명령 표시줄 (padding 8px 16px)
│ 왼쪽 패널 선택됨 · N개 항목 (크기)      │  [복사→][이동→] [←복사][←이동] [백업설정] [빈폴더삭제] [선택삭제] │
├───────────────────────────────────────────────┬─────────────────────────────────────────────────┤
│ [◧] 왼쪽 패널 [활성 원본]                     │ [◨] 오른쪽 패널 [대상 폴더]                     │ ← 패널 헤더 1행 (gap 8px)
│     [드라이브 트리거 190~236px ▾][⏏][📁+][↻][↑]│     [드라이브 트리거 190~236px ▾][⏏][📁+][↻][↑]  │   (eject는 상시표시·비ISO시 disabled)
│ [🏠][←] [C: ▸ Users ▸ Work ✎]   [🔍 파일필터] │ [🏠][←] [D: ▸ Backup ✎]          [🔍 파일필터]  │ ← 패널 헤더 2행 (h 32px, gap 8px)
├───────────────────────────────────────────────┼─────────────────────────────────────────────────┤
│ ☐(40)│ 이름(auto)         │크기(96)│날짜(142) │ ☐(40)│ 이름(auto)         │크기(96)│날짜(142)   │ ← 고정 열 테이블 (행 높이 32px)
│ ☐    │ [OS20px] 계약서    │ 폴더   │ 2026-... │ ☐    │ [OS20px] 백업.iso [마운트됨(F:)]│128 MB│  │   (table-layout: fixed)
├───────────────────────────────────────────────┴─────────────────────────────────────────────────┤
│ [☰] 다중 작업 대기열 [대기 중인 작업 없음]                      [종료 취소] [☐ 완료 후 시스템 종료]│ ← 다중 작업 대기열 (margin 0 16px 6px)
├─────────────────────────────────────────────────────────────────────────────────────────────────┤
│ ✔ 준비됨 · 안내 메시지...   드래그:이동/Ctrl복사/창밖내보내기 | 더블클릭 | Ctrl+T | Tab | F2 | F7 │ ← 하단 상태바 (padding 6px 16px)
└─────────────────────────────────────────────────────────────────────────────────────────────────┘
```

### 3.2 구역별 정확한 치수 · 폰트 크기 · 패딩 명세표

#### A. 상단 타이틀바 & 탭바 (`.caption-bar`)
| 요소 | CSS 셀렉터 | 크기 / 간격 | 폰트 크기 / 굵기 / 행간 | 아이콘 크기 |
|---|---|---|---|---|
| 타이틀바 컨테이너 | `.caption-bar` | `min-height: 40px`, `padding: 6px 12px 0 16px`, `gap: 12px` | — | — |
| 앱 로고 | `.app-logo` | `24×24px`, `margin-bottom: 6px`, `radius: 4px` | — | `15px` |
| 워크스페이스 탭 | `.workspace-tab` | `padding: 6px 12px`, `gap: 8px`, `margin-bottom: 2px` (활성은 `-1px`, `padding-bottom: 7px`) | `.tab-label`: `13px / 600 / 16px`, `max-width: 200px` | 닫기 `16×16px` 버튼 |
| 새 탭 버튼 (`+`) | `.new-tab-btn` | `28×28px`, `margin-bottom: 4px`, `flex-shrink: 0` | — | `18px` |
| 창 제어 버튼 4개 | `.caption-btn` | `32×28px`, `gap: 4px`, 순서: **테마(`btn-theme`) · 최소화 · 복원/최대화 · 닫기** | — | 테마/최소화/닫기 `16px`, 복원 `14px` |

#### B. 통합 명령 표시줄 (`.command-bar-wrap`)
| 요소 | CSS 셀렉터 | 크기 / 간격 | 폰트 크기 / 굵기 / 행간 | 아이콘 크기 |
|---|---|---|---|---|
| 바 래퍼 | `.command-bar-wrap` | `padding: 8px 16px` | — | — |
| 제목 (`파일 작업`) | `.summary-block h1` | — | `16px / 700 / 22px` (`--font-display`) | — |
| 요약 서브텍스트 | `.summary-block p` | `margin-top: 1px` | `12px / 400 / 16px` | — |
| 숨김 파일 토글 | `.hidden-toggle` | `padding-left: 14px`, `border-left: 1px`, `gap: 6px` | `13px / 600` | `16px` |
| 방향 버튼 그룹 (좌→우, 우→좌) | `.action-group` | `padding: 4px`, `gap: 4px`, `radius: 10px`, `border: 1px` | — | — |
| 기본/보조/백업설정/빈폴더 버튼 | `.btn` | `padding: 8px 12px`, `gap: 6px`, `radius: 6px` | `14px / 600 / 18px` | `17~18px` |
| 선택 삭제 버튼 | `.btn-destructive` | `padding: 8px 16px`, `gap: 6px`, `radius: 6px` | `14px / 600 / 18px` | `18px` |
| 소형 버튼 (종료 취소 등) | `.btn-sm` | `padding: 5px 12px` | `13px / 600 / 16px` | — |

#### C. 좌/우 패널 헤더 · 브레드크럼 · 검색창 (`.pane`)
| 요소 | CSS 셀렉터 | 크기 / 간격 | 폰트 크기 / 굵기 / 행간 | 아이콘 크기 |
|---|---|---|---|---|
| 워크스페이스 그리드 | `.workspace` | `padding: 10px 16px`, `grid-template-columns: 1fr 1fr`, `gap: 16px` (`<=900px`에서 1열) | — | — |
| 패널 외곽선 | `.pane` / `.pane.active` | 비활성: `1px solid --outline-variant`, 활성: `2px solid --primary`, `min-width: 0`, `min-height: 0` | — | — |
| 패널 헤더 래퍼 | `.pane-header` | `padding: 8px 12px`, `gap: 6px` | — | — |
| 패널 제목 / 배지 | `.pane-title` / `.pane-badge` | `gap: 8px` / 배지 `padding: 2px 8px` | 제목 `15px / 600 / 20px`, 배지 `11px / 600 / 14px` | `18px` |
| **1행 우측 버튼 순서** | `.pane-controls` | `gap: 4px` · 순서: **`[드라이브 트리거]` `[eject(#unmount)]` `[새 폴더]` `[새로고침]` `[상위 폴더]`** | — | `17px` |
| 드라이브 트리거 버튼 | `.drive-trigger` | `height: 32px`, `min-width: 190px`, `max-width: 236px`, `padding: 0 10px` (열림 시 `2px border` + `padding: 0 9px`) | `12px / 500` (`--font-mono`) | 좌/우 `16px` |
| 정사각 아이콘 버튼 | `.icon-btn` | `32×32px`, **`flex-shrink: 0`**, `radius: 6px` | — | `17px` |
| **2행 좌→우 순서** | `.pane-header-bottom` | `gap: 8px` · 순서: **`[홈(#home)]` `[뒤로 가기(#back)]` `[브레드크럼 바(flex:1)]` `[검색창(170px)]`** | — | `17px` |
| 브레드크럼 바 | `.breadcrumb-wrap` | `height: 32px`, `flex: 1`, `min-width: 0`, `padding: 0 8px 0 10px`, `gap: 4px` | 일반 세그먼트 `12px`, 현재 폴더 `13px / 600`, 직접입력 `12px mono` | 루트 `15px`, 화살표 `14px`, 편집 `14px` |
| 파일 필터 검색창 | `.search-box` / `.search-input` | `width: 170px`, `flex-shrink: 0`, `height: 32px`, `padding: 0 8px 0 30px` | `12px / 400` | 좌측 돋보기 `15px` (`left: 9px`) |

#### D. 드라이브 드롭다운 팝오버 (`.drive-popover`)
| 요소 | CSS 셀렉터 | 크기 / 간격 | 폰트 크기 / 굵기 | 비고 |
|---|---|---|---|---|
| 팝오버 컨테이너 | `.drive-popover` | **`width: 312px`**, `max-height: calc(100vh - 180px)`, `top: calc(100% + 6px)`, `right: 0`, `padding: 6px 0`, `z-index: 35` | — | 스크롤 시 `overflow-y: auto` |
| 섹션 제목 / 카운트 행 | `.drive-popover-section` / `-row` | `padding: 5px 12px 4px` | `11px / 600` (카운트 `11px / 500 mono`) | — |
| 일반 드라이브/빠른폴더 행 | `.drive-opt` | `padding: 7px 12px`, `gap: 8px`, `justify-content: space-between` | 드라이브 `12px / 500 mono`, 빠른폴더 `12.5px / 500 body` | 우측 공간 `max-width: 150px`, `11.5px mono` |
| ISO/즐겨찾기/네트워크 행 | `.drive-net-row` | `padding: 5px 10px 5px 12px`, `gap: 8px` | ISO 1행 `12px mono`, 2행(`.drive-iso-sub`) `11px body` | 우측 인라인 액션 버튼 `24×24px` (`.drive-net-del`) |
| 하단 등록/관리 버튼 | `.drive-popover-action` | `padding: 8px 12px`, `gap: 8px` | `13px / 600`, `color: --primary` | `white-space: nowrap` |

#### E. 파일 테이블 & 패널 푸터 (`table.file-table`)
| 요소 | CSS 셀렉터 | 크기 / 고정 폭 / 패딩 | 폰트 크기 / 굵기 | 비고 |
|---|---|---|---|---|
| 테이블 레이아웃 | `table.file-table` | **`width: 100%`, `table-layout: fixed`**, `border-collapse: collapse` | — | **고정 열 폭 미지정 시 긴 파일명이 날짜 열을 밀어냄!** |
| 열 1: 체크박스 | `.col-check` | **`width: 40px`**, `padding: 4px 12px`, `text-align: center` | 체크박스 `15×15px` | 헤더 패딩 `6px 12px` |
| 열 2: 이름 | `.col-name` | **`width: auto`**, `padding: 4px 8px` | `.row-name-text`: `14px / 400` | 아이콘 `20×20px`, 이름과 간격 `8px` |
| 열 3: 크기 | `.col-size` | **`width: 96px`**, `padding: 4px 12px`, `text-align: right` | `12px / 500 mono`, `tabular-nums` | — |
| 열 4: 수정한 날짜 | `.col-date` | **`width: 142px`**, `padding: 4px 16px 4px 8px`, `text-align: right` | `12px / 500 mono`, `tabular-nums` | `YYYY-MM-DD HH:mm` |
| 데이터 행 높이 | `tbody tr` | **`height: 32px`** (컴팩트 고밀도) | — | 숨김 행 `opacity: 0.72`, 숨김 OS 아이콘 `opacity: 0.5` |
| 행 내부 배지 | `.hidden-badge`, `.iso-mounted-badge` | `padding: 1px 6px`, `radius: 4px`, `flex-shrink: 0` | `11px / 600` | `숨김`, `마운트됨 (F:)` |
| 패널 푸터 | `.pane-footer` | `padding: 6px 16px` | `12px` (여유 공간 `mono tabular-nums`) | — |

#### F. 다중 작업 대기열 & 하단 상태바
| 요소 | CSS 셀렉터 | 크기 / 간격 | 폰트 크기 / 굵기 |
|---|---|---|---|
| 대기열 컨테이너 | `.progress-panel` | `margin: 0 16px 6px 16px`, `padding: 6px 14px`, `gap: 6px`, 목록 `max-height: 120px` | 제목 `13px / 600`, 배지 `11px / 600`, 종료 토글 `13px / 600` |
| 작업 행 우측 블록 | `.job-right` | `min-width: 400px` (`<=960px`에서 `width: 100%`), `gap: 10px` | 속도 `width: 92px` (`12px mono`), 개수 `width: 66px` (`12px mono`), 퍼센트 `width: 40px` (`13px / 600`), 트랙 `height: 8px`, 취소 `24×24px` |
| 하단 상태바 | `.status-bar` | `padding: 6px 16px`, `gap: 12px` | 좌측 토스트 `12px`, 우측 힌트 `11.5px mono` |

---

### 3.3 팝업 · 모달 · 컨텍스트 메뉴 정밀 규격표

| 팝업 / 모달 | 최대 너비 (`max-width`) / 최소 너비 | 패딩 / 간격 | 핵심 폰트 & 내부 레이아웃 치수 |
|---|---|---|---|
| **우클릭 컨텍스트 메뉴** (`.context-menu`) | **`min-width: 236px`** (소스 `min-width: 196px` + 항목 **`white-space: nowrap` 필수!**) | `padding: 6px`, 항목 `padding: 7px 10px`, `gap: 10px`, 구분선 `margin: 4px 6px` | 항목 `13px / 400`, 아이콘 `16px`, 우측 배지(`.ctx-badge`)·단축키(`.ctx-kbd`) `11px`, `margin-left: auto`, `padding-left: 12px` |
| **기본 입력 모달** (네트워크·새폴더·새파일·이름변경) | **`max-width: 440px`** | `padding: 24px`, 폼 `gap: 14px`, 필드 `gap: 5px` | 제목 `19px / 700`, 라벨 `13px / 600`, 입력창 `padding: 8px 12px`, `14px` (mono `12.5px`) |
| **삭제 확인 모달** (`#delete-confirm-modal`) | **`max-width: 440px`**, `border-color: --error` | `padding: 24px`, 미리보기 `max-height: 156px`, `padding: 10px 12px` | 원형 배지 `40×40px`, 부제 `12px`, 프롬프트 `14px`, 경고 박스 `12px / 1.45`, 휴지통 토글 `12.5px` |
| **복사·이동 확인 모달** (`#transfer-confirm-modal`) | **`max-width: 512px`** | `padding: 24px`, 경로 박스 `padding: 10px 12px` | 모드 전환 버튼 `padding: 4px 12px`, `12.5px / 600`; **동일 파일명 처리 3열 그리드**: `grid-template-columns: repeat(3, minmax(0, 1fr))`, `gap: 8px`, 비선택 `padding: 9px 10px; border: 1px`, 선택 `padding: 8px 9px; border: 2px` (1px 패딩 보정으로 선택 시 흔들림 0px!) |
| **타임스탬프 백업 설정 모달** (`#backup-settings-modal`) | **`max-width: 528px`** | `padding: 24px`, `form-stack gap: 14px`, 찾아보기 버튼 `height: 36px; padding: 0 12px` | **폴더 백업 방식 2열 그리드**: `grid-template-columns: repeat(2, minmax(0, 1fr))`, `gap: 8px`, 비선택 `padding: 10px 12px; border: 1px`, 선택 `padding: 9px 11px; border: 2px`; 카드 제목 `12.5px / 600`, 권장 배지 `11px / 600; padding: 2px 6px`, 카드 설명 `11.5px / 1.38`; 규칙 안내 박스 `padding: 12px`, 본문 `12px`, 예시 `11.5px mono; word-break: break-all` |
| **드래그 고스트 카드** (`#drag-ghost`) | `min-width: 196px`, `max-width: 320px` | `padding: 8px 12px`, `gap: 4px` (2줄 구조) | 1행: 18×18 OS 아이콘 + `13px / 600` 파일명 + `11px / 700` 개수 배지; 2행: `11.5px / 600` 이동/복사/외부 안내 |

---

### 3.4 ★ 개행(줄바꿈) 금지 · 말줄임 · 축소 방지 필수 CSS 규칙표

> 폐쇄망에서 UI를 구현할 때 **가장 자주 깨지는 부분이 한글 텍스트의 의도치 않은 줄바꿈(개행)**입니다. 아래 요소들은 반드시 표기된 CSS 속성을 누락 없이 적용해야 합니다.

| 대상 요소 | 필수 CSS 규칙 | 누락 시 발생하는 UI 깨짐 |
|---|---|---|
| **모든 버튼 (`.btn`, `.backup-browse-btn`, `.transfer-mode-btn`, `.saved-network-del`)** | `white-space: nowrap; flex-shrink: 0;` | `백업 설정`, `빈 폴더 삭제`, `찾아보기`, `설정 저장` 등이 2줄로 꺾임 |
| **컨텍스트 메뉴 항목 (`.ctx-item`, `.ctx-badge`, `.ctx-kbd`)** | `white-space: nowrap;` + 배지/단축키 `flex-shrink: 0; margin-left: auto;` | `선택 파일명 클립보드에 복사`, `Windows 탐색기에서 보기`, `ISO 마운트 해제`가 2줄로 개행됨 |
| **백업 설정 모달 라디오 카드 제목 (`.backup-mode-card-title`, `.backup-mode-badge`)** | `white-space: nowrap;` + 배지 `flex-shrink: 0;` | `ISO 무압축 파일 (.iso)`와 `권장` 배지가 서로 밀어내며 2줄로 깨짐 |
| **복사·이동 확인 모달 라디오 카드 제목 (`.transfer-conflict-head`)** | `white-space: nowrap;` | `덮어쓰기`, `건너뛰기`, `사본 유지` 라벨이 라디오 옆에서 줄바꿈됨 |
| **드라이브 트리거 & 팝오버 항목 라벨 (`.drive-trigger-label`, `.drive-opt-label`, `.drive-opt-space`, `.drive-iso-sub`)** | 부모에 `min-width: 0;`, 텍스트에 `overflow: hidden; text-overflow: ellipsis; white-space: nowrap;` | 긴 ISO 파일명이나 UNC 경로가 팝오버 폭(312px)을 넘겨 개행되거나 우측 `eject`/삭제 버튼을 화면 밖으로 밀어냄 |
| **드라이브 팝오버 하단 버튼 & 섹션 헤더 (`.drive-popover-action`, `.drive-popover-section-row`)** | `white-space: nowrap;` | `네트워크 경로 등록 및 관리...` 또는 `마운트된 ISO 가상 드라이브` 헤더가 2줄로 꺾임 |
| **패널 제목·배지·정렬 헤더 (`.pane-title`, `.pane-badge`, `table.file-table th`, `.sort-btn`)** | `white-space: nowrap;` + 배지 `flex-shrink: 0;` | `활성 원본`, `대상 폴더`, `수정한 날짜`가 2줄로 깨짐 |
| **파일 목록 행 이름·크기·날짜 (`.row-name-text`, `.row-mono`, `.hidden-badge`, `.iso-mounted-badge`)** | `.row-name-cell { min-width: 0; }`, 텍스트 `overflow: hidden; text-overflow: ellipsis; white-space: nowrap;`, 아이콘·배지 `flex-shrink: 0;` | 파일명이 2줄이 되어 행 높이(32px)가 망가지고 날짜가 잘림 |
| **브레드크럼 & 탭 라벨 (`.breadcrumb-list`, `.tab-label`)** | `white-space: nowrap;` (탭은 `max-width: 200px; text-overflow: ellipsis;`) | 깊은 경로에서 브레드크럼이 2줄로 늘어나 헤더 높이가 깨짐 |
| **다중 작업 대기열 & 하단 상태바 (`.progress-action`, `.progress-speed`, `.progress-count`, `.shutdown-toggle`, `.status-toast-text`, `.status-hints span`)** | `white-space: nowrap; flex-shrink: 0;` (`.progress-detail`, `.status-toast-text`는 `ellipsis`) | 속도(`124.5 MB/s`), `3 / 10개`, `모든 작업 완료 후 시스템 종료`가 2줄로 꺾임 |
| **상단/패널 아이콘 버튼 (`.icon-btn`, `.caption-btn`, `.drive-net-del`, `.job-close-btn`)** | `flex-shrink: 0;` + 고정 `width`/`height` | 브레드크럼이나 파일명이 길어질 때 정사각형 아이콘 버튼이 타원/직사각형으로 찌그러짐 |
| **모달 내부 2·3열 그리드 카드 부모 (`.backup-mode-grid`, `.transfer-conflict-grid`)** | `repeat(N, minmax(0, 1fr))` (절대 `1fr` 단독 사용 금지!) | 내부 긴 텍스트가 그리드 컬럼 최소 폭을 강제 확장하여 카드 간 너비가 불균등해짐 |

### 3.5 창 동작 (WinForms Frameless Interop)
- 기본 크기 `1340×860`, 최소 크기 `920×620`, 시작 시 `FormWindowState.Maximized`
- `WM_NCCALCSIZE` 처리로 시스템 타이틀바를 제거하되 크기 조절·스냅·최대화 경계 보정(`SM_CXSIZEFRAME`/`SM_CYSIZEFRAME`/`SM_CXPADDEDBORDER`) 유지
- Windows 11 둥근 모서리 적용 (`DWMWA_WINDOW_CORNER_PREFERENCE = DWMWCP_ROUND`)
- Per-Monitor DPI 인식 (`SetProcessDpiAwareness(2)` → 폴백 `SetProcessDPIAware()`)
- WebView2 기본 브라우저 컨텍스트 메뉴·DevTools·상태바·줌·브라우저 가속키 모두 비활성화

---

## 4. 상세 기능 명세

### 4.1 멀티 탭 워크스페이스 & 설정 영구 저장
- **설정 파일 위치**: `%APPDATA%\DualPaneFinder\settings.json` (UTF-8 without BOM)
- **저장 항목 (`AppSettings`)**:
  - `theme` (`"light"` | `"dark"`)
  - `leftPath`, `rightPath`
  - `leftHomePath`, `rightHomePath`
  - `activeTabIndex`, `tabs[]` (`{ leftPath, rightPath, activePane }`)
  - `networkPaths[]` (`{ alias, path }`)
  - `favoriteFolders[]` (`{ name, path }`)
  - `backupPaths[]` (최대 2개 문자열 경로)
  - `backupFolderMode` (`"iso"` 기본값 | `"folder"`)
- **탭 동작**:
  - 탭 라벨은 `<왼쪽 현재폴더명> ↔ <오른쪽 현재폴더명>` 형식 (`max-width: 200px` 말줄임)
  - 새 탭 열기(`+` 또는 `Ctrl+T`): 좌/우 홈 경로 기반 생성, 탭 닫기(`×` 또는 `Ctrl+W`, 마지막 1개 보호), 전환(`Ctrl+Tab` / `Ctrl+Shift+Tab`)
  - 각 탭의 좌/우 패널은 독립적인 방문 히스토리 스택(`history: []`, 최대 100개) 보유

### 4.2 드라이브 드롭다운 팝오버 (좌/우 패널 독립, 폭 `312px`)
드라이브 트리거 클릭 시 표시되며, 섹션 순서는 아래와 같이 고정합니다:
1. **로컬 및 외장 드라이브**: `DriveInfo.GetDrives()` 중 준비된 드라이브(볼륨명·드라이브 문자·남은 용량). 단, **현재 `mountedIsos`에 포함된 가상 드라이브 문자는 중복 방지를 위해 이 섹션에서 제외**.
2. **마운트된 ISO 가상 드라이브** *(마운트된 ISO가 1개 이상일 때만 표시)*:
   - 섹션 헤더: `마운트된 ISO 가상 드라이브` + 우측 카운트 숫자
   - 각 항목 행: 좌측 `album` 아이콘(Primary) + 2줄(`가상 드라이브 (F:)` / `파일명.iso` 말줄임), 우측 활성 체크 아이콘 + **인라인 `eject` 마운트 해제 버튼** (`24×24px`, Error 컬러, `stopPropagation`으로 이동 없이 즉시 해제)
3. **빠른 폴더 및 클라우드**: 바탕화면(`FOLDERID_Desktop`), 다운로드(`FOLDERID_Downloads`), 문서(`FOLDERID_Documents`), OneDrive
4. **즐겨찾기 폴더**: 카운트 배지 + 등록된 폴더 목록 + 항목별 `×` 해제 버튼
5. **등록된 네트워크 경로**: 등록된 별칭/UNC 경로 + 항목별 삭제 버튼 (`\\서버명` 또는 `\\IP`만 입력 시 Win32 `NetShareEnum(level=1)`로 공유 폴더 목록 열람)
6. **하단 액션**: `네트워크 경로 등록 및 관리...` (모달 오픈)

### 4.3 패널 탐색 · 방문 히스토리 뒤로 가기 · 실제 Windows 탐색기 아이콘
- **패널 헤더 1행 우측**: `[드라이브 드롭다운]` `[ISO 마운트 해제(eject)]` `[새 폴더(F7)]` `[새로고침(F5)]` `[상위 폴더(Backspace)]`
  - `eject` 버튼은 숨기지 않고 항상 표시하되, 마운트된 ISO 드라이브가 아닐 때는 `disabled` (불투명도 40%, 기본 테두리), 마운트된 ISO 드라이브에 있을 때만 활성화(Error 테두리·아이콘).
- **패널 헤더 2행**: `[홈(🏠)]` `[뒤로 가기(←, Alt+←)]` `[클릭형 브레드크럼 + 직접 입력(✎)]` `[파일 필터 검색창(170px)]`
  - 브레드크럼 루트 아이콘: UNC는 `lan`, 마운트된 ISO 드라이브는 `album`, 일반 드라이브는 `hard_drive`.
  - `loadDirectory()`로 경로가 바뀔 때마다 직전 경로를 `pane.history`에 push (뒤로 가기 실행 및 초기 로드 시에는 `skipHistory = true`).
- **Windows 실제 탐색기 아이콘 (`FileService.GetShellIconDataUrl`)**:
  - Win32 `SHGetFileInfoW` (`SHGFI_ICON | SHGFI_LARGEICON`)로 실제 OS 연결 프로그램·폴더 아이콘을 추출 → `Icon.ToBitmap()` → PNG Base64 Data URL 변환 후 반드시 `DestroyIcon(hIcon)`으로 GDI 핸들 해제.
  - **고성능 캐싱(`_iconCache`, 최대 2,000건)**:
    - 폴더: `"__FOLDER__"` 단일 키 (`SHGFI_USEFILEATTRIBUTES | FILE_ATTRIBUTE_DIRECTORY`)
    - 고유 아이콘 파일(`.exe`, `.ico`, `.lnk`, `.cur`, `.scr`, 로컬 경로): `"FILE:<경로>"` (실제 파일 내장 아이콘 조회)
    - 일반 확장자 파일(`.pdf`, `.hwp`, `.xlsx`, `.docx`, `.zip`, `.iso` 등): `"EXT:<확장자>"` (`SHGFI_USEFILEATTRIBUTES | FILE_ATTRIBUTE_NORMAL`, 디스크 I/O 없이 초고속 조회)
  - 프론트엔드에서는 `item.iconUrl`을 `20×20px` `<img>`로 렌더링하고, 숨김 파일은 `opacity: 0.5` 적용. `iconUrl`이 비어 있을 때만 내장 SVG로 폴백.
- **정렬·필터·선택·빈 폴더 삭제**: 폴더 상단 고정, 자연 숫자 정렬(`localeCompare` numeric), `Shift`/`Ctrl`/`Ctrl+A` 다중 선택, 빈 폴더(`isEmpty`) 감지 및 일괄 삭제.

### 4.4 복사·이동 확인 모달 및 다중 동시 전송
- **모달 (`#transfer-confirm-modal`, `max-width: 512px`)**: 복사↔이동 모드 전환 세그먼트(초록↔주황 즉시 전환), 원본→대상 경로 요약, 미리보기 목록, 동일 파일명 처리 3종 라디오 카드(`덮어쓰기` / `건너뛰기` / `사본 유지`), `Enter` 실행 / `Esc` 취소.
- **백엔드 (`FileService.TransferItems`)**: `1 MB` 버퍼 스트리밍 복사, 1.2초 슬라이딩 윈도우 실시간 속도, 150ms 진행률 이벤트, 동일 볼륨 즉시 이동, 자기 자신/하위 폴더 차단, 중단 시 미완성 파일 삭제.

### 4.5 마우스 드래그 앤 드롭 (내부 + 창 밖 외부 앱 내보내기) & 클립보드
- **창 내부 드래그**: 행을 `5px` 이상 끌면 2줄 고스트 카드 표시. 기본 **이동**(주황), `Ctrl` 누름 **복사**(초록). 폴더 행·브레드크럼·상위 폴더 버튼·패널 빈 영역 드롭 및 상/하단 38px 자동 스크롤, 드롭 시 충돌 검사.
- **창 밖 외부 앱 끌어 놓기 (하이브리드 핸드오프)**:
  - 드래그 활성 상태에서 마우스 커서가 창 경계를 벗어나면(`documentElement` `mouseleave` 또는 `clientX/Y` 뷰포트 이탈) 내부 고스트를 즉시 해제하고 호스트에 `startExternalDrag` 호출.
  - `MainForm.cs`는 `BeginInvoke`로 WebView2 재진입을 피해 WinForms STA UI 스레드에서 `ReleaseCapture()` → `DataObject.SetFileDropList(paths)` → `DoDragDrop(dataObj, Copy | Move | Link)` 실행.
  - 바탕화면·Windows 탐색기·메신저·브라우저·메일 등 모든 외부 앱으로 파일/폴더 복사·이동·첨부 지원. 완료 후 `effect`(`move`/`copy`/`link`/`none`)에 따른 상태 안내 및 양쪽 패널 자동 새로고침.
- **Windows 클립보드 연동**: `Ctrl+C`(`Clipboard.SetFileDropList`), `Ctrl+V`/`붙여넣기`(`Clipboard.GetFileDropList` + `Preferred DropEffect`).

### 4.6 삭제 확인 모달 (`#delete-confirm-modal`)
- Error 테두리 + `40×40px` 경고 배지 + 대상 미리보기 + 휴지통/영구 삭제 안내 + 로컬 휴지통 이동 체크박스(기본 체크, UNC 경로 비활성).

### 4.7 타임스탬프 백업 설정 및 실행 (초 단위 `_YYYYMMDD_HHmmss`, ISO 무압축 / 폴더째 복사 옵션)
- **백업 설정 모달 (`#backup-settings-modal`, `max-width: 528px`)**:
  - **백업 저장 위치 1, 2 (최대 2곳)**: 각 `비우기` + monospace 입력창 + `찾아보기`(`FolderBrowserDialog`)
  - **폴더 백업 방식 (2열 라디오 카드)**:
    1. **`ISO 무압축 파일 (.iso)`** *(기본 선택 · `권장` 배지)* — 단일 `.iso` 이미지로 고속 저장 (다수 파일 백업에 유리)
    2. **`폴더째 복사`** — 원본 하위 폴더·파일 구조를 그대로 복사
    - 우측 보조 안내: `개별 파일은 기존과 동일하게 복사`
  - **백업 규칙 안내 박스 (`접미어: _YYYYMMDD_HHmmss`)**: 라디오 선택에 따라 폴더 예시가 실시간 전환:
    - ISO 선택 시: `예) D:\Backup\계약서_스캔본_20261213_111735.iso`
    - 폴더 선택 시: `예) D:\Backup\계약서_스캔본_20261213_111735\...`
    - 파일 선택 시(공통): `예) D:\Backup\상위폴더\디자인_시안_최종_20261213_111735.fig`
- **순수 C# 스트리밍 ISO 작성기 (`src/IsoWriter.cs`)**:
  - **규격**: ISO 9660 Level 3 + Joliet UCS-2 Level 3 (`%/E`, UTF-16BE), 섹터 크기 `2048`바이트, 압축률 `0%`(무압축).
  - **구조**: System Area(LBA 0..15) → PVD(LBA 16) → SVD Joliet(LBA 17) → Terminator(LBA 18) → PVD/SVD Type-L & Type-M Path Tables(BFS 정렬) → PVD/SVD Directory Records(ECMA-119 섹터 경계 분할 금지 패딩 + 부호 없는 바이트 오름차순 정렬) → File Data Extents(`1 MB` 버퍼 순차 쓰기, 2048B 패딩).
  - **확장 지원**: 한글/유니코드 파일명(최대 103자, 초과 시 확장자 보존 중복 회피 축약), 8단계 초과 깊은 폴더, 빈 폴더·0바이트 파일, **4GB 초과 단일 파일 Multi-Extent(`0x80` 플래그, 청크 최대 `0xFFFFF800` 바이트)**, 최대 8TB 이미지(폴더 최대 65,535개).
  - **원자적 저장 & 다중 위치 최적화**: `.iso.tmp`로 기록 후 완료 시 `.iso`로 이동(취소/오류 시 임시 파일 삭제). 백업 위치가 2곳인 경우 1번째 위치에 `.iso`를 스트리밍 생성하고, 2번째 위치에는 원본을 다시 읽지 않고 **완성된 `.iso` 파일 1개만 순차 복사(`CopyFileAtomicallyWithProgress`)**.

### 4.8 Windows 네이티브 ISO 마운트 및 마운트 해제
- **백엔드 (`FileService.cs`)**:
  - `GetMountedIsos()`: 먼저 `DriveInfo.GetDrives()`에서 `DriveType.CDRom && IsReady`인 드라이브를 확인(없으면 0ms 즉시 반환). 미추적 CD-ROM이 있을 때만 숨김 PowerShell(`-NoProfile -NonInteractive -EncodedCommand`)로 `MSFT_DiskImage` + `Get-Volume`을 조회해 외부 마운트 ISO까지 자동 동기화.
  - `MountIso(isoPath)`: 환경변수 `FINDER_ISO_PATH`로 한글/특수문자 경로를 안전하게 전달해 `Mount-DiskImage -PassThru | Get-Volume`으로 할당된 가상 드라이브 문자를 반환(이미 마운트된 경우 `alreadyMounted = true`와 기존 드라이브 반환).
  - `UnmountIso(letterOrIsoPath)`: `Dismount-DiskImage`로 해제 후 추적 테이블에서 제거.
- **프론트엔드 UX**:
  - `.iso` 파일 우클릭 → **`ISO 마운트`** 실행 시: 현재 패널 경로를 방문 히스토리에 저장하고 **마운트한 해당 패널에서 즉시 가상 드라이브(`F:\`)를 열어 내용 표시** (이미 마운트된 ISO를 다시 선택해도 해당 드라이브로 즉시 이동).
  - 해제 경로 3곳(**드라이브 드롭박스 인라인 `eject` 버튼**, **패널 상단 `eject` 버튼**, **`.iso` 파일 우클릭 `ISO 마운트 해제`**) 중 어느 곳으로 해제하든, 해제된 가상 드라이브를 보고 있던 좌/우 패널은 **각 패널에 설정된 홈 위치(`leftHomePath`/`rightHomePath`)로 자동 복귀**하며 상태바에 복귀 경로를 안내.

### 4.9 우클릭 압축하기 (무압축 Store) 및 압축풀기
- **압축하기 (`FileService.CompressItems`)**: 현재 폴더에 `<현재폴더명>_YYYYMMDD_HHmm.zip` (`CompressionLevel.NoCompression`, UTF-8, 빈 폴더 보존, 중단 시 미완성 `.zip` 삭제).
- **압축풀기 (`FileService.ExtractArchive`)**: `.zip`, `.7z`, `.rar`, `.tar`, `.gz`, `.tgz` 우클릭 시에만 노출. `.zip`은 `ZipArchive` 스트리밍(Zip-Slip 방지 + CP949/UTF-8 한글 복원), 그 외 포맷은 Windows 내장 `tar.exe -xf` 사용.

### 4.10 우클릭 컨텍스트 메뉴 전체 명세 (모든 항목 `white-space: nowrap` 필수)

#### A. 파일 / 폴더 행 우클릭 메뉴 (순서 고정)
| 순서 | 아이콘 | 라벨 | 우측 표시 | 노출 조건 / 동작 |
|---|---|---|---|---|
| 1 | `folder_open` / `open_in_new` | 열기 | `Enter` | 폴더 진입 / 파일 기본 앱 실행 |
| 2 | `copy` | 오른쪽으로 복사 / 왼쪽으로 복사 | — | 복사·이동 확인 모달(복사 모드) |
| 3 | `move` | 오른쪽으로 이동 / 왼쪽으로 이동 | — | 복사·이동 확인 모달(이동 모드) |
| 4 | `folder_zip` (secondary) | 압축하기 | `무압축` | 선택 항목 무압축 `.zip` 생성 |
| 5 | `unarchive` (primary) | 압축풀기 | — | **압축 파일(`.zip/.7z/.rar/.tar/.gz/.tgz`)일 때만 표시** |
| 6 | `album` / `eject` | ISO 마운트 / ISO 마운트 해제 | `가상 드라이브` / `F:` / `ISO 전용` | `.iso` 미마운트: 활성(`가상 드라이브`), 마운트됨: danger(`F:`), 비-ISO: **비활성(`ISO 전용`)** |
| 7 | `backup` (primary / muted) | 타임스탬프 백업 | 미지정 시 `경로 미지정` | 백업 경로 미지정 시 비활성(`disabled`) |
| — | *(구분선)* | | | |
| 8 | `star` / `star_half` (secondary) | 즐겨찾기에 추가 / 제거 | — | **폴더일 때만 표시** |
| 9 | `home` (primary) | 홈 위치로 지정 / 현재 홈 위치 (지정됨) | — | **폴더일 때만 표시** |
| 10 | `edit` | 이름 바꾸기 | `F2` | 이름 바꾸기 모달 (파일은 확장자 앞만 선택) |
| 11 | `open_in_new` | Windows 탐색기에서 보기 | — | `explorer.exe /select,"경로"` |
| 12 | `copy` | 전체 경로 복사 | — | 클립보드 텍스트 복사 |
| 13 | `copy` | 선택 파일명 클립보드에 복사 | — | 선택된 파일명 줄바꿈(`\r\n`) 결합 복사 |
| — | *(구분선)* | | | |
| 14 | `delete` (danger) | 선택 삭제 | `Del` | 삭제 확인 모달 |

#### B. 파일 목록 빈 여백 우클릭 메뉴 (순서 고정)
1. `새 폴더 만들기` (`Ctrl+Shift+N`) · 2. `새 텍스트 문서` · 3. `붙여넣기` (`Ctrl+V`) · *(구분선)* · 4. `새로고침` (`F5`) · 5. `정렬 순서 전환` · 6. `숨김 파일 표시 전환` · *(구분선)* · 7. `현재 폴더를 홈으로 지정` · 8. `Windows 탐색기에서 보기` · 9. `현재 경로 복사`

### 4.11 다중 작업 대기열 & 완료 후 시스템 종료
- 작업 타입(`jobConfigs`): `copy`, `move`, `compress`, `extract`, `backup`, `delete`
- 완료된 작업 카드는 600ms 후 자동 정리. `모든 작업 완료 후 시스템 종료` 체크 시 모든 작업 완료 후 15초 카운트다운 + `shutdown.exe /s /t 15`, `종료 취소` 시 `shutdown.exe /a`.

---

## 5. WebView2 ↔ C# RPC 프로토콜 명세

- **요청 (JS → C#)**: `{ id: "req_1", action: "<액션명>", payload: { ... } }`
- **응답 (C# → JS)**: `{ type: "response", id: "req_1", ok: true|false, data: { ... }, error: "..." }`
- **서버 이벤트 (C# → JS)**: `{ type: "progress" | "windowState", data: { ... } }`

| 분류 | 액션명 | 주요 Payload | 반환/동작 |
|---|---|---|---|
| 창 제어 (UI 스레드) | `windowDrag`, `windowMinimize`, `windowToggleMaximize`, `windowClose` | 없음 | Win32 창 이동 및 상태 제어 |
| 클립보드/대화상자/외부드래그 (UI 스레드) | `copyText`, `setClipboardFiles`, `getClipboardFiles`, `browseFolder`, **`startExternalDrag`** | `text` / `paths` / `initialPath`, `description` | 클립보드 I/O, `FolderBrowserDialog`, **`DoDragDrop` 실행 후 `{ effect, count }` 반환** |
| 설정/상태 | `init`, `saveTheme`, `saveTabs`, `setHomePath`, `saveBackupPaths` | 각 설정 필드 (`paths`, `folderMode`) | 초기화 데이터(`drives`, `mountedIsos`, `backupFolderMode` 등) 로드 및 `settings.json` 저장 |
| 탐색/목록 | `getDrives`, `listDirectory` | `path`, `pane` | 드라이브·`mountedIsos`·빠른폴더·항목(`iconUrl` 포함) 조회 |
| ISO 마운트 | **`mountIso`**, **`unmountIso`** | `path` / `target`(문자 또는 경로) | Windows 마운트/해제 후 `{ mounted/removed, drives, mountedIsos }` 반환 |
| 즐겨찾기/네트워크 | `addNetworkPath`, `removeNetworkPath`, `addFavoriteFolder`, `removeFavoriteFolder` | `alias`/`name`, `path` | 목록 갱신 및 저장 |
| 파일 생성/실행 | `createFolder`, `createFile`, `renameItem`, `openItem`, `revealInExplorer` | `parentPath`, `name`, `path`, `newName` | 단건 파일 시스템 작업 |
| 비동기 작업 (취소 가능) | `checkConflicts`, `copyItems`, `moveItems`, `deleteItems`, `timestampBackup`, `compressItems`, `extractArchive`, `cancelJob` | `jobId`, `sources`, `targetPaths`, `folderMode`, `destinationDir` | `OperationResult` 반환 + `progress` 스트리밍 |
| 전원 | `scheduleShutdown`, `cancelShutdown` | `seconds` (5~300) | `shutdown.exe /s /t` 및 `/a` |

---

## 6. 키보드 단축키 전체 표

| 단축키 | 동작 |
|---|---|
| `Tab` | 왼쪽 ↔ 오른쪽 활성 패널 전환 |
| `Alt+←` | 활성 패널 방문 히스토리 **뒤로 가기** |
| `Backspace` | 활성 패널 상위 폴더로 이동 |
| `Ctrl+T` / `Ctrl+W` | 새 워크스페이스 탭 열기 / 현재 탭 닫기 |
| `Ctrl+Tab` / `Ctrl+Shift+Tab` | 다음 / 이전 탭 전환 |
| `F2` | 선택한 항목 이름 바꾸기 |
| `F5` | 양쪽 패널 새로고침 (드라이브·마운트 ISO 목록 포함) |
| `F7` / `Ctrl+Shift+N` | 활성 패널에 새 폴더 만들기 |
| `Delete` | 선택 항목 삭제 확인 모달 열기 |
| `Ctrl+C` / `Ctrl+V` | Windows 클립보드 파일 복사 / 붙여넣기 |
| `Ctrl+A` | 활성 패널 표시 항목 전체 선택 |
| `Enter` | 항목 열기 / 확인 모달 실행 |
| `Esc` | 열린 메뉴·팝오버·모달 닫기 / 드래그 취소 / 선택 해제 |

---

## 7. 빌드 방법 및 검증 체크리스트

### 7.1 빌드 실행
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```
- 컴파일 소스 5개: `Models.cs`, `IsoWriter.cs`, `FileService.cs`, `MainForm.cs`, `Program.cs`
- 출력물: `dist\DualPaneFinder.exe` (단일 실행 파일, 전자서명 없음)

### 7.2 자동 스모크 테스트 (`--smoke-test`)
```powershell
Start-Process -FilePath .\dist\DualPaneFinder.exe -ArgumentList '--smoke-test' -Wait -PassThru
```
- 확인 항목: 임베디드 `index.html` 및 WebView2 타입 로드, 드라이브·빠른 폴더 4종 감지, 임시 폴더 생성·목록(`isEmpty` 포함)·복사·이름변경·이동·충돌검사·삭제 통과 (`ExitCode = 0`).

### 7.3 UI 정밀 시각 & 기능 검증 체크리스트 (폐쇄망 검수 필수)
- [ ] **개행(줄바꿈) 무결성**: 상단 버튼, 드라이브 팝오버(312px), 우클릭 메뉴(`선택 파일명 클립보드에 복사`, `ISO 마운트 해제`), 백업 설정 모달의 `ISO 무압축 파일 (.iso) + 권장` 카드 제목, 복사·이동 모달 3열 카드 제목 어디에도 의도치 않은 줄바꿈이 없음
- [ ] **버튼 위치 및 크기**: 패널 1행 우측(`[드라이브][eject][새폴더][새로고침][↑]`), 패널 2행 좌측(`[홈][뒤로가기][브레드크럼][검색창]`), 모든 정사각 버튼이 `32×32px` 유지
- [ ] **Windows 실제 아이콘**: 파일 목록의 폴더·`.pdf`/`.xlsx`/`.hwp`/`.exe`/`.iso`가 PC의 Windows 탐색기와 동일한 20×20 아이콘으로 표시되고, 숨김 항목은 50% 반투명
- [ ] **타임스탬프 ISO 백업**: 폴더 백업 시 `<폴더명>_YYYYMMDD_HHmmss.iso` 생성, 2곳 설정 시 2번째 위치로 고속 복사, Windows에서 마운트 시 한글/깊은 폴더/빈 폴더/대량 파일 모두 정상 열람
- [ ] **ISO 마운트/해제**: `.iso` 우클릭 `ISO 마운트` → 마운트한 패널에서 즉시 열림 + `뒤로 가기`로 원래 폴더 복귀 가능 + 드롭박스 인라인 `eject`/패널 상단 `eject`/우클릭 해제 시 각 패널 홈 위치로 자동 복귀
- [ ] **외부 드래그**: 파일/폴더를 DualPaneFinder 창 밖(바탕화면·Windows 탐색기 등)으로 끌어 놓으면 복사/이동이 동작하고 양쪽 패널 자동 새로고침
- [ ] **오프라인 완전성**: 네트워크 차단 상태에서 라이트/다크 테마·아이콘·폰트 깨짐 없이 정상 동작
