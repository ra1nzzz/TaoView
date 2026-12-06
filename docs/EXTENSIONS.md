# TaoView 扩展与图标包架构规范（Extensions Architecture）

TaoView 采用**核心精简 + 按需扩展**的分发架构：所有图标包（`icon-pack`）与未来原生工具扩展（`native-tool`，如 Rust 文件管理器 / 任务管理器）**默认不进入源码仓库、不随主程序安装包携带**，用户可在 **设置中心 → 扩展与图标包** 中按需下载（自动复用便签的 GitHub 加速通道）或直接从本地 `.zip` / 清单文件安装。

---

## 一、分发通道与安全边界

1. **GitHub 分发通道**：
   - 宿主仓库：`ra1nzzz/TaoView-RC`
   - 专用 Tag：`extensions`（必须设置 **`prerelease: true`**、`draft: false`）。
   - `UpdateService` 查询 `/releases/latest` 时会自动跳过 `prerelease: true`，确保主程序自动更新检测永远只识别正式版 `vX.Y.Z`。
2. **加速下载与主机校验**：
   - 复用 `GitHubNotesSyncService` 的安全加速通道（本机默认网络 → 本地代理端口 → AliDNS/DNSPod DoH 多主机解析 + SNI 直连 → GitHub 官方边缘节点竞速 → 用户自定义 HTTPS 反代），绝不发送用户 PAT。
   - 仅允许 HTTPS 默认端口且经过白名单校验的 GitHub / usercontent / 用户自定义 HTTPS 反代域名，重定向每一跳均强制复检。
3. **完整性与目录隔离**：
   - 远程下载强制校验 `SHA256SUMS.txt` 与 `extensions-catalog.json` 中的 `sha256`（缺省或不匹配一律拒绝安装）。
   - 解压采用 `ExtractArchiveSafely` 防 Zip-Slip 路径穿越（上限 512 个条目 / 128 MB）。
   - 安装目录：`%LOCALAPPDATA%\TaoView\extensions\`（或便携模式 `data\extensions\`）：
     - `icon-packs\<id>\`
     - `native-tools\<id>\`

---

## 二、扩展包契约

### 1. 通用清单 `extension.json`
每个扩展压缩包根目录必须包含 `extension.json`：

```json
{
  "schemaVersion": 1,
  "id": "gemini-glass",
  "kind": "icon-pack",
  "name": "Gemini 流光玻璃图标包",
  "version": "1.0.0",
  "author": "弈韬",
  "description": "28 枚 256px 真透明通道高透彩虹磨砂玻璃图标",
  "minAppVersion": "2.4.14",
  "arch": "any",
  "capabilities": ["icon-pack"],
  "iconPackManifestPath": "manifest.json"
}
```

对于未来 **Rust 原生扩展工具**（`kind: "native-tool"`）：
- `arch`: `"win-x64"`
- `capabilities`: `["file-manager"]` 或 `["task-manager"]`
- `entryPoint`: 相对扩展目录的可执行文件路径（如 `"bin/taoview-files.exe"`，禁止 `..` 或绝对路径）
- `defaultArgs`: 可选启动参数数组
- 当用户启用具备 `file-manager` 能力的工具时，Dock/桌面打开系统文件夹入口将优先路由至该工具；启用 `task-manager` 能力时，TopBar/快捷面板打开任务管理器将优先路由至该工具。

### 2. 图标包清单 `manifest.json`
```json
{
  "schemaVersion": 1,
  "id": "gemini-glass",
  "name": "Gemini 流光玻璃图标包",
  "version": "1.0.0",
  "author": "弈韬",
  "compositeWithGlassTile": true,
  "previewIcons": ["icons/start.png", "icons/edge.png"],
  "rules": [
    {
      "iconFile": "icons/edge.png",
      "exeNames": ["msedge.exe"],
      "displayNames": ["Microsoft Edge"],
      "excludeStandalonePwa": true
    }
  ]
}
```
- **独立 PWA 保护**：浏览器类规则设置 `"excludeStandalonePwa": true`，确保 Edge/Chrome 安装的独立 PWA 应用保留自身图标。
- **无锁加载**：运行时以 `File.ReadAllBytes` → `MemoryStream` → `BitmapImage.Freeze()` 加载，不占用磁盘句柄，支持热切换与一键卸载。

---

## 三、生成与发布扩展包

1. **整理并打包 Gemini 图标包**（图标产物输出至已忽略的 `release/extensions/`）：
   ```powershell
   & 'D:\Projects\MagicView\scripts\build-gemini-icon-pack.ps1'
   ```
2. **发布扩展至 `ra1nzzz/TaoView-RC` (`extensions` prerelease)**：
   ```bash
   cd /mnt/d/Projects/MagicView
   bash scripts/publish-extension.sh "release/extensions/TaoView-Ext-gemini-glass-1.0.0.zip" </dev/null
   ```
   脚本会自动合并更新 `extensions-catalog.json` 与 `SHA256SUMS.txt`，并校验 `/releases/tags/extensions` 与 `/releases/latest`。
