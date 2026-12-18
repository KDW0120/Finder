---
name: "DualPane Warm Forest"
description: "A calm, high-legibility Windows dual-pane file utility design system using a Warm Forest palette, Soft Technical corners, and tabular precision."
---

## Overview

DualPane Warm Forest is a desktop utility design system built for Windows power users, creators, and office organizers who manage files across local drives, backups, and network shares. The visual personality is calm, focused, and trustworthy—avoiding both dark hacker-terminal clichés and sterile gray system clones.

The aesthetic blends **Minimalism** with **Soft Technical** precision: warm off-white surfaces reduce eye fatigue during long file-sorting sessions, while a deep forest green primary and warm amber secondary clearly distinguish active source panes, transfer directions, and destructive actions.

## Colors

The palette pairs a grounded **Forest Green** primary (`#00652C` in light mode) for primary transfer actions and active pane focus with a **Warm Amber** secondary (`#904D00`) for move/warning cues, set against warm neutral paper-tinted surfaces (`#F9FAF7`).

- **Primary:** Indicates the active source pane, primary copy actions, and selected row focus.
- **Secondary:** Highlights move operations and drive/storage indicators.
- **Error:** Reserved strictly for destructive delete actions and confirmation states.
- **Surface tiers:** `surface-container-lowest` (`#FFFFFF`) hosts the file table rows inside `surface-container-low` (`#F3F4F1`) panes over the `surface` (`#F9FAF7`) application canvas.

```yaml
colors:
  light:
    primary: "#00652C"
    on-primary: "#FFFFFF"
    primary-container: "#15803D"
    on-primary-container: "#D3FFD5"
    secondary: "#904D00"
    on-secondary: "#FFFFFF"
    secondary-container: "#FE932C"
    on-secondary-container: "#663500"
    tertiary: "#97344A"
    on-tertiary: "#FFFFFF"
    tertiary-container: "#B64C62"
    on-tertiary-container: "#FFF1F1"
    error: "#BA1A1A"
    on-error: "#FFFFFF"
    error-container: "#FFDAD6"
    on-error-container: "#93000A"
    background: "#F9FAF7"
    on-background: "#191C1B"
    surface: "#F9FAF7"
    surface-dim: "#D9DAD8"
    surface-bright: "#F9FAF7"
    surface-container-lowest: "#FFFFFF"
    surface-container-low: "#F3F4F1"
    surface-container: "#EDEEEB"
    surface-container-high: "#E7E8E6"
    surface-container-highest: "#E2E3E0"
    on-surface: "#191C1B"
    surface-variant: "#DAE6D7"
    on-surface-variant: "#3F493F"
    outline: "#6F7A6E"
    outline-variant: "#BECABC"
    inverse-surface: "#2E312F"
    inverse-on-surface: "#F0F1EE"
    inverse-primary: "#79DB8D"
  dark:
    primary: "#79DB8D"
    on-primary: "#003916"
    primary-container: "#15803D"
    on-primary-container: "#D3FFD5"
    secondary: "#FFB77D"
    on-secondary: "#4D2600"
    secondary-container: "#D97707"
    on-secondary-container: "#3C1C00"
    tertiary: "#FFB2BD"
    on-tertiary: "#630A25"
    tertiary-container: "#B64C62"
    on-tertiary-container: "#FFF1F1"
    error: "#FFB4AB"
    on-error: "#690005"
    error-container: "#93000A"
    on-error-container: "#FFDAD6"
    background: "#111413"
    on-background: "#E2E3E0"
    surface: "#111413"
    surface-dim: "#111413"
    surface-bright: "#373A38"
    surface-container-lowest: "#0C0F0D"
    surface-container-low: "#191C1B"
    surface-container: "#1D201F"
    surface-container-high: "#282B29"
    surface-container-highest: "#333534"
    on-surface: "#E2E3E0"
    surface-variant: "#253828"
    on-surface-variant: "#BECABC"
    outline: "#889487"
    outline-variant: "#3F493F"
    inverse-surface: "#E2E3E0"
    inverse-on-surface: "#2E312F"
    inverse-primary: "#006D30"
```

## Typography

Typography pairs **Atkinson Hyperlegible** for pane headers and window titles with **Cabin** for file names, breadcrumbs, and action labels, and **Source Code Pro** for file sizes, paths, and keyboard shortcut badges. All numeric file sizes and timestamps use `tabular-nums` so columns align cleanly across both panes.

