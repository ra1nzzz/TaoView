# TaoView 发布标准作业程序（Release SOP）

本文档固化了 **TaoView 2.x**（C# .NET 8 WPF）的完整构建、测试、打包与公开发布流程。

---

## 一、双仓库发布架构

TaoView 采用**源码仓库与公开发布仓库分离**的设计：

| 仓库 | 地址 | 职责与内容 |
| :--- | :--- | :--- |
| **源码主仓库** | `ra1nzzz/TaoView` (`origin`) | 完整源码（`src/`）、自动化自检（`tests/`）、构建部署脚本（`scripts/`）及源码 Tag（`vX.Y.Z`）。 |
| **公开发布仓库** | `https://github.com/ra1nzzz/TaoView-RC` | 仅面向终端用户的公开 `README.md` 与 GitHub Releases（包含 `TaoView-Setup-<ver>-win-x64.exe` 与 `SHA256SUMS.txt`）。**禁止向此仓库推送源码。** |

> **自动更新机制**：客户端 `AppVersionInfo.DefaultRepository` 与 `UpdateService` 查询 `https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/latest` 获取正式版更新，下载安装包后强制校验 `SHA256SUMS.txt` 摘要。**注意：`UpdateService` 会跳过 `draft: true` 与 `prerelease: true` 的 Release。**

---

## 二、环境前置要求

1. **Windows 宿主侧**
   - `.NET 8 SDK`（位于 `%USERPROFILE%\.dotnet\dotnet.exe`）
   - GitHub CLI (`gh.exe`，位于 `%USERPROFILE%\.local\bin\gh.exe`)，已使用 `ra1nzzz` 账号登录且具备 `repo` 权限
2. **WSL2 (`Ubuntu-24.04`) 侧**
   - `makensis`（NSIS 编译器）与 `python3` / `sha256sum`
   - 如需部署至实机 `WIN67`，需在仓库根目录配置未追踪的 `.deploy.env`（参考 `scripts/.deploy.env.example`）

---

## 三、标准六步发布流程

以下以版本号 `2.4.13` 为例，在仓库根目录 `D:\Projects\MagicView`（WSL 路径 `/mnt/d/Projects/MagicView`）按顺序执行：

### Step 1：统一递增版本号
同步更新以下文件中的版本号（`X.Y.Z`）：
- `src/TaoView/TaoView.csproj`（`<Version>`、`<AssemblyVersion>`、`<FileVersion>`）
- `src/TaoView/Views/TopBarWindow.xaml`（`PopupStatusSub` 默认文本 `vX.Y.Z`）
- `src/TaoView/Views/SettingsWindow.xaml`（`AboutVersionText` 默认文本 `版本 X.Y.Z`）
- `README.md`（特性标题版本）

### Step 2：Release 编译与独立自检门禁（在 PowerShell 执行）
```powershell
$env:DOTNET_ROOT = "$env:USERPROFILE\.dotnet"
& "$env:USERPROFILE\.dotnet\dotnet.exe" build D:\Projects\MagicView\TaoView.sln -c Release
# 必须满足：0 Warning, 0 Error

& "$env:USERPROFILE\.dotnet\dotnet.exe" run --project D:\Projects\MagicView\tests\MagicCoreSelfTest\MagicCoreSelfTest.csproj -c Release --no-build
# 必须满足：0 failed（含 Design Lint 零 WebView2/零 WinForms 检查）
```

> 建议使用 `--no-build` 独立运行 `MagicCoreSelfTest`，避免同时编译引起 Dispatcher 计时敏感测试抖动。

### Step 3：编译并校验 NSIS 安装包（在 WSL2 执行）
```bash
cd /mnt/d/Projects/MagicView
bash scripts/build-installer.sh "2.4.13" </dev/null
```
该脚本自动完成：
1. 发布自包含单目录 `win-x64` 产物；
2. 剔除 `.pdb` / `.xml` 与冗余 `WebView2.WinForms` 包装文件；
3. 编译输出 `release/TaoView-Setup-2.4.13-win-x64.exe`；
4. 强制校验 PE `RT_GROUP_ICON`（7 frames）与 `RT_VERSION` 资源，并打印 SHA-256。

