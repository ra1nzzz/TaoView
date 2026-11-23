# TaoView

`TaoView` 是一款面向 Windows 11 的轻量级原生 `.NET 8 WPF` 桌面套件，单进程运行、零 DLL 注入（无需注入 `explorer.exe`），提供深炭毛玻璃空间桌面、悬浮 Dock、微栅格图标收纳、随手便签云同步与 AI 定制「Magic 小组件」。

## 核心能力（v2.3）

1. **顶栏（TopBar）**：通过 `SHAppBarMessage` 预留顶部工作区（最大化窗口不被遮挡），集成品牌字标、当前窗口标题、输入法状态、系统指标、音量与时钟。
2. **悬浮 Dock & 托盘桥接**：圆角毛玻璃悬浮栏、Liquid Glass Squircle 图标合成、悬停波浪放大、智能防遮挡隐藏、原生开始菜单悬浮定位与系统托盘溢出桥接。
3. **开放微栅格桌面 & 跨页收纳卡**：支持自由微栅格拖拽、`Ctrl + Alt + ←/→` 全局快捷键翻页（可在设置中心「快捷键管理」自定义），自动溢出收纳卡与自定义收纳卡跨页常驻且支持拖入磁吸。
4. **桌面小组件与 AI 看板**：
   - 内置天气时钟、CPU/GPU、RAM/SSD（含一键内存释放与安全白名单磁盘清理）、月历、流体球（支持与动态流体壁纸联动配色）、相册轮播；
   - **随手便签（多条历史 + GitHub 私有仓库同步）**：支持 `+` 新建与 `三横` 查看历史，PAT 经 Windows DPAPI 加密存储，同步默认走本机网络，失败自动在本地代理、DoH 直连与 GitHub 官方边缘节点间测速择优；
   - **可选 AI 监控卡**（默认关闭）：`AI 订阅额度`、`Herdr 多 Agent 实时协作`、`全量 Coding Agent Token 消耗`（增量缓存 + 可选远端汇总）。
5. **Magic 小组件（AI 定制与安全沙箱）**：
   - 调用本机已安装的 Agent CLI（默认优先 `agy`，自动降级 `codex` / `claude` / `gemini` / `opencode` / `kimi`），自然语言生成声明式原生 WPF 卡片（`magic-widget-v1`）；
   - 严守零脚本/零 Shell/零注册表隔离、SSRF 公网单播防护、64 KiB 响应限流与单卡 3 次异常自动熔断恢复机制。
6. **神奇最小化（Genie）& 可选流体壁纸**：基于 `SetWinEventHook` + `Viewport3D` 实现 3D 漏斗缩放；可选 WebGL 流体壁纸挂接 Win11 WorkerW/Raised Desktop，全屏自动暂停，关闭即彻底释放。

## 构建与测试

需安装 `.NET 8 SDK`（Windows x64）：

```powershell
# 构建解决方案（含核心自检工程）
dotnet build TaoView.sln -c Release

# 运行 Magic 小组件核心与安全隔离自检
dotnet run --project tests\MagicCoreSelfTest\MagicCoreSelfTest.csproj -c Release

# 发布轻量 framework-dependent 产物（目标机需 .NET 8 Desktop Runtime）
dotnet publish src\TaoView\TaoView.csproj -c Release -r win-x64 --no-self-contained -o publish\TaoView
```

## 安全与回滚保障

- 所有对 Windows 桌面状态的修改（AppBar、任务栏自动隐藏、原生桌面图标、`ANIMATIONINFO`）均原子备份至 `backup.json`，退出、崩溃或注销时无条件恢复原生桌面。
- 远程部署脚本（`scripts/`）通过未追踪的 `.deploy.env` 或环境变量配置目标主机（模板见 `scripts/.deploy.env.example`）。
