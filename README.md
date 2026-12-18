# TaoView

`TaoView` 是一款面向 Windows 11 的轻量级原生 `.NET 8 WPF` 桌面空间套件，单进程运行、零 DLL 注入（无需注入 `explorer.exe`）、零 WebView2 与零 WinForms 依赖，提供可切换的 **`MagicTheme`** 与 **`LiquidGlass`** 双主题桌面体验。

- 公开发布仓库与安装包下载：[ra1nzzz/TaoView-RC Releases](https://github.com/ra1nzzz/TaoView-RC/releases)
- 作者：**弈韬** · [GitHub](https://github.com/ra1nzzz) · [X (@yitaoreal)](https://x.com/yitaoreal) · [ytaiv.com](https://ytaiv.com)

## 核心特性（v2.6.1）

1. **双主题光学桌面材质（MagicTheme & LiquidGlass）**：
   - **MagicTheme（默认）**：中性深炭磨砂玻璃与单点 `#3D7FFF` 流光高亮；
   - **LiquidGlass**：原生 WPF 移植 **Glissé** 超椭圆（Squircle）有符号距离场、对角方向高光（`facing = |nx + ny|`）与微距色散边缘，并叠加 `ps_3_0` 真背景折射着色器、光标跟随高光弹簧与 `smin` 液态指示胶囊；全面覆盖桌面小组件、顶栏、Dock 胶囊、设置中心、魔法面板、右键菜单与弹窗，支持设置中心免重启实时热切换（详见 `docs/LIQUID_GLASS.md`）。
2. **顶栏（TopBar）**：通过 `SHAppBarMessage` 预留顶部工作区（最大化窗口不被遮挡），集成品牌中枢、当前窗口标题、输入法状态、系统指标、网络、蓝牙、音量与农历日历。
3. **悬浮 Dock & 托盘桥接**：Squircle 图标合成、悬停余弦波浪放大、回收站一键清空与计数确认、智能防遮挡隐藏、原生开始菜单悬浮定位与系统托盘溢出桥接。
4. **开放微栅格桌面 & 跨页收纳卡**：支持自由微栅格拖拽、单行 `+` 智能省略号与 Hover 前置展开完整文件名、`Ctrl + Alt + ←/→` 翻页、桌面即输即搜与拖入磁吸收纳。
5. **桌面小组件与 AI 面板（Magic Widgets）**：
   - 内置天气时钟、CPU/GPU、RAM/SSD（一键内存整理与安全白名单磁盘清理）、月历、流体球、相册轮播与多条历史云同步便签；
   - **魔法面板**：调用本机已安装 Agent CLI（`agy` / `codex` / `claude` / `gemini` / `kimi`）自然语言生成原生 WPF 声明式卡片/顶栏组件/Dock 装饰图标。
6. **神奇最小化（Genie）、0 闪屏静默终端 & 动态壁纸**：基于 `SetWinEventHook` + `Viewport3D` 实现 3D 收放动画；可选 Native DirectComposition / CPU Orbit Wave 流光动态壁纸（全屏自动暂停）。
7. **自动更新（SHA-256 校验）**：应用内自动检索公开仓库 [ra1nzzz/TaoView-RC](https://github.com/ra1nzzz/TaoView-RC/releases) 最新 Release，校验 `SHA256SUMS.txt` 后一键下载升级。

## 构建与测试

需安装 `.NET 8 SDK`（Windows x64）：

```powershell
# 构建解决方案（含核心自检工程）
dotnet build TaoView.sln -c Release

# 运行核心自检与安全隔离测试
dotnet run --project tests\MagicCoreSelfTest\MagicCoreSelfTest.csproj -c Release

# 发布轻量 framework-dependent 产物（目标机需 .NET 8 Desktop Runtime）
dotnet publish src\TaoView\TaoView.csproj -c Release -r win-x64 --no-self-contained -o publish\TaoView
```

## 发布流程与安全回滚

- **完整发布 SOP**：双仓库公开发布（`ra1nzzz/TaoView` 源码 + `ra1nzzz/TaoView-RC` 公开分发）与实机同步标准操作流程详见 [docs/RELEASE.md](docs/RELEASE.md)，对应一键发布脚本为 [scripts/publish-rc-release.sh](scripts/publish-rc-release.sh)。
- **扩展与图标包架构**：支持全局 3 种图标风格（`LiquidGlass` 液态玻璃 / `DarkObsidian` 黑曜石深色底座 / `NativeBare` 极简无底板）实时统一所有应用图标，并提供官方矢量黑曜石图标包 `tao-obsidian` 与原生扩展工具槽（`native-tool`），默认不随安装包携带：
  - 图标包按需从 `ra1nzzz/TaoView-RC`（`extensions` prerelease）加速下载或本地直装，详见 [docs/EXTENSIONS.md](docs/EXTENSIONS.md)、交互总协议 [docs/EXTENSION_PROTOCOL.md](docs/EXTENSION_PROTOCOL.md) 与 [scripts/publish-extension.sh](scripts/publish-extension.sh)。
  - 已内置接入开源任务管理器 **[Argus](https://github.com/Ray-lea/Argus)**（原作者：**Ray-lea**，协议：**AGPL-3.0**），启用时直接从上游 GitHub Releases 校验 `SHA256SUMS.txt` 加速下载便携版，停用后自动回退系统任务管理器。
- **开源致谢**：
  - Dock 连续积分鱼眼物理模型与解析阻尼弹簧动效标定参考借鉴了 **[GrenAnHao/WindowsEx](https://github.com/GrenAnHao/WindowsEx)**（MIT）。
  - 原生本地 AI 订阅额度（Claude / Codex / Copilot / OpenCode / Cursor / DeepSeek / Kimi / OpenRouter，独立于 Herdr、支持本机 CLI 凭证发现与 DPAPI 加密存储及 TopBar/桌面组件）参考借鉴了 **[alztrk/opentaskbar](https://github.com/alztrk/opentaskbar)**（MIT）。
- 所有对 Windows 桌面状态的修改（AppBar、任务栏自动隐藏、原生桌面图标、`ANIMATIONINFO`）均原子备份至 `backup.json`，退出、崩溃或注销时无条件恢复原生桌面。
- 远程部署脚本（`scripts/`）通过未追踪的 `.deploy.env` 或环境变量配置目标主机（模板见 `scripts/.deploy.env.example`）。
