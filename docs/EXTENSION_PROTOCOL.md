# TaoView Shell Protocol (TSP v1) — 扩展与宿主统一交互规范

本文档固化 **TaoView 桌面生态的扩展总交互架构**，面向四类扩展形态提供统一的 5 条正交交互通道与严格安全边界，保证所有扩展**零 DLL 注入、进程隔离、按需下载、无感回退**。

---

## 一、四类扩展形态分层

| 形态 | 代表示例 | 运行模型 | 与 TaoView 的交互深度 |
| :--- | :--- | :--- | :--- |
| **1. 静态资产扩展** | `tao-obsidian` / `gemini-glass` 图标包、主题/音效包 | 无进程 | 宿主无锁读取资源文件 + 配置/修订号热刷新 |
| **2. 第三方原生工具** | `Ray-lea/Argus`（AGPL-3.0）等外部开源工具 | 独立进程（不改上游源码） | 能力槽路由 + `activationMode` 窗口代理 + `argsTemplates` 参数模板 + 原生回退 |
| **3. 自研原生套件** | 未来自研 **Rust 文件管理器** / 任务管理器 / 剪贴板 | 独立进程（遵循 TSP v1） | 环境变量冷启动注入 + **Windows Named Pipe JSON-RPC 2.0** 双向联动 |
| **4. 轻量内容/动作提供者** | Magic Widgets、未来桌面搜索源 / 右键菜单动作 | 声明式渲染或按需短调用 | 向 TopBar、桌面卡片、桌面搜索注入状态或结果 |

---

## 二、5 条正交交互通道

### 通道 1：能力槽与意图路由（Host → Extension）
TaoView 业务层不硬编码具体可执行文件，仅派发抽象能力与动作意图（`ExtensionCapabilities` + `ExtensionActions`）：
- **标准能力槽**：`icon-pack`、`task-manager`、`file-manager`
- **标准动作**：`open`、`reveal`、`trash`
- **`activationMode`**（仅 `native-tool`）：
  - `launch`：每次直接启动新进程
  - `focus-or-launch`（默认）：无参数 `open` 时优先查找同可执行文件/进程名窗口并前置还原，未运行再启动
  - `toggle`：无参数 `open` 时若目标窗口已处于前台则最小化（触发 Genie 动画），否则前置或启动（`argus-taskmgr` 默认）
  - `ipc-command`：若扩展已连入 TSP v1 命名管道，则直接下发 `event.intent` 通知，未连接时回退进程启动
- **`argsTemplates`**：按动作声明参数数组（禁止 shell 字符串拼接，强制使用 `ArgumentList`）：
  - 支持占位符：`{path}`、`{dir}`、`{file}`、`{action}`
  - **特殊动作保护**：对于 `reveal` / `trash` 等专用动作，仅当扩展在 `argsTemplates` 显式声明该动作或处于 `ipc-command` 在线状态时才由扩展接管，否则自动交还 Windows 原生工具（`explorer.exe` / `taskmgr.exe`）处理。

### 通道 2：视觉与运行环境上下文广播（Host → Extension）
1. **冷启动注入（环境变量）**：宿主拉起扩展时通过 `ProcessStartInfo.Environment` 注入：
   - `TAOVIEW_PROTOCOL_VERSION=1`
   - `TAOVIEW_PIPE=TaoView.ShellBridge.<pid>`
   - `TAOVIEW_TOKEN=<64-char hex session token>`
   - `TAOVIEW_EXTENSION_ID=<id>`
   - `TAOVIEW_THEME=MagicTheme|LiquidGlass`
   - `TAOVIEW_ACCENT=#3D7FFF`
   - `TAOVIEW_GLASS_OPACITY=0.68`
   - `TAOVIEW_ICON_STYLE=LiquidGlass|DarkObsidian|NativeBare`
   - `TAOVIEW_REDUCE_MOTION=0|1`
   - `TAOVIEW_APP_VERSION=2.4.16`
   *(注：若目标程序触发 UAC 提权错误 `Win32Exception 740`，宿主自动回退 `UseShellExecute = true` 启动。)*