### Step 4：提交源码并推送 Tag 至主仓库 `ra1nzzz/TaoView`
```bash
cd /mnt/d/Projects/MagicView
git status --short
git add README.md docs/ src/ tests/ scripts/
git commit -m "release: v2.4.13"
git tag -a v2.4.13 -m "TaoView v2.4.13"
git push origin main v2.4.13
```

### Step 5：发布公开正式版至 `ra1nzzz/TaoView-RC`
直接运行一键发布脚本：
```bash
cd /mnt/d/Projects/MagicView
bash scripts/publish-rc-release.sh "2.4.13" </dev/null
```
脚本会自动：
1. 校验 `release/TaoView-Setup-2.4.13-win-x64.exe` 存在；
2. 生成标准两格空格分隔的 `SHA256SUMS.txt`（`<sha256>  TaoView-Setup-2.4.13-win-x64.exe`）；
3. 调用 `gh.exe release create v2.4.13 --repo ra1nzzz/TaoView-RC --target main` 上传 `.exe` 与 `SHA256SUMS.txt`；
4. 查询 `https://api.github.com/repos/ra1nzzz/TaoView-RC/releases/latest` 验证 `tag_name`、`draft: False`、`prerelease: False` 与完整资产大小。

> **关键注意事项**：若手动编写含管道传入 `bash -l` 的脚本，切勿直接将 Windows 版 `gh.exe` 放在标准输入被管道占用的代码块中（`gh.exe` 可能吞掉后续标准输入），务必以独立脚本文件形式运行并显式附加 `</dev/null`。

### Step 6：同步实机 `WIN67`（可选实机验证）
1. 实时热更新并重启交互桌面实例：
   ```bash
   cd /mnt/d/Projects/MagicView
   bash scripts/deploy-remote.sh </dev/null
   ```
2. 通过 `AppData\Local\Temp` 原子上传安装包至桌面并校验证书/哈希（防止拷贝中途被 Explorer 或 TaoView 扫到 0 字节文件）：
   ```bash
   source scripts/_deploy-common.sh
   taoview_load_env /mnt/d/Projects/MagicView
   taoview_init_tmp
   trap 'rm -rf "$TMP_DIR"' EXIT
   scp -i "$TMP_KEY" -P "$REMOTE_PORT" release/TaoView-Setup-2.4.13-win-x64.exe "${REMOTE_USER}@${REMOTE_HOST}:C:/Users/hexu/AppData/Local/Temp/TaoView-Setup-2.4.13-win-x64.exe" </dev/null
   ssh -n -i "$TMP_KEY" -p "$REMOTE_PORT" "${REMOTE_USER}@${REMOTE_HOST}" 'powershell -NoProfile -Command "Move-Item -Force C:\Users\hexu\AppData\Local\Temp\TaoView-Setup-2.4.13-win-x64.exe C:\Users\hexu\Desktop\TaoView-Setup-2.4.13-win-x64.exe; (Get-FileHash C:\Users\hexu\Desktop\TaoView-Setup-2.4.13-win-x64.exe -Algorithm SHA256).Hash.ToLowerInvariant()"'
   ```

---

## 四、更新公开仓库 `TaoView-RC` 的 `README.md`

如需更新面向终端用户的 `https://github.com/ra1nzzz/TaoView-RC` 仓库首页 `README.md`：
1. 在临时目录克隆 `https://github.com/ra1nzzz/TaoView-RC.git`；
2. 仅编辑提交 `README.md` 后推送至 `main`（**严禁把代码或内部部署脚本推送到 `TaoView-RC`**）。

---

## 五、扩展与图标包分发（`extensions` Prerelease）

图标包（`icon-pack`）与未来原生工具扩展（`native-tool`）**不随主安装包打包**，也不进入源码仓库，而是托管于 `ra1nzzz/TaoView-RC` 的专用 **`extensions`（`prerelease: true`）** Release（详见 [docs/EXTENSIONS.md](EXTENSIONS.md)）：
```bash
cd /mnt/d/Projects/MagicView
bash scripts/publish-extension.sh "release/extensions/TaoView-Ext-gemini-glass-1.0.0.zip" </dev/null
```
发布后务必确认 `/releases/latest` 仍指向最新的正式版 `vX.Y.Z`，未被 `extensions` 覆盖。
