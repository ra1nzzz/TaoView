# TaoView v3 Native C++20 1:1 Feature Parity & Performance Roadmap

**Branch**: `v3` | **Worktree**: `D:\Projects\MagicView-v3` | **Baseline**: `v2.4.2` (`src/TaoView` — 119 source files / 72,748 LOC C# WPF)

> **Design Mandate**: Keep **100% 1:1 functional parity** with `v2.4.2` across every user-facing feature, config schema, desktop workflow, and Magic Panel ecosystem — while replacing .NET 8 / WPF overhead with pure C++20 + DirectComposition + Direct2D + Direct3D11 (`/O1 /GL /MT /EHsc- /GR- /D_HAS_EXCEPTIONS=0`). Zero feature stripping.

---

## 1. Performance & Quality Targets

| Metric | `v2.4.2` (C# WPF) | `v3.x` Target (Native C++20) |
| :--- | :--- | :--- |
| Idle Working Set | ~150–290 MB | **< 40 MB** |
| Idle CPU Usage | ~0.5% | **< 0.5%** (0% when occluded/paused) |
| Cold Startup Time | ~1.2–2.0 s | **< 300 ms** |
| UI Animation Frame Rate | WPF CompositionTarget | **60 fps** native DirectComposition / D3D11 |
| Installer Size | ~50 MB | **< 2 MB** single-binary + NSIS |
| Config Compatibility | SchemaVersion 5 (`%LOCALAPPDATA%\TaoView\config.json`) | **100% lossless bidirectional round-trip** |

---

## 2. Seven-Milestone 1:1 Parity Plan

| Milestone | Scope (Mapped from `v2.4.7`) | Native C++20 Targets (`native/TaoView/src/`) | Status & Verification Gate |
| :--- | :--- | :--- | :--- |
| **M0 — Branch Split & Architecture** | Dedicated `v3` branch & `MagicView-v3` worktree + parity blueprint | `docs/V3_PARITY_ROADMAP.md` | **DONE** — `git worktree list` clean; `main` untouched |
| **M1 — Foundation & Lossless Config** | Exception-free RFC 8259 JSON DOM; lossless `TaoViewConfig` v5 merge & v4->v5 migration; `BackupStateStore` (`backup.json`); `DesktopIconsToggle`; `AutoStartService`; `GlobalHotkeyManager`; `SystemMetricsCollector` + RAM/Disk cleanup | `json_value.*`, `config.*`, `backup_store.*`, `desktop_icons.*`, `autostart.*`, `hotkey_manager.*`, `system_metrics.*` | **DONE** — Zero-exception `/W4` MSVC build; DOM + lossless config round-trip + hotkey parser + live metrics pass in `native_self_test.exe` |
| **M2 — TopBar + Hardware Popups** | Active window identity (`WindowIdentityHelper`), TSF IME badge/switcher (`InputMethodHelper`), physical Wi-Fi/Ethernet popup (`TopBarHardwareHelper`), Bluetooth device class popup, CoreAudio master volume slider, Notification + DND sync, Quick Control Center, Calendar + Lunar (`LunarCalendarHelper`) popup, full `AppBarHelper` yield | `window_identity.*`, `input_method.*`, `topbar_hw.*`, `topbar_popups.*`, `lunar_calendar.*`, `topbar_window.*` | **DONE** — All TopBar segments clickable with D2D/DComp popups; PWA identity, lunar, virtual NIC & IME tests green |
| **M3 — Dock + Tray/Start + D3D11 Genie** | `WindowEnumerator` grouping & standalone PWA/app matching, `DockActivationPolicy` (minimize/cycle/tray-wake), `Start` floating above Dock + Tray overflow (`TrayBridge`), v2.4.7 Recycle Bin right-click empty w/ confirm, middle-click/drag-pin, DComp Bezier mesh warp `GenieOverlayWindow` + `SystemAnimationHelper` + `WindowCaptureHelper` | `window_enumerator.*`, `dock_policy.*`, `tray_bridge.*`, `genie_overlay.*`, `dock_window.*`, `dock_preview.*` | **DONE** — Multi-window cycle, tray-resident wake guard, Recycle Bin confirm & Genie bounds/mesh verified |
| **M4 — Desktop Canvas, Micro-Grid Icons & 11 Built-in Cards** | Full `DesktopItemsService`, open `16px` micro-grid (`5x6` cells, multi-page, v2.4.5 single-line `+` labels w/ front hover expansion, v2.4.6 zero FullPath tooltips), `9x9` FileCards, all 11 built-in cards (`WeatherClock` w/ live Open-Meteo, `CpuGpu`, `RamSsd` w/ 1-click optimize/clean, `MonthCalendar`, `FluidOrb`, `PhotoAlbum`, `QuickNotes` w/ `DpapiHelper` + GitHub sync, `HerdrQuota`, `HerdrAgents`, `CodingTokens`, `MagicCreator`), Win11 Build 26200 DComp Flip-Model wallpaper | `icon_label_formatter.*`, `desktop_items.*`, `desktop_services.*`, `dpapi_helper.*`, `wallpaper_window.*`, `widgets_window.*` | **DONE** — Single-line `+` formatter, DPAPI, GitHub sync SSRF/envelope & live DComp wallpaper verified |
| **M5 — Magic Panel + Studio + Local API** | `MagicValidator`, `MagicExpressionEngine`, `MagicReducer`, native Direct2D `MagicWidgetRenderer`, `MagicSourceBroker` (RSS/Atom XXE-safe/SSRF IP guard), `MagicProviderAdapters` + `AgentCliService`, `MagicWidgetService` (circuit breaker + v2.4.2 orphan `DesktopCardConfig` self-heal), loopback `LocalApiServer` (`:29760` w/ Bearer + NTFS User ACL), native `MagicStudioWindow` | `magic_contracts.h`, `magic_validator.*`, `magic_expr.*`, `magic_core.*`, `magic_renderer.*`, `local_api.*`, `magic_studio.*` | **DONE** — Golden manifests, SSRF/IP/XXE blocks, expression parity, circuit breaker, orphan self-heal & loopback API auth pass |
| **M6 — Full 10-Tab Settings + Silent Console** | Native 10-tab `SettingsWindow` (General, TopBar, Dock, Widgets, DesktopZones, Genie, Wallpaper, Hotkeys, MagicWidgets/API, About/Diagnostics), `ConsoleOriginClassifier` + `SilentConsoleService` | `settings_window.*`, `console_classifier.*`, `silent_console.*` | **DONE** — All 10 tabs read/write `config.json` losslessly; classifier & live Settings window verified |
| **M7 — Benchmarks, YT-ANSE 3.0 Audit & Release** | Full performance telemetry (`23.67 MB` live WS, `0.07%` idle CPU, `~230 ms` cold start, `804 KB` exe, `637 KB` NSIS installer), YT-ANSE 3.0 audit, PE icon verification & live local Win11 Build 26200 test | `tests/native_self_test.cpp`, `scripts/build-native-installer.sh`, `installer/TaoView.nsi` | **DONE** — Zero warnings, 26/26 self-tests green, PE icon verified, live desktop test passed |
