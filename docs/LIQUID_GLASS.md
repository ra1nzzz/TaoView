# LiquidGlass 真折射与液态交互

TaoView 的 LiquidGlass 在原生 WPF 中把原来的静态 `GlisseRimOverlay` 光学描边升级为
**真背景折射 + 逐通道色散 + 光标高光 + 弹簧液态指示胶囊**，同时保持零 WebView2、
零 WinForms、零常驻抓屏循环。

## 分层数据流

| 层级 | 背景来源 | 更新时机 | 说明 |
|---|---|---|---|
| L1 桌面卡片 / L2 Dock、TopBar | `LiquidGlassBackdropHub` 的低分辨率壁纸帧（默认宽 ≤480px） | 壁纸帧发布时（CPU Orbit Wave 每 8 帧节流一次）、布局/主题变化时 | 各层仅用 `ImageBrush.Viewbox` 裁切共享位图，空闲壁纸 0 额外开销 |
| L3 Popup（右键菜单、下拉框、顶栏弹层、桌面搜索） | 单次 GDI 屏幕捕获（≤512px） | Popup `Opened` 时，临时隐藏自身一个合成周期后捕获并恢复 | 关闭即释放背景位图，不抓取自身文字/玻璃造成递归反馈 |
| L3 模态窗口（设置、魔法工坊、登录、便签预览） | 单次 GDI 屏幕捕获 | 首次 Loaded 时 | 需在 `GlisseRimOverlay` 上显式 `CaptureWindowBackdrop="True"` |

## 关键文件

- `src/TaoView/Shaders/LiquidGlassRefraction.hlsl` / `.ps`：超椭圆 SDF 边缘折射、
  RGB 色散、方向高光、顶部 dome sheen、玻璃着色；输入为背景位图。
- `src/TaoView/Shaders/LiquidPillSmin.hlsl` / `.ps`：两颗圆角胶囊的平滑并集
  `smin`，用于指示胶囊液体拉丝。
- `src/TaoView/Controls/LiquidGlassRefractionEffect.cs`：`ShaderEffect` 封装。
- `src/TaoView/Controls/LiquidGlassBackdropHub.cs`：壁纸帧共享、降采样和一次性屏幕捕获。
- `src/TaoView/Controls/LiquidGlassRefractionLayer.cs`：自动主题/高对比度/GPU tier
  回退、Wallpaper 裁切、L3 生命周期、光标局部高光弹簧。
- `src/TaoView/Controls/LiquidPillSminLayer.cs`：双胶囊弹簧驱动。
- `src/TaoView/Controls/GlisseLiquidGlass.cs`：`GlisseRimOverlay.OnLoaded` 自动在同一个
  布局容器底层注入折射层；折射层激活时旧 CPU 描边停止绘制，失效时自动恢复。
- `src/TaoView/Controls/LiquidGlassRefractionEffect.cs` 的两个 `.ps` 以 WPF `Resource`
  嵌入 `TaoView.dll`。

## 交互与回退

- **光标高光**：`LiquidGlassRefractionLayer` 在所属窗口/弹层的根元素上监听
  `PreviewMouseMove`，用 `TaoMotion.SpringTo` 在 0.22s 弹簧上平滑指针 UV 与权重；
  静止/指针离开后自动收敛，不常驻 `CompositionTarget.Rendering`。
- **弹簧指示胶囊**：`WidgetsWindow.PageTransition.RenderPageIndicator` 在 LiquidGlass
  下隐藏原单胶囊，改用 `LiquidPillSminLayer.MoveTo`；领先胶囊 0.18s、拖尾胶囊 0.30s，
  两颗胶囊平滑并集形成液态拉丝。
- **回退**：高对比度、`RenderCapability.Tier == 0`、没有背景源或进入 MagicTheme 时，
  折射层为 `Hidden`（仍参与布局但不渲染），原 `GlisseRimOverlay` / 渐变背景照常显示。
- **可读性**：L3 表面保留原有渐变/可读性底板与不透明度下限；折射层在其上叠加高不透明度
  smoked-glass 着色。

## 重新编译着色器

```powershell
$fxc = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\fxc.exe"
& $fxc /nologo /T ps_3_0 /E main /O3 `
  /Fo src\TaoView\Shaders\LiquidGlassRefraction.ps `
  src\TaoView\Shaders\LiquidGlassRefraction.hlsl
& $fxc /nologo /T ps_3_0 /E main /O3 `
  /Fo src\TaoView\Shaders\LiquidPillSmin.ps `
  src\TaoView\Shaders\LiquidPillSmin.hlsl
```

`.ps` 已预编译并提交，构建机不需要 Windows SDK。

## 自检覆盖

`tests/MagicCoreSelfTest/UiSystemChecks.cs` 新增：

- 两个 `ps_3_0` shader 在 WPF 中实际加载并渲染出非空像素；
- `GlisseRimOverlay` 自动注入 L1 折射层，壁纸帧发布后激活、清空后停用；
- 位于 `Popup` 内的 `GlisseRimOverlay` 自动切换为 L3 + 按需屏幕捕获；
- `LiquidGlassBackdropHub` 冻结降采样帧的发布契约。