2. **运行时推送**：主题、流光色板、玻璃透明度、图标风格、Reduce Motion 或全屏状态变化时，宿主向已认证管道客户端推送 `event.contextChanged`。

### 通道 3：壳层反向协作 API（Extension → Host）
- 传输协议：**Windows Named Pipe (`\\.\pipe\TaoView.ShellBridge.<pid>`) + 单行 UTF-8 JSON-RPC 2.0**（单行上限 64 KB，内核级 `PipeOptions.CurrentUserOnly` SID 隔离 + 常量时间 Token 校验，空闲 **0.00% CPU**）。
- 标准方法：
  - `handshake`：`{ extensionId, token, protocolVersion }` → 返回 `{ protocolVersion: 1, context, grantedPermissions }`
  - `shell.getContext` → 获取最新 `ShellContextSnapshot`
  - `shell.notifyDesktopRefresh`（需 `desktop.refresh` 权限）→ 触发桌面文件微栅格即时刷新
  - `shell.dock.bounce`（需 `shell.dock.badge` 权限）→ 触发该扩展 Dock 槽位 2 跳提醒弹跳
  - `shell.topbar.setStatus`（需 `shell.topbar.status` 权限）→ 向 TopBar 推送状态胶囊（`text` ≤ 48 字、`progress` 0–100 可选、`severity`: `info|warn|error`、`ttlMs` 1000–30000）

### 通道 4：窗口空间与外观统一（Host Proxy）
- **Window Proxy**：即使第三方工具（如 `Ray-lea/Argus`）完全不知道 TSP v1，也可通过 `activationMode: "toggle"` 享受单实例前置/再点收起与 Genie 动画。
- **统一图标质感**：`native-tool` 可在 `extension.json` 中声明相对 `iconPath`（例如 `"assets/icon.png"`），`IconPackService` 会自动将其送入 `IconCompositor`，随全局 `LiquidGlass` / `DarkObsidian` / `NativeBare` 风格统一底座。

### 通道 5：安全边界与无锁生命周期
- **最小权限原则**：所有反向写/状态接口必须在 `extension.json` 的 `permissions` 数组中显式声明并经用户安装启用，未授权调用返回 JSON-RPC `-32003`。
- **优雅退出与无锁热更新**：停用、卸载或升级 `native-tool` 前，宿主优先向在线实例发送 `event.lifecycle.shutdown`（等待最多 1.2s 释放 `.exe` 文件锁），再执行原子目录替换。
- **零 DLL 注入**：TaoView 永不向扩展或 `explorer.exe` 注入任何 DLL。

---

## 三、`extension.json` 契约示例

### 1. 第三方原生工具示例（`Ray-lea/Argus`）
```json
{
  "schemaVersion": 1,
  "id": "argus-taskmgr",
  "kind": "native-tool",
  "name": "Argus 现代任务管理器",
  "version": "0.7.0",
  "author": "Ray-lea",
  "repositoryUrl": "https://github.com/Ray-lea/Argus",
  "license": "AGPL-3.0",
  "arch": "win-x64",
  "capabilities": ["task-manager"],
  "activationMode": "toggle",
  "entryPoint": "Argus.exe"
}
```

### 2. 未来自研 Rust 文件管理器示例（TSP v1）
```json
{
  "schemaVersion": 1,
  "id": "taoview-files",
  "kind": "native-tool",
  "name": "TaoView Files (Rust)",
  "version": "1.0.0",
  "author": "弈韬",
  "arch": "win-x64",
  "capabilities": ["file-manager"],
  "activationMode": "ipc-command",
  "entryPoint": "bin/taoview-files.exe",
  "iconPath": "assets/files.png",
  "argsTemplates": {
    "open": ["--path", "{path}"],
    "reveal": ["--select", "{path}"],
    "trash": ["--trash"]
  },
  "permissions": [
    "shell.context.read",
    "shell.topbar.status",
    "shell.dock.badge",
    "desktop.refresh"
  ]
}
```
