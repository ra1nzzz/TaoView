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

| Milestone | Scope (Mapped from `v2.4.2`) | Native C++20 Targets (`native/TaoView/src/`) | Verification Gate |
| :--- | :--- | :--- | :--- |
| **M0 — Branch Split & Architecture** | Dedicated `v3` branch & `MagicView-v3` worktree + parity blueprint | `docs/V3_PARITY_ROADMAP.md` | `git worktree list` clean; `main` untouched |
| **M1 — Foundation & Lossless Config** | Exception-free RFC 8259 JSON DOM; lossless `TaoViewConfig` v5 merge & v4->v5 migration; `BackupStateStore` (`backup.json`); `DesktopIconsToggle`; `AutoStartService`; `GlobalHotkeyManager`; `SystemMetricsCollector` + RAM/Disk cleanup | `json_value.*`, `config.*`, `backup_store.*`, `desktop_icons.*`, `autostart.*`, `hotkey_manager.*`, `system_metrics.*` | Zero-exception `/W4` MSVC build; DOM + lossless config round-trip + hotkey parser + live metrics pass in `native_self_test.exe` |
| **M2 — TopBar + Hardware Popups** | Active window identity (`WindowIdentityHelper`), TSF IME badge/switcher (`InputMethodHelper`), physical Wi-Fi/Ethernet popup (`TopBarHardwareHelper`), Bluetooth device class popup, CoreAudio master volume slider, UIA Notification + DND sync, Quick Control Center (`TopBarStatusService`), Calendar + Lunar (`LunarCalendarHelper`) popup, full `AppBarHelper` yield | `window_identity.*`, `input_method.*`, `topbar_hw.*`, `topbar_popups.*`, `lunar_calendar.*`, `topbar_window.*` | All TopBar segments clickable with D2D/DComp popups matching `TopBarWindow.xaml` |
| **M3 — Dock + Tray/Start + D3D11 Genie** | `WindowEnumerator` grouping & standalone PWA/app matching (`WindowIdentityHelper`), `DockActivationPolicy` (minimize/cycle/tray-wake), `Start` floating above Dock + Tray overflow (`TrayBridge`), `Shell_NotifyIconW` owner/middle-click/drag-pin, D3D11 mesh warp `GenieOverlayWindow` + `SystemAnimationHelper` + `WindowCaptureHelper` | `window_enumerator.*`, `dock_policy.*`, `tray_bridge.*`, `genie_overlay.*`, `dock_window.*`, `dock_preview.*` | Single/multi-window cycle, tray-resident app wake, DWM preview, and 60fps D3D11 Genie warp verified |
| **M4 — Desktop Canvas, Micro-Grid Icons & 11 Built-in Cards** | Full `DesktopItemsService` shell enumeration, right-click rename/delete/uninstall/sort, open `16px` micro-grid (`5x6` cells, multi-page sliding pill, desktop search `Ctrl+F`), `9x9` FileCards + `19x19` expanded search/rename/drag-drop popover, all 11 built-in cards (`WeatherClock` w/ live Open-Meteo `WeatherService`, `CpuGpu`, `RamSsd` w/ 1-click optimize/clean, `MonthCalendar`, `FluidOrb`, `PhotoAlbum`, `QuickNotes` w/ AI chat + `GitHubNotesSyncService` + `DpapiHelper` + versioning/preview, `HerdrQuota`, `HerdrAgents` + `AgentFlowOverlay` + `AgentSpriteControl`, `CodingTokens`, `MagicCreator`) | `desktop_items.*`, `desktop_layer.*`, `weather_service.*`, `notes_service.*`, `github_sync.*`, `dpapi_helper.*`, `herdr_service.*`, `coding_tokens.*`, `agent_stage.*`, `widgets_window.*` | Lossless `DesktopZones` icon positions, FileCard drag/drop & QuickNotes DPAPI + GitHub sync verified |
| **M5 — Magic Panel + Studio + Local API** | `MagicValidator`, `MagicExpressionEngine`, `MagicReducer`, native Direct2D `MagicWidgetRenderer` / `MagicCardHost` / `MagicTopBarHost` / `MagicFeedControl` / `MagicSparkline` / GIF decoder, `MagicSourceBroker` (RSS/Atom/JSON/SSRF/IP/redirect guards), `MagicLanBroker`, `MagicLoopbackBroker`, `LocalAppDiscoveryService`, `AgentCliService` + `MagicJobProcessRunner`, `LocalApiService` (WinHTTP server / HTTP loopback on `:29760` w/ Bearer ACL), native `MagicStudioWindow` | `magic_contracts.h`, `magic_validator.*`, `magic_expr.*`, `magic_reducer.*`, `magic_store.*`, `magic_broker.*`, `magic_cli.*`, `magic_service.*`, `magic_renderer.*`, `local_api.*`, `magic_studio.*` | Golden manifests, SSRF/IP/XXE blocks, expression parity, CLI mock & loopback API auth pass self-tests |
| **M6 — Full 10-Tab Settings + Silent Console** | Native D2D/DComp 10-tab `SettingsWindow` (General, TopBar, Dock, Widgets, MagicWidgets, DesktopZones, Genie, Wallpaper, Hotkeys, About/Updater/Diagnostics), `ConsoleOriginClassifier` + `SilentConsoleService` | `settings_window.*`, `console_classifier.*`, `silent_console.*` | Every setting reads/writes `config.json` 1:1 with `v2.4.2` |
| **M7 — Benchmarks, YT-ANSE 3.0 Audit & Release** | Full performance telemetry (<40MB WS, <0.5% CPU, <300ms cold start), YT-ANSE 3.0 3-dimensional security/quality/UX review, NSIS packaging & deployment | `tests/native_self_test.cpp`, `scripts/build-native-installer.sh`, `installer/TaoView.nsi` | Zero P0/P1 findings; 100% parity & perf gates green |