```yaml
typography:
  display-lg:
    fontFamily: "Atkinson Hyperlegible"
    fontSize: 36px
    fontWeight: 700
    lineHeight: 42px
    letterSpacing: -0.5px
  display-lg-mobile:
    fontFamily: "Atkinson Hyperlegible"
    fontSize: 28px
    fontWeight: 700
    lineHeight: 34px
    letterSpacing: -0.25px
  headline-lg:
    fontFamily: "Atkinson Hyperlegible"
    fontSize: 24px
    fontWeight: 700
    lineHeight: 30px
    letterSpacing: -0.25px
  headline-md:
    fontFamily: "Atkinson Hyperlegible"
    fontSize: 20px
    fontWeight: 700
    lineHeight: 26px
    letterSpacing: 0px
  title-lg:
    fontFamily: "Atkinson Hyperlegible"
    fontSize: 16px
    fontWeight: 700
    lineHeight: 22px
    letterSpacing: 0px
  title-md:
    fontFamily: "Cabin"
    fontSize: 15px
    fontWeight: 600
    lineHeight: 20px
    letterSpacing: 0px
  body-lg:
    fontFamily: "Cabin"
    fontSize: 15px
    fontWeight: 400
    lineHeight: 22px
    letterSpacing: 0px
  body-md:
    fontFamily: "Cabin"
    fontSize: 14px
    fontWeight: 400
    lineHeight: 20px
    letterSpacing: 0px
  body-sm:
    fontFamily: "Cabin"
    fontSize: 12px
    fontWeight: 400
    lineHeight: 16px
    letterSpacing: 0.1px
  label-lg:
    fontFamily: "Cabin"
    fontSize: 14px
    fontWeight: 600
    lineHeight: 18px
    letterSpacing: 0.1px
  label-md:
    fontFamily: "Cabin"
    fontSize: 13px
    fontWeight: 600
    lineHeight: 16px
    letterSpacing: 0.1px
  label-sm:
    fontFamily: "Cabin"
    fontSize: 11px
    fontWeight: 600
    lineHeight: 14px
    letterSpacing: 0.2px
  mono-sm:
    fontFamily: "Source Code Pro"
    fontSize: 12px
    fontWeight: 500
    lineHeight: 16px
    letterSpacing: 0px
```

## Layout & Spacing

The application uses a **Fluid Desktop Grid** (`100%` viewport width, minimum `1280px` target) built on a `4px` base step. The top command bar spans full width above two equal `50% / 50%` split panes (`grid-cols-2`), with generous `16px` outer gutters and `32px` compact row heights inside each file list. No folder tree sidebar is used; navigation happens strictly through each pane's drive selector, home/back/up-level buttons, and clickable breadcrumb bar.

```yaml
spacing:
  gutter-xs: 4px
  gutter-sm: 8px
  gutter-md: 12px
  gutter-lg: 16px
  gutter-xl: 24px
  section: 32px
  page-margin: 16px
```

## Elevation & Depth

Hierarchy relies on **tonal surface steps** and **crisp 1px low-contrast outlines** (`outline-variant`) rather than heavy drop shadows. The active source pane is distinguished by a subtle primary-tinted border and elevated `surface-container-lowest` (`#FFFFFF`) list background, while the inactive target pane sits calmly on `surface-container-low` (`#F3F4F1`) so users always know which side is the source and which is the destination.

## Shapes

The **Soft Technical** shape language uses `6px` (`DEFAULT`) corners for action buttons, inputs, and file rows, `10px` (`md`) corners for the two main file panes and modal dialogs, and `4px` (`sm`) for keyboard shortcut badges and checkboxes.

```yaml
rounded:
  sm: 4px
  DEFAULT: 6px
  md: 10px
  lg: 14px
  full: 9999px
```

## Motion & Micro-interaction

Motion is crisp and immediate, matching desktop utility expectations. Row hover highlights and button state transitions complete within `100ms`, while toast notifications and inline delete confirmations enter smoothly over `180ms` without layout shifts. Honors `prefers-reduced-motion`.

```yaml
motion:
  state-change:
    duration: 100ms
    delay: 0ms
    timingFunction: ease-out
  surface-enter:
    duration: 180ms
    delay: 0ms
    timingFunction: cubic-bezier(0.2, 0, 0, 1)
  surface-exit:
    duration: 140ms
    delay: 0ms
    timingFunction: cubic-bezier(0.3, 0, 1, 1)
```

## Voice & Content Strategy

- **Tone:** Direct, clear, and reassuring in Korean. Avoids technical jargon where plain Korean works ("복사", "이동", "삭제", "상위 폴더").
- **Action Labels:** Always name the direction and item count when items are selected (e.g., `오른쪽으로 복사 (3)`, `왼쪽으로 이동 (2)`, `선택 항목 삭제`).
- **Safety & Confirmation:** Destructive deletions always ask for a brief, clear confirmation naming the count and target pane before removing items.
- **Formatting:** File sizes use standard units (`KB`, `MB`, `GB`) with one decimal place (`14.2 MB`) and `YYYY-MM-DD HH:mm` timestamps in `tabular-nums`.

## Components

Component implementations live as individual HTML sticker sheet files in
`components/`. Each file contains the canonical, styled HTML components with
`<!-- COMPONENT: name -->` comment markers. Read each file before use.

- **Badge** → `@components/badge.html` — `badge-numeric`, `badge-dot`
- **Breadcrumb** → `@components/breadcrumb.html` — `breadcrumb-standard`, `breadcrumb-with-icon`
- **Button** → `@components/button.html` — `button-primary`, `button-icon`, `button-with-icon`
- **Table** → `@components/table.html` — `table-standard`, `table-interactive`, `table-selectable`

## Screens

- `screens/dual-file-explorer.html` — 메인 듀얼 파일 탐색기 (상단 타이틀바 Wi-Fi 상태 버튼 포함)
- `screens/drive-dropdown.html` — 드라이브 및 네트워크 경로 드롭다운
- `screens/delete-confirm.html` — 선택 삭제 확인 모달
- `screens/folder-context-menu.html` — 폴더 우클릭 컨텍스트 메뉴
- `screens/empty-area-context-menu.html` — 파일 목록 여백 우클릭 메뉴
- `screens/copy-move-confirm.html` — 복사·이동 확인 모달
- `screens/backup-settings.html` — 타임스탬프 백업 설정 모달
- `screens/wifi-connect.html` — Wi-Fi 연결 및 로컬 장비·NAS 망 관리 모달 (유선/무선 동시 상태, IP 대역 충돌 경고, 게이트웨이 바로 열기)
