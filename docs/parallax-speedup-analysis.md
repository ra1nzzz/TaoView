Subagent agent_id=76196856 completed successfully:

# TaoView 3D 视差壁纸管线性能分析与提速路径研究报告

> 调研范围：只读分析，未修改任何文件。  
> 证据类型区分：**项目内代码事实**、**用户已实测数据**、**第三方公开实测/官方文档**、**本文推算**。所有不确定处均明确标注。  
> 重要限制：我在 Explore 模式下无法执行基准程序，因此没有重新实测 ONNX 模型或 agy 调用；涉及本地模型耗时的数字均来自公开实测，并给出硬件环境。

---

## 0. 执行摘要

### 核心结论

1. **你的归因基本正确：当前 9 分钟级别的拆层耗时，本质上确实是 N 次串行的服务端生成式推理。**  
   以 4 层、每层 135 秒计，仅生成推理就是 `4 × 135 = 540s = 9min`，本地 PNG 读写、尺寸归一化、预览合成只是秒级，不是主因。

2.但“服务端推理慢”不是全部。代码和外部证据显示还有几个被低估的因素：
   - `WallpaperCraftService.cs` 明确指示 agent **“sequentially (never parallel)”**，主动放弃了并行可能。
   - agy 的图像生成并不是一次裸 API 调用，而是“主 agent → image-generator 子 agent → generate_image → 检查/重试”的嵌套 agentic 流程。公开 changelog/第三方分析指出该子 agent 会检查结果，最多可尝试 3 次。
   - agy 同回合 tool call 在多个公开实测 issue 中被证明**严格串行**，即使模型同一回合发出多个独立调用。
   - 当前超分阈值几乎会让所有普通 1080p 输入先升到约 4K 再拆层，显著放大服务端编辑负担，并引入输出尺寸不一致风险。
   - 拆层结果没有 alpha 通道、透明度覆盖率、零位回叠误差等硬校验，可能“花了 9 分钟但产物本来就不满足 RGBA 视差层要求”。
   - `TotalCraftTimeoutMs = 12min`，但拆层 timeout 为 15min，且“文生图 + 超分 + 4 层拆层”的实测组合可达 12.25–14.25 分钟，当前总超时设计与实际耗时冲突。

3. **最有前途的本地混合式方案是可行的，但难点不在“跑 Depth Anything + BiRefNet”，而在“如何把深度、显著主体和遮挡关系转成语义正确的多层 alpha”。**  
   如果目标先限定为“背景 + 主体 + 近景框景”的 3 层结构，使用：
   - Depth Anything V2 Small 或 DA3-SMALL；
   - BiRefNet-lite / IS-Net / MODNet（视场景）；
   - LaMa 做背景 inpaint；
   - alpha 边缘反混色与颜色净化；
   
   则纯 CPU 1080p 输入的本地拆层 realistically 可做到 **约 6–20 秒**，低端 CPU 保守 **20–40 秒**，相较 540 秒约有 **27–90×** 加速。GPU/WinML 路径有机会进入 **2–6 秒**。

4. **但本地程序化拆层不可能全面达到 Nano Banana 的语义分解能力。**  
   它的优势是像素级锁定、确定性、隐私和速度；劣势是遮挡内表面、复杂多物体、反射/透明物、非显著前景和深度错误。最佳产品策略不是二选一，而是：
   - **本地快速草稿：几秒内可预览；**
   - **云端语义精修：可选、后台进行；**
   - **生成式 inpaint 最多只调用一次，而不是每层一次。**

5. **官方 Gemini Nano Banana 3 API 已经支持“单请求 3–6 层 raster layer decomposition”**，这改变了参考项目早期“逐层 agent 调用”的技术前提。官方文档同时明确：复杂多层拆分可能需要数分钟，客户端 timeout 建议至少 300 秒，且每层按独立图像计费。  
   因此直接 API 不是秒级方案，但可能把 9 分钟压缩到 **约 3–5 分钟**（估算，无公开权威延迟 benchmark），同时消除 agy 编排、隐藏配额、1K 输出 cap 和文件收割的不确定性。

6. **最优分阶段建议：**
   - 立即：修正超时/超分策略、增加 alpha 与回叠 QA、默认 3 层、接入 stream-json 诊断、实验直接 API。
   - 中期：实现本地 Depth + Matting + LaMa 的快速拆层模式；云端只做一次 masked inpaint。
   - 长期：演进为 dense-depth / soft-layer / LDI 渲染架构，减少“离散层数”本身对视觉质量的限制。

---

# 1. 当前代码 pipeline 的精确时间账

## 1.1 代码事实

### 总超时和拆层超时

`src/TaoView/Services/Wallpaper/WallpaperCraftService.cs:35-38`：

```csharp
private const int TotalCraftTimeoutMs = 12 * 60 * 1000;
private const int BaseImageGenTimeoutMs = 5 * 60 * 1000;
private const int DecomposeTimeoutMs = 15 * 60 * 1000; // measured: ~135s/layer x up to 5 layers + inpainting overhead
private const int MinUsefulImageDimension = 900;
```

这里存在一个设计冲突：

- 总流程 12 分钟；
- 拆层单独允许 15 分钟；
- 若 5 层，按 135s/层已经是 675s = 11.25min，还未计 agent 开销、基础生图、超分；
- 若文生图 + 超分 + 4 层：
  - 文生图约 135s；
  - Real-ESRGAN 约 60–180s；
  - 拆层 540s；
  - 合计 **735–855s = 12.25–14.25min**。

因此当前 12 分钟总 timeout 对“文本生成 + 超分 + 4 层”已经偏紧，对 5 层几乎必然不足。

### 超分发生在拆层之前

`WallpaperCraftService.cs:143-153`：

```csharp
var (srcW, srcH) = WallpaperImaging.MeasurePng(originalPath);
int shortSide = Math.Min(srcW, srcH);
if (srcW > 0 && shortSide < MinUsefulImageDimension * 2)
{
    ...
    var up = await _esrgan.UpscaleAndSharpenAsync(originalPath, upOut, scale: 2, token);
    ...
    decomposeInput = upOut;
}
```

`MinUsefulImageDimension * 2 = 1800`。

这意味着：

- 普通 1920×1080 输入短边 1080 < 1800，会被 2× 超分到约 3840×2160；
- agy 内置 16:9 输出若为公开 issue 中常见的约 1344×756，也会先升到 2688×1512；
- 然后拆层 prompt 要求高分辨率逐像素对齐编辑。

这带来三重问题：

1. 本地先付出 1–3 分钟；
2. 服务端图像编辑输入像素数约放大 4 倍，可能增加推理/编码/传输/视觉 token 成本；
3. agy 实际输出可能仍是 1K 左右，造成“超分白做”或后续被迫缩放图层。

### 拆层 prompt 明确禁止并行

`WallpaperCraftService.cs:331-335`：

```text
3. Layers L2..LN = native RGBA transparent PNGs ...
4. PIXEL-LOCK INVARIANT ...
5. Use your built-in image generation/editing capability for every layer, sequentially (never parallel).
```

`sequentially (never parallel)` 是当前串行性的直接代码证据。

### 整个拆层是一次 agy print-mode agentic session

`WallpaperCraftService.cs:343-351` 调一次 `RunImageAgentChainAsync`，预期时间 `560_000ms`。`BuildImageAgentSpec` 在 `WallpaperCraftService.cs:615-623` 使用：

```csharp
args.Add("--print-timeout");
args.Add(...);
args.Add("--dangerously-skip-permissions");
args.Add("--disable-slash-commands");
args.Add("--print=" + prompt);
```

所以并非每层启动一个 agy 进程；N 层是在同一个 agent 会话中串行完成。本地进程启动成本不是 N 倍，但每层内部的 image-generator 子 agent 编排成本仍然存在。

### 层文件只是“数量 ≥2”即视为成功

`WallpaperCraftService.cs:348`：

```csharp
successProbe: () => CountLayerFiles(workDir) >= 2,
```

后续 `NormalizeLayerDimensions` (`WallpaperCraftService.cs:657-695`) 只检查尺寸并必要时缩放/删除，没有验证：

- PNG 是否真 RGBA；
- alpha 是否存在非平凡透明区域；
- L1 是否 opaque；
- L2+ 是否大面积意外 opaque；
- 是否存在透明像素 alpha=0 但 RGB 污染；
- 零位回叠是否接近原图；
- 每层 alpha coverage 是否合理。

更严重的是 `CopyHarvestedAsLayers` (`WallpaperCraftService.cs:421-438`) 在 agent 未正确写文件时，会把 brain media store 中按时间排序的任意 PNG 当作 L1..LN，注释还指出“最新文件通常是 final full-composite render”。这意味着有可能把过程图/回叠图误当层图。

### 渲染端硬要求

`src/TaoView/Controls/ParallaxCompositor.cs:98-102`：

```csharp
else if (w != srcW || h != srcH)
{
    // All layers must share identical dimensions so zero-offset alignment stays pixel-locked.
    return null;
}
```

`ParallaxCompositor.cs:367-397` 做逆映射双线性采样和 premultiplied source-over blending。尺寸一致只是必要条件，不是充分条件：如果生成模型把主体移动/缩放/重绘了 1–2px，双线性采样会把这种错误转化为移动边缘的漂移、闪烁和 halo。

---

# 2. 为什么慢：逐项归因验证

## 2.1 主因确实是串行服务端生成

以用户实测为输入：

| 项目 | 实测/估算 |
|---|---:|
| 单张基础生图 | ~135s |
| 单层拆层生成 | ~135s |
| 4 层拆层 | 4 × 135 = **540s = 9min** |
| 5 层拆层 | 5 × 135 = **675s = 11.25min** |
| Real-ESRGAN | 60–180s |
| 本地合成/预览 | 秒级 |

即使本地后处理需要 5 秒，也只占 4 层拆层的约 1%。所以“本地计算不是瓶颈”这一判断是正确的。

## 2.2 但你遗漏或低估的因素

### 因素 A：每层不是裸推理，而是嵌套 agent 编排

公开资料显示，自 agy 1.2.16 后，图片请求被交给内置 `image-generator` subagent；它会自己改写/组织 prompt、检查结果，最多尝试 3 次。相关证据：

- GitHub issue [#2455](https://github.com/google-antigravity/antigravity-cli/issues/2455) 指出 image-generator 子 agent 每次用户请求最多自动尝试 3 次，且配额不可见；
- 第三方项目 [sprite-gen 的实测文档](https://github.com/aldegad/sprite-gen/blob/main/docs/gen.md)记录：agy 1.5.20 单张图片约 22–57 秒，同时指出 driver 模型只是把任务交给 image-generator 子 agent，后者会写 prompt、检查并重试。

这不能直接与你的 135 秒做 apples-to-apples 比较，因为拆层编辑比简单生图复杂得多；但它说明 135 秒中很可能包含：

1. 主 agent 规划/检查；
2. image-generator 子 agent prompt 构造；
3. 实际服务端图像推理；
4. 结果视觉检查；
5. 失败重试或内部 retry/backoff；
6. artifact 写入和会话状态序列化。

### 因素 B：agy 同回合 tool call 串行

两个公开实测 issue 相互印证：

- [antigravity-cli#2284](https://github.com/google-antigravity/antigravity-cli/issues/2284)：agy 1.5.24 同回合 3 个独立 tool call，跨 MCP/server/read_file 全部 **0% overlap**；
- [antigravity-cli#1291](https://github.com/google-antigravity/antigravity-cli/issues/1291)：3 个 6 秒 sleep 在同一 model step 发出，完成时间约 7.8/14.8/22.0 秒，明确串行。

因此即使删除 prompt 中的 `never parallel`，只要仍依赖同一回合多个内置 image tool call，**也不一定并行**。真正可行路径是 subagent fan-out 或多个独立 agy 进程，但这又有一致性和限流风险，见第 5.3 节。

### 因素 C：长会话上下文、cache miss、compaction

`#1291` 还实测到：

- 部分 full-context cache miss 单调用输入可达 113k–268k tokens；
- auto-compaction 中位数约 70 秒；
- headless 固定开销约 12 秒。

你的拆层会话包含多轮图像 artifact、检查和长 prompt，理论上可能触发上下文增长/cache miss。无法在未插桩情况下断言 135s 中具体占比，但这是合理的遗漏因素。

### 因素 D：超分前置放大输入分辨率

如第 1.1 节所述，当前阈值导致几乎所有 1080p 图像被先升至约 4K。即便服务端最终输出仍是 1K，agent 也可能花费额外时间处理/描述/转换大图，并让 prompt 的像素尺寸承诺与实际能力不一致。

### 因素 E：隐藏配额、429、容量 backoff

公开 issue 显示：

- agy 图像配额独立于 `/usage` 中显示的文本模型配额；
- 付费用户也可能 2–5 次用户级图像任务就触发 429；
- 一次用户请求可能因内部重试消耗多个底层生成额度；
- `generate_image` schema 公开 issue 中仍只有 `Prompt/ImageName/ImagePaths/AspectRatio`，没有 `image_size`、alpha、seed 等控制。

这意味着 agy 路径不仅慢，而且**延迟分布重尾、不可预测**。偶发 135s 可能只是正常情况，遇到容量/429 backoff 会更久。

### 因素 F：没有有效产物 QA，降低的是“有效吞吐”

严格说这不增加单次 wall-clock 时间，但会让有效产出率下降：

- 花费 9 分钟得到 opaque JPEG-like 图层；
- 花费 9 分钟得到尺寸/视角漂移图层；
- 花费 9 分钟却只有 composite 或过程图被收割。

从系统工程角度看，**无效重跑也是性能成本**。

---

# 3. 混合式本地拆层深度调研

## 3.1 这条路的核心判断

本地混合拆层不是简单地把几个 ONNX 模型串起来。它包含两个不同难度的问题：

1. **成熟问题**：深度估计、显著主体分割、背景 inpaint，都有可本地运行的模型；
2. **未完全解决的问题**：如何把单图中的物理遮挡关系转成多个语义正确、alpha 连续、像素锁定的平面。

尤其要注意：

- 深度模型输出的是连续相对深度，不是物体实例；
- BiRefNet/MODNet 输出的是显著主体/人像 matte，不知道“第几深度层”；
- 单目图里被遮挡的内容不可观测，背景可以 hallucinate，中间层被更近物体遮挡的部分更难 reconstruct；
- 简单按深度阈值切片会导致同一物体被切开、碎片孤岛、边缘双影。

因此推荐第一版不要追求“任意图像任意 3–5 层”，而是聚焦 TaoView 已经主动引导的典型构图：

> 清晰远景 + 中景 + 单个 hero subject + 可选近景框景。

对这类场景，3 层固定结构的成功率会高得多。

---

## 3.2 推荐本地混合算法

### 高层流程

```text
输入 RGB 图
 ├─ 1. 单目深度估计：DA3-SMALL / Depth Anything V2 Small
 ├─ 2. 主体 matte：BiRefNet-lite / IS-Net / MODNet
 ├─ 3. 深度直方图聚类 + 连通域分析
 │     ├─ 决定采用 3 层还是 4 层
 │     ├─ hero subject 归属中近景
 │     └─ 近景框景元素从 residual depth/component 中提取
 ├─ 4. mask 清理：
 │     ├─ 连通域过滤
 │     ├─ 小孔填补
 │     ├─ RGB-guided edge refinement / guided filter
 │     └─ winner-take-all 层间 ownership 分配
 ├─ 5. 背景 hole = union(all foreground alpha) + 轻微 dilate
 ├─ 6. LaMa inpaint 生成 opaque L1
 ├─ 7. 用 L1 对 L2+ 边缘做 alpha unmixing / color decontamination
 ├─ 8. 透明区域 RGB flood-fill，避免双线性透明色污染
 └─ 9. 输出全尺寸 RGBA 层 + scene z + QA
```

### 关键实现点

#### 深度聚类不能直接按全局 quantile 硬切

建议使用 inverse depth/disparity：

1. 先归一化到 `[0,1]`；
2. 对直方图做 1D k-means / GMM / mean-shift；
3. 用边缘加权 cost 选择 2–4 个深度带；
4. 对每个深度带做 connected components；
5. 删除面积过小、边界破碎、置信度低的碎片；
6. 主体 matte 与深度组件求 median depth，而不是逐像素生硬相交。

#### 近景框景元素

近景框景通常：

- depth 很近；
- 接触画面边缘/底部/侧边；
- 连通域面积较大；
- 与 hero subject 不重叠。

这些启发式比单纯阈值更稳定。

#### alpha ownership

同一像素不能同时在多个实体层中保持高 alpha，否则视差时会出现重影。建议：

- 近者优先；
- 主体核心区域 winner-take-all；
- 仅在 1–2px edge band 内做软过渡；
- 不做大面积跨层 alpha blending，除非明确是云雾/烟尘/水面等半透材质。

#### 透明边缘 RGB 必须处理

常见错误是只做：

```text
RGBA = original RGB + matte alpha
```

但原图边缘像素本身是：

```text
I = αF + (1−α)B
```

如果直接拿 `I` 当前景颜色，视差移动时会出现亮/暗描边。由于本地管线已经 inpaint 出背景 `B`，可以反解：

```text
F = (I − (1−α)B) / max(α, ε)
```

工程上需要：

- `ε ≈ 0.05–0.15`；
- 对低 alpha 像素限制颜色外推幅度；
- clamp 到邻域颜色范围；
- 对结果做 1px 级 smoothing；
- 透明区域的 RGB 用最近前景色 flood-fill，而不是黑色/随机色。

这一步对“视差不露边”非常关键。

---

## 3.3 深度估计模型选型

### 推荐表

| 模型 | 参数/体积 | ONNX 情况 | CPU 1080p 级耗时公开证据 | License | 适合度 |
|---|---:|---|---|---|---|
| **Depth Anything V2 Small** | 24.8M；fp32 ONNX 94.8MB；int8 约 27.3MB | 官方 README 指向 fabio-sim ONNX；HF onnx-community 有 fp16/int8/q4 | i7-14700F：fp32 275ms → dynamic int8 198.8ms（518²，第三方实测）；RTX4080 CUDA fp32 13.3ms | **Small 为 Apache-2.0**；Base/Large/Giant 为 CC-BY-NC | 最稳妥首发 |
| **Depth Anything 3 / DA3-SMALL** | HF 标注 34.3M、137MB fp32；第三方 int8 ONNX 约 37MB | 已有多个 ONNX export | M4 CPU：392² 约 280ms、504² 约 507ms；另一个压缩 export 报告 CPU 173–334ms | **Apache-2.0** | 质量更新，值得评估 |
| DA3-BASE | 0.12B | 有 ONNX 导出可能 | 更重 | Apache-2.0 | 可选质量档 |
| DA3MONO-LARGE / DA3METRIC-LARGE | 0.35B，GB 级 | 有导出 | CPU 不现实 | Apache-2.0 | 不适合默认本地包 |
| Depth Anything V2 Base/Large | 97.5M/335.3M | 有 ONNX | 更大 | **CC-BY-NC-4.0** | 商业产品排除 |

来源：

- [DepthAnything/Depth-Anything-V2](https://github.com/depthanything/depth-anything-v2)：明确 Small Apache-2.0，Base/Large/Giant CC-BY-NC；
- [fabio-sim/Depth-Anything-ONNX release](https://github.com/fabio-sim/Depth-Anything-ONNX/releases/tag/v2.0.0)：ViT-S ONNX 94.8MB，动态版本 94.5MB；
- [onnx-community/depth-anything-v2-small](https://huggingface.co/onnx-community/depth-anything-v2-small/tree/main/onnx)：int8 27.3MB、fp16 49.6MB；
- [Depth Anything V2 INT8/FP32 CPU 对比](https://yuyuyuroom.site/2026/10/25/depth-anything-v2-small-int8-int4-cpu-gpu/)：i7-14700F 275ms→198.8ms；
- [ByteDance-Seed/Depth-Anything-3](https://github.com/ByteDance-Seed/depth-anything-3)：DA3-SMALL/DA3-BASE Apache-2.0；
- [Depth-Anything-3-Onnx](https://github.com/devin-lai/Depth-Anything-3-Onnx)：M4 CPU 224/392/504/672/840² 延迟表；
- [DA3-SMALL HF](https://huggingface.co/depth-anything/DA3-SMALL)：Apache-2.0。

### 选型建议

首发建议：

- **Depth Anything V2 Small int8**：成熟、最小、license 清晰、CPU 快；
- 并行评估 **DA3-SMALL int8**：论文宣称单目深度超过 DA2，但 ONNX 生态较新。

注意：DA3-SMALL 虽然官方标 Apache-2.0，但 GitHub issue [#203](https://github.com/ByteDance-Seed/Depth-Anything-3/issues/203) 对训练数据集 license 仍有未解决问题。不是说你不能使用，而是商业发布前应让法务确认“权重 license + 训练数据条款”的风险口径。

---

## 3.4 抠图 / matting 模型选型

### 关键区分

- **MODNet**：真人肖像 matting，输出真正柔和 alpha，但只适用于人。
- **BiRefNet / IS-Net / U²-Net / InSPyReNet**：广义显著物体/二分分割，输出软概率图，常被当作 alpha，但不等同于严格物理 matting。
- **BiRefNet-matting**：显式 trimap-free matting 版本，边缘更好，但模型大、CPU 慢。
- 对视差壁纸，边缘质量比 IoU 更重要。独立实测表明 IoU 接近时，edge-band error 可能差 2–3 倍。

### 独立边缘质量证据

[BufferMint 2026 实测](https://buffermint.com/articles/remove-background-browser-models)使用 8 张合成 ground-truth 图，指标包括：

- Mask IoU；
- Boundary F（3px）；
- edge-band transparency error；
- rembg/CPU 时间。

结果摘录：

| 模型 | Mask IoU | Boundary F 3px | Edge-band error ↓ | CPU 时间 |
|---|---:|---:|---:|---:|
| U²-Net | 0.872 | 0.834 | **0.136** | 0.32s |
| IS-Net general-use | 0.987 | 0.947 | **0.057** | 0.71s |
| BiRefNet general | 0.995 | 0.990 | **0.038** | 10.3s |
| BiRefNet portrait | 0.995 | 0.989 | **0.044** | 9.4s |
| RMBG-2.0 | 0.995 | 0.991 | 0.041 | 7.8s，但 NC/需商业授权 |

该测试集只有 8 张，统计意义有限，但它测量的是视差场景真正关心的边缘指标，价值高于一般 IoU leaderboard。

### 候选模型表

| 模型 | 体积/参数 | ONNX | CPU 耗时公开证据 | License/商业性 | 判断 |
|---|---:|---|---|---|---|
| **BiRefNet_lite** | 44.4M；pth 169MB；优化 ONNX 约 181–214MB；fp16 可约 90–100MB | 官方/社区均有；native DeformConv 版本需 ORT ≥1.20 | Apple Silicon 优化 ONNX 约 1.8s/1024²；Ryzen 5 5600X ONNX 约 6.98s、PyTorch 10.9s；RTX4090 约 74ms | 作者在 issue #316 明确“codes and weights are MIT” | **质量/速度最佳平衡，首发推荐** |
| BiRefNet general | 0.2B；官方 ONNX 927.6MB | 有 | i7-10700K PyTorch 16.3s；RTX4090 95.7ms | MIT claimed | 质量好但包体/CPU成本高 |
| BiRefNet-matting | 官方 ONNX 927.6MB | 有 | i7-10700K 17.6s；RTX4090 96.2ms | MIT claimed | 可作为高质量档，不适合默认 |
| BiRefNet_HR-matting | 2048²，ONNX 1.048GB | 有 | i7-10700K 71.5s；RTX4090 315ms | MIT claimed | 仅 GPU/离线精修 |
| **IS-Net general-use** | fp32 ONNX 约 176MB；社区 q8/fp16 可更小 | rembg 官方链路成熟 | 上表 CPU 0.71s（环境偏 Apple/浏览器，不能泛化到所有 x86） | **Apache-2.0** | 速度好、license干净；边缘略逊 BiRefNet |
| **MODNet** | fp32 ONNX 25.9MB；q8 6.63MB | 官方 repo 有 ONNX export | i5-10400F 512² 约 270ms；其他 x86 测试约 180–210ms | **Apache-2.0** | 人像专用快速补充 |
| InSPyReNet SwinB | fp32 ONNX 357MB；int8 99MB；q4 71MB | 社区有 | 缺少可靠跨硬件 CPU 数据 | repo MIT，但 checkpoint license issue 仍 open；训练含 DIS5K 等 | 暂不建议商业首发 |
| BEN2 Base | 94.6M；PyTorch 363MB；int8 ONNX 约130MB | 官方/社区有 | i7-10700K CPU 8.8s；RTX4090 117ms | MIT claimed，但 teacher license 问题作者未法律确认 | 二线候选 |
| RMBG-2.0/3.0 | — | 有 | 质量好 | **CC-BY-NC；商业需 Bria 协议** | 免费分发排除，可商业授权 |

来源：

- [BiRefNet repo](https://github.com/ZhengPeng7/BiRefNet/) 和 [license issue #316](https://github.com/ZhengPeng7/BiRefNet/issues/316)；
- [BiRefNet v1 release](https://github.com/ZhengPeng7/BiRefNet/releases/tag/v1)：官方 ONNX 文件大小；
- [AssetFurnace/birefnet-lite-onnx](https://huggingface.co/AssetFurnace/birefnet-lite-onnx)：native DeformConv 优化，1024² 1.8s、4GB RAM；
- [vision.cpp benchmark](https://github.com/Acly/vision.cpp/blob/main/README.md)：BiRefNet Lite CPU ONNX 6978ms；
- [ModelsThatRun BiRefNet](https://modelsthatrun.dev/models/birefnet/)：RTX4090/i7-10700K 数据；
- [MODNet repo](https://github.com/ZHKKKe/MODNet)：Apache-2.0 覆盖 code/models/demos；
- [Xenova/modnet ONNX](https://huggingface.co/Xenova/modnet/tree/main/onnx)：25.9MB/q8 6.63MB；
- [IS-Net model page](https://withoutbg.com/models/isnet-general-use)、[Ko033 q8/fp16 conversion](https://huggingface.co/Ko033/isnet-general-use-onnx)；
- [BEN2 repo](https://github.com/PramaLLC/BEN2)、[license issue #25](https://github.com/Picsart-AI-Research/MI-GAN/issues/25)（注意这是 MI-GAN issue，不作为 BEN2 license证据；BEN2 license需单独复核）。

### License 风险特别说明

BiRefNet 作者已经明确权重也 MIT，这是有利条件；但其 general/matting 训练数据包含 DIS5K、P3M、HRSOD 等，公开 issue [#331](https://github.com/ZhengPeng7/BiRefNet/issues/331) 正在追问 DIS5K 非商业条款与商业使用的关系。类似问题也存在于 InSPyReNet、LaMa、MI-GAN 等模型。

这里要区分两层：

1. **作者是否能将权重以 MIT/Apache 发布**：通常 downstream 会依赖这个声明；
2. **训练数据集的非商业条款是否对权重/输出产生衍生限制**：法律上没有统一明确答案。

TaoView 是分发产品，建议：

- 保留全部 license 文本、copyright、模型 provenance、hash；
- 在商业发布前做一次正式法务 review；
- 若法务采取极保守口径，唯一完全干净路线是 Bria 商业授权/API，或自采/自训商业许可数据集。

---

## 3.5 视差场景的 alpha 质量 bar

这不是现有论文中统一定义的指标，以下是从 TaoView 渲染参数推导出的**工程质量 bar**，不是文献标准。

### 视差暴露量推导

`ParallaxWallpaperModels.cs:25-31` 的 4 层 Z：

```csharp
4 => new[] { 2400.0, 1600.0, 960.0, 620.0 }
```

`ParallaxCompositor.cs:256-264`：

```csharp
double depthFactor = ZReference / Math.Max(220.0, layer.Z);
double tx = -mouseX * scene.Camera.AmpX * ampScale * depthFactor;
```

medium 强度 `AmpX=44`，`ZReference=900`：

- L1 z=2400，factor=0.375；
- L4 z=620，factor≈1.452；
- 最大相对水平位移约 `44 × (1.452−0.375) ≈ 47.4px`（以 1920 宽为参考）。

high 强度 `AmpX=68` 时约 73px，尚未计入 micro-motion 和用户手动偏移。也就是说：

- inpaint 错误不是只在静止构图里隐藏；
- 边缘 1–2px 的 alpha 错误会在几十像素相对运动中被“擦亮”；
- halo 会从静止时不易察觉变成运动中的亮/暗轮廓。

### 建议 QA 阈值

| 指标 | 建议质量 bar | 说明 |
|---|---:|---|
| 尺寸一致性 | 必须完全一致 | 渲染端硬要求 |
| 零位对齐误差 | <0.25px RMS | 生成式很难保证；程序化天然满足 |
| 硬边边界定位 | 1px 内为主；3px Boundary F >0.95 | 参考 BufferMint 指标 |
| edge-band alpha MAE | <0.05，优选 <0.04 | 0.04≈10/255；BiRefNet 独立实测 0.038 |
| 主体核心 alpha | ≥250/255 | 避免主体内部半透明漏底 |
| 外部残余 alpha | 2px 外 ≤5/255 | 防止雾状残影 |
| 孤岛碎片 | 单层 <0.05–0.1% 画面面积 | 防止漂浮噪点 |
| 零位回叠 MAE | 原可见区域 <1–2/255 | 程序化应接近无损 |
| 最大位移 crescent | 无连续亮/暗描边、无重复纹理条 | 需要视觉/自动 double-metric |

结论：

- **BiRefNet 级别基本可以达标；**
- **IS-Net 是可用但边缘略危险；**
- **U²-Net/MODNet 对通用物体不建议作为主方案**，MODNet 只适合人像；
- 即便 matte 数值达标，不做颜色反混色仍会出现 halo，因此颜色净化与 matte 同等重要。

---

# 4. 背景 inpaint 替代方案调研

## 4.1 为什么视差场景的 inpaint 要求略低于普通“物体移除”

表面上看，背景板需要填补整个前景 silhouette，是大 mask inpainting，似乎很难。但视差播放时：

- 前景仍然覆盖原 silhouette 的大部分；
- 相对位移只暴露边缘一侧的 crescent/strip；
- medium 强度典型暴露宽度几十像素，而不是整个物体面积。

因此 inpaint 的全局语义不需要完美，最重要的是：

1. 边缘两侧纹理连续；
2. 强结构线（地平线、建筑边、树枝）不穿帮；
3. 不形成可识别的重复补丁；
4. 低频率颜色/光照一致。

这使得 LaMa 甚至 PatchMatch 在许多自然背景中比在普通大面积 object-removal 场景更可用。

## 4.2 候选方法对比

| 方法 | 体积/依赖 | 速度证据 | 质量 | License | 适用性 |
|---|---|---|---|---|---|
| OpenCV Telea / NS | OpenCV 自带；无模型 | 毫秒到数百毫秒 | 小划痕/薄洞好；大洞产生涂抹和模糊 | OpenCV Apache-2.0 | 可作为平滑天空/散景 fallback |
| PatchMatch / Shift-map | OpenCV contrib 或自实现 | 秒级到数十秒，取决于分辨率和迭代 | 对重复纹理（砖、草、石子）常优于扩散法；无语义，易重复碎片/错位 | OpenCV Apache；实现需复核 | 可作为纹理型 fallback |
| **MI-GAN** | ONNX pipeline 约 28MB；5.95M params | Samsung S24 Ultra CPU 约690ms/512²；桌面 ONNX 项目报告约225ms/帧；独立 PhotoCraft 测试约0.4s/crop | 论文 Places2 FID 11.83，优于 LaMa 22.0；但实际第三方试用在草坪/卵石上有条纹、色块 | MIT claimed；teacher license 有未决疑问 | 快速档候选，不建议唯一高质量方案 |
| **LaMa big-lama** | fp32 ONNX 208MB；weight-fp16 106MB；OpenCV quantized 92.6MB | Ryzen 7 8845HS 约1.6s/512 crop；PhotoCraft Ryzen 5900X 约1.6s/512 crop | 大 mask、周期结构、全局上下文显著优于 Telea；独立 benchmark 总结 FID/SSIM/PSNR 最优 | Apache-2.0 claimed；Places365 训练数据有非商业条款 caveat | **默认最佳平衡** |
| AOT-GAN | 58MB，15.2M，512² | Qualcomm 有 ONNX export | 质量一般不如 LaMa 大 mask能力 | Apache-2.0 code；权重/部署 license需复核 | 二线 |
| Moebius diffusion inpainting | 0.22B，UNet fp16 约0.91GB | 论文称 26ms/step、20 steps，但主要指 GPU；CPU 不现实 | 接近大型扩散模型 | license/商业性需复核 | 长期 GPU 质量档 |
| SD/FLUX inpaint | GB 级 | CPU 不现实 | 语义最强，但慢、重、易改写未遮罩区域 | 各模型不同 | 不适合默认本地桌面管线 |

来源：

- [Carve/LaMa-ONNX](https://huggingface.co/Carve/LaMa-ONNX)：fp32 208MB、固定512²、opset17；
- [ipsilondev/lama-onnx](https://huggingface.co/ipsilondev/lama-onnx)：weight-only fp16 106MB；
- [gumka/lama-onnx](https://huggingface.co/gumka/lama-onnx)：Ryzen 7 8845HS CPU 约1.6s/erase；
- [opencv/inpainting_lama](https://huggingface.co/opencv/inpainting_lama)：92.6MB Apache-licensed OpenCV Zoo 文件；
- [MI-GAN repo](https://github.com/Picsart-AI-Research/MI-GAN) 与 ICCV 2023 paper：5.95M、11.19 GFLOPS、Places2 FID 11.83；
- [PhotoCraft issue #7459](https://github.com/storytold/photocraft/issues/7459)：同一测试者实测 PatchMatch/MI-GAN/LaMa 在草、卵石等场景的视觉差异和 CPU 时间；
- [MI-GAN license issue #25](https://github.com/Picsart-AI-Research/MI-GAN/issues/25)：作者明确权重 MIT，但无法回答 NC teacher 的派生权问题；
- [LaMa license issue #366](https://github.com/advimman/lama/issues/366)：Places365 非商业条款与权重商用关系仍未被作者正式澄清。

## 4.3 经典算法是否可接受？

### 可以接受的场景

- 天空、云、雾、渐变；
- 强散景背景；
- 水面大尺度低频波纹；
- 草地/树叶等随机纹理（PatchMatch 更合适）；
- 前景位移幅度小、只暴露很窄边缘带。

### 不可接受的场景

- 地平线/建筑直线穿过被遮挡物；
- 砖墙、栏杆、窗户等强周期结构必须精确连续；
- 复杂语义区域，如人脸、手、文字、车辆局部；
- 多层遮挡，近景后面其实应该是另一个 midground 物体，而不是背景。

### 推荐策略

1. **默认 LaMa**，因为它有全局感受野且成本只有秒级；
2. Telea/NS 不必作为主方案，但可作为：
   - LaMa 不可用时的无损降级；
   -  smooth region 的快速 prefill；
3. PatchMatch 可作为纹理启发式 fallback，但不值得作为第一优先级；
4. 高质量模式才使用一次生成式 masked inpaint。

---

# 5. agy/agentic 并行生成可行性

## 5.1 当前 prompt 是主动串行

这一点非常明确：`never parallel` 是硬编码在 prompt 里的。参考项目 banana3-25d-parallax 的 README 则宣称“最多 3 路并发分批调用”。所以当前实现并没有采用参考项目的并发策略。

## 5.2 但“叫 agent 并行调用 image tool”未必有效

公开实测已经表明 agy 同回合 tool call 串行。也就是说：

```text
请在同一回合并行调用 4 次 image generation
```

很可能仍然一个接一个执行。除非新版本修复了 issue #2284；这需要以你机器上的 agy 版本和 stream-json 时间戳实测为准。

## 5.3 真正可行的三种并行方式

### 方式 1：subagent fan-out

Antigravity 官方文档确实支持异步 subagents：

- parent agent 可以 invoke 多个 subagents；
- 每个 subagent 独立会话；
- `/agents` 面板可监控；
- Dynamic Workflows 支持 `parallel()` 阶段。

参考：

- [Antigravity subagents docs](https://antigravity.google/docs/subagents/)
- [Dynamic Workflows docs](https://antigravity.google/docs/dynamic-workflows/)

理论加速：

- 3 层一次 fan-out：约 `135s + 编排开销`；
- 4 层按最多 3 并发：`ceil(4/3) × 135 ≈ 270s`；
- 5 层：同样约 270–405s，取决于第 5 层是否插队。

但风险：

1. print/headless 模式下 subagent 行为和审批继承需要实测；
2. 多并发可能触发 image model qps/quota；
3. 每层独立生成，光照、边缘、尺度和像素对齐一致性可能下降；
4. 当前 agy image tool 未必能真正输出所需的 full-canvas RGBA。

### 方式 2：TaoView 启动多个独立 agy 进程

这比依赖 agent 内部调度更可控：

```text
process 1: 生成 L1
process 2: 生成 L2
process 3: 生成 L3
process 4 queued...
```

优点：

- 并行度完全由 TaoView 控制；
- 每个进程独立 brain conversation，harvest 边界更清楚；
- 可以做 per-layer timeout/retry。

缺点：

- 每个进程有 headless/agent startup 开销；
- 更容易触发账号级 qps/quota；
- 独立会话没有共享上下文，层间风格/几何一致性更差；
- 生成模型本身随机性会放大 pixel-lock 风险。

**结论：可以作为实验功能，但不建议成为默认质量路径。**

### 方式 3：绕开 agy，直接 Gemini API 并发/单请求拆层

这是更工程化的方式。官方 Nano Banana 3 文档明确支持：

- native alpha transparency；
- object segmentation；
- raster layer decomposition，单请求 3–6 层；
- 1K/2K/4K/8K；
- custom dimensions；
- soft/binary mask editing。

关键官方信息：

- [Nano Banana image generation docs](https://aistudio.google.com/docs/image-generation)：layer decomposition 单请求返回 3–6 个 full-canvas raster PNG layers；复杂拆分可能数分钟，timeout 至少 300s；
- [Nano Banana 3 model docs](https://aistudio.google.com/docs/models/gemini-nano-banana-3)：输入 131,072 tokens，输出 65,536 tokens；
- [pricing](https://aistudio.google.com/docs/pricing)：1K 图 $0.0336，2K $0.0504，4K $0.113；多层每层单独计费；
- [Cloud multi-layer billing](https://docs.cloud.google.com/gemini/platform/models/gemini/nano-banana-3)：4 层 2K = `4 × 1680 = 6720` output image tokens；
- [transparent images/layers guide](https://docs.cloud.google.com/gemini/platform/models/capabilities/transparent-images)：明确 alpha/background/mime 组合。

### 直接 API 的质量注意点

官方文档也提示：

> Layer 0 是整幅重新生成的 background plate，未被移除区域也可能发生像素漂移；若必须保持 untouched pixels byte-exact，应保留原图并只在被移除区域 blending Layer 0。

这对 TaoView 非常重要。即使直接 API，也不能盲信“pixel-locked”。正确做法是：

- 对 L1：只在 foreground hole 内使用模型 inpaint，未遮罩区域保留原图像素；
- 对 L2+：验证画布尺寸、alpha bbox、透明比例和 recomposite；
- 如果模型重绘主体纹理，必要时优先使用原图 RGB + 模型 alpha/segmentation，而不是直接使用生成 RGB。

---

# 6. 层数裁剪：3 层 vs 4–5 层

## 6.1 时间收益是确定且线性的

在串行架构中：

| 层数 N | 理论拆层时间 | 相比 4 层 |
|---:|---:|---:|
| 3 | 405s = 6.75min | **省 135s，快 25%** |
| 4 | 540s = 9min | 基准 |
| 5 | 675s = 11.25min | 慢 25% |

没有任何其他路径能像减少层数这样确定地节省时间。

## 6.2 视觉损失评估

没有针对桌面壁纸 mouse-parallax 的权威 public benchmark。以下是基于视觉机制的分析，应标注为**推断**：

### 3 层已经足够的情况

- 远景/中景对比弱；
- 只有一个 hero subject；
- 近景框景不存在或不重要；
- 用户选择 low/medium 强度；
- 壁纸以氛围、光影、景深为主，而不是复杂多物体场景。

此时第 4 层往往只贡献少量近景移动，边际收益低。

### 4 层明显更好的情况

- 有明确 near framing prop（树枝、窗框、栏杆、花草）；
- hero 与 midground 之间距离大；
- high 强度视差；
- 用户会主动交互观察深度。

### 5 层的边际收益

第 5 层通常是 floating particles、小物件、极近景元素。它们能增加“空气感”，但：

- 面积小；
- 对主视觉不是必需；
- 生成失败/边缘噪声反而更明显；
- 串行成本固定 +135s。

### 推荐

- Fast mode：固定 3 层；
- Balanced mode：最多 4 层；
- Quality mode：允许 4–5 层；
- 不让 agent 自由决定 5 层作为默认，因为一层成本太高。

更进一步，深度感并不只取决于层数。Z 间距、背景 blur、micro-motion、近景遮挡和 mouse amplitude 对感知的贡献可能大于“第 5 块小碎片”。在 3 层中合理拉开 z，往往比 5 层挤在一起更立体。

---

# 7. 其他重要提速路径

## 7.1 “本地切层 + 仅一次生成式 inpaint”

这是我认为最值得优先做的混合云路径。

### 流程

1. 本地 Depth + Matting 秒级生成 L2+ alpha；
2. 生成 foreground union mask；
3. 只调用一次 Nano Banana / agy inpaint L1；
4. 本地合成和 QA。

### 时间估算

| 步骤 | 时间 |
|---|---:|
| 本地切层 | 5–20s |
| 一次 agy inpaint | ~135s（按现有实测） |
| 合计 | **140–155s ≈ 2.3–2.6min** |
| 相比 4 层串行 540s | **约 3.5–3.9× 加速** |

如果改用直接 Gemini masked-edit API，单次延迟可能低于 agy 的 135s，但缺乏公开权威数据，不能承诺。即使保守按 60–135s 计，总耗时也在 **1.1–2.6min**。

### 质量优势

- L2+ 像素来自原图，完全 pixel-locked；
- 云端只做它最擅长的语义 hallucination；
- 未遮罩背景可以强制保留原图，避免整幅重绘漂移。

这是速度、质量、工程量三者最平衡的中间方案。

---

## 7.2 Nano object segmentation + 本地 inpaint

Nano Banana 3 官方支持 object segmentation：

- single-object、multi-object、visual-markup cutouts；
- cutout 可保持 original canvas placement；
- fal 的 schema 显示 `objects` 最多 10 个、`placement=original`、resolution 默认 2K。

潜在流程：

```text
一次 segmentation 请求 → 多个 original-position RGBA object cutouts
本地深度/顺序判断 → z 排序
本地 LaMa inpaint → L1
```

优点：

- 比完整 layer decomposition 更可控；
- 多 object 可一次请求；
- 本地 inpaint降低成本和延迟。

不确定性：

- segmentation 输出是否严格不重绘 object 像素，需要实测；
- 多对象返回是否每个都单独计费；
- 复杂场景 object 选择仍需深度/语义规划；
- 公开延迟数据不足。

这是中期值得做 POC 的路径，但不宜在验证前替代本地方案。

---

## 7.3 超分策略重排

当前“先超分再拆层”不一定最优。

### 方案 A：直接以目标分辨率生成/编辑

如果使用 Nano API，直接请求 1920×1080 或 2K tier，通常比：

```text
1K 生成 → 本地 Real-ESRGAN → 高分辨率编辑
```

更简单，且总耗时可能更低。2K 相比 1K 每张成本只多约 `$0.0168`，而本地 Real-ESRGAN 要 1–3 分钟。

### 方案 B：低分辨率拆层，再高分辨率重建

理论上可以减少服务端编辑成本，但存在问题：

- N 个层都要超分，本地成本乘以 N；
- alpha 不能简单用同一 RGB 超分模型处理，需独立 upscale 并保持边缘一致；
- 低分辨率 matte 边缘误差在放大后更明显；
- 并行多个 Real-ESRGAN 进程会抢 GPU/内存。

因此不推荐作为主路径。更合理的是：

- 文本生图阶段用 1K 草图快速预览；
- 用户确认后直接生成/请求 2K final；
- 或本地混合拆层后用轻量超分只做最终显示 enhancement，而不是把高分辨率作为生成前提。

### 立即可改的策略

普通 1080p 不应该无条件 2× 超分到 4K。建议至少改成：

- 短边 <900 或 <1080 才启用；
- 或提供“速度优先：跳过超分”；
- 或把超分移到拆层之后且只对最终使用分辨率需要的层执行。

---

## 7.4 本地 dense-depth / soft-layer 渲染架构

长期来看，离散 RGBA 平面并不是唯一方案。学术界单图 3D photography 已经证明：

- depth map + Layered Depth Image；
- soft layering；
- depth-aware inpainting；
- mesh/point/continuous warp；

可以生成比硬切层更细腻的视差。

关键文献：

- [3D Photography using Context-aware Layered Depth Inpainting, CVPR 2020](https://arxiv.org/html/2004.04727v3)：RGB-D → LDI，遮挡区域同时 hallucinate color+depth；
- [SLIDE, ICCV 2021](https://doi.org/10.1109/iccv48922.2021.01229)：soft layering 改善头发等细节，且只需单次前向生成 layered representation；
- [vt-vl-lab/3d-photo-inpainting](https://github.com/vt-vl-lab/3d-photo-inpainting/)：MIT，但依赖链中有老 MiDaS/NC 组件，不能直接照搬到商业产品；
- [3D Ken Burns](https://github.com/sniklaus/3d-ken-burns)：CC BY-NC-SA，商业不可用，只能作为方法参考。

对 TaoView 的启示不是直接引入这些老代码，而是：

1. 用 DA3/DA2 生成 depth；
2. 保留 2–3 个显式 occlusion layers；
3. 在每个 layer 内用 depth 调整位移，而不是全层统一 Z；
4. 或在 CPU compositor 中增加 per-pixel depthFactor LUT。

这可以用 3 层模拟接近 5 层的连续深度，降低层数需求。实现复杂度高，是长期方向。

---

# 8. .NET 8 集成方式评估

## 8.1 Microsoft.ML.OnnxRuntime 是最合适主路径

当前 `src/TaoView/TaoView.csproj`：

```xml
<TargetFramework>net8.0-windows</TargetFramework>
<RuntimeIdentifier>win-x64</RuntimeIdentifier>
```

ONNX Runtime：

- `Microsoft.ML.OnnxRuntime` target .NET Standard 2.0，兼容 .NET 8；
- CPU provider 开箱即用；
- MIT license；
- 官方 NuGet 虽因全平台 runtime 很大，但 win-x64 publish 只会携带对应 native runtime 子集；
- session 创建成本高，应按 model 单例缓存，不能每张图重新初始化。

官方文档：[C# ONNX Runtime](https://onnxruntime.ai/docs/get-started/with-csharp.html)。

## 8.2 GPU/DirectML/WinML

- `Microsoft.ML.OnnxRuntime.DirectML` 支持 Windows 厂商无关 GPU；
- 但 DirectML 已进入 sustained engineering，微软现在推荐 Windows ML；
- Windows ML 自包含 runtime 约 41MB：`onnxruntime.dll ~20MB + DirectML.dll ~20MB + API ~1MB`；
- DirectML opset 支持到 20，且官方明确 **DeformConv 不支持/限制**。这对 BiRefNet 很关键：
  - native DeformConv export 在 CPU ORT 很快；
  - DirectML 可能不能完整 offload；
  - legacy GridSample export 兼容性好但内存/速度差。

建议策略：

1. 第一阶段只做 CPU ORT，避免硬件矩阵；
2. 第二阶段评估 WinML/Windows 11 24H2+；
3. 对 depth/LaMa 这类普通 conv/transformer，GPU offload 成功率高；
4. 对 BiRefNet，必须实测 DeformConv 节点是否全部落在 GPU，否则 CPU fallback 拷贝可能反而更慢；
5. 不建议 CUDA 作为默认 consumer 路径，因为 NVIDIA-only、驱动和 runtime 依赖大。

## 8.3 不建议的路线

- 引入 Python embedded/runtime：安装体积、启动、杀毒、升级维护成本高；
- OpenCvSharp 仅为 inpaint 引入完整 OpenCV：可以做，但如果 LaMa 已经走 ORT，Telea/NS 可自己实现或后续再引入；
- ONNX Runtime GenAI：这里是传统 vision ONNX，不需要 GenAI API。

---

# 9. 路径对比总表

以下时间是**估算/推算**，不是实测承诺。基准是拖入一张 1080p 图、4 层、不含文生图。

| 路径 | 预期拆层耗时 | 加速比 vs 540s | 实现复杂度 | 质量风险 | 依赖/成本 |
|---|---:|---:|---|---|---|
| 现状 agy 串行 | 540s | 1× | 已有 | 中：生成漂移/alpha不可控 | agy 登录/隐藏配额 |
| 仅裁到 3 层 | 405s | 1.33× | 极低 | 场景依赖 | 无 |
| agy 最多 3 并发 fan-out | 135–300s | 1.8–4× 理论 | 中 | 中高：独立生成不一致、429 | agy subagent/print 实测 |
| 直接 Nano API 单请求拆层 | 180–300s 估算；官方称可能数分钟 | 1.8–3× | 中 | 中：仍需 QA，但 alpha/分辨率可控 | Gemini API key；4层2K约 $0.20+thinking/input |
| 本地 Depth+Matting+LaMa | CPU 6–20s；低端20–40s；GPU 2–6s | 27–90× CPU，更高 GPU | 高 | 中高：语义遮挡/多物体 | 150–300MB模型，ORT |
| 本地切层 + 一次云端 inpaint | 140–155s 按 agy；直接API可能更低 | 3.5–4× | 中高 | 中低：层像素锁定，inpaint语义好 | 本地模型 + 一次云调用 |
| Nano segmentation + 本地 inpaint | 60–180s 粗略估算，不确定性高 | 3–9× | 中 | 中：对象选择和像素保真待验证 | Gemini API |
| 低分辨率生成再超分 | 可能节省服务端时间，但本地 N 层超分抵消 | 不确定 | 中 | 中高：边缘/alpha放大缺陷 | Real-ESRGAN |
| dense-depth/LDI 渲染 | authoring 可能 <20s | 27×+ | 很高 | 研究/工程风险 | 新渲染架构 |

---

# 10. 分阶段推荐方案

## 阶段 0：立即做，主要是止血和测量（0–2 周）

### 0.1 修正超时和流程预期

当前 `TotalCraftTimeoutMs=12min` 与实际不符。建议：

- fast/quality mode 分开；
- fast 模式最多 3 层；
- quality 模式允许 4 层，并将总 timeout 提到至少 15–18min，或者明确提示可能失败；
- 不要让 decompose timeout 大于 total timeout 形成逻辑冲突。

### 0.2 增加产物 QA

至少验证：

1. 每层尺寸完全一致；
2. PNG 有 alpha 通道；
3. L1 alpha 近乎全 opaque；
4. L2+ 存在真实透明区域；
5. 每层 alpha coverage 在合理范围；
6. 零位回叠误差；
7. 不允许把 harvest 到的 composite/process image 自动当 layer。

这一步不直接提速，但能减少无效 9 分钟。

### 0.3 重新评估超分阈值

不建议普通 1920×1080 输入默认先升到 4K。至少：

- 速度模式跳过；
- 仅当短边显著低于显示需求时才超分；
- 或拆层后再决定是否需要增强。

### 0.4 接入 stream-json 诊断

当前只拿最终 stdout，无法知道 135 秒内部结构。agy 官方支持：

```text
--output-format stream-json
```

应记录：

- image-generator subagent 启动/结束；
- generate_image tool 实际调用次数；
- 每次调用 start/end；
- retry 次数；
- token/cache/compaction 事件；
- 429/backoff。

注意当前 `MaxStdoutBytes=65_536` 可能不够长会话 stream-json，需要文件日志或更高上限。

### 0.5 做受控并行实验，但不要直接上线

实验矩阵：

| 实验 | 目的 |
|---|---|
| 同一 agent prompt 要求并行 | 验证 agy 当前版本是否仍串行 |
| subagent fan-out | 验证 print mode 是否可行、权限是否继承 |
| 2–3 个独立 agy process | 测量真实 overlap 和 429 |
| max concurrency 1/2/3 | 找到不触发限流的阈值 |

只有 stream-json 证明 overlap，才能把并行作为产品路径。

---

## 阶段 1：云端直接 API fast-follow（1–3 周）

实现 Gemini Nano Banana 3 direct provider，作为 agy 的替代/高级路径。

### 推荐功能

1. 单请求 raster layer decomposition；
2. exact aspect ratio/custom dimensions；
3. `mime_type=image/png`；
4. background auto；
5. high thinking 用于 tight registration；
6. client timeout ≥300s；
7. 输出层按 z-order保存；
8. L1 未遮罩区域用原图修复，避免整幅漂移；
9. 四层 2K 成本约 $0.20 的价格提示。

### 预期效果

| 场景 | 当前 | 直接 API 估算 |
|---|---:|---:|
| 拖图拆 4 层 | 9min | 3–5min |
| 拖图拆 3 层 | 6.75min | 2.5–4min |
| 文生图 + 拆层 | 10–14min | 4–7min，取决于生图速度 |

不确定性：官方只说“complex multi-layer splits can take several minutes”，没有权威 latency percentile；以上是根据 timeout≥300s 和消除 agent编排后的保守估算。

---

## 阶段 2：本地快速拆层模式（3–6 周 POC + 产品化）

### 首发模型组合

#### 速度/体积平衡版

| 模块 | 推荐 |
|---|---|
| Depth | Depth Anything V2 Small int8，27.3MB |
| Matting | BiRefNet-lite fp16/native DeformConv，约90–181MB；或 IS-Net q8 作为 fallback |
| Inpaint | OpenCV LaMa quantized 92.6MB 或 weight-fp16 LaMa 106MB |
| Runtime | Microsoft.ML.OnnxRuntime CPU |
| 总下载量 | 约 170–300MB，按需下载 |

如果包体敏感，可先做：

- DA2 Small int8 27MB；
- IS-Net q8 约46MB；
- OpenCV LaMa 92.6MB；
- 总计约166MB。

如果边缘质量优先，用 BiRefNet-lite 替换 IS-Net。

### 首发场景约束

只承诺：

- 背景 + hero subject + optional near frame；
- 默认 3 层；
- 输入主体清晰；
- 复杂多主体场景建议云端精修。

### 目标耗时

| 硬件 | 目标 |
|---|---:|
| 现代 6–8 核 CPU | 6–15s |
| 低端 4 核 CPU | 20–40s |
| DirectML/WinML 可用 | 2–6s 目标，不作为首版承诺 |

### 产品形态

强烈建议做成：

1. **本地草稿秒级完成并允许预览/应用；**
2. **后台可选云端 inpaint/语义精修；**
3. **精修完成后无缝替换库内版本。**

这样即使本地拆层只有 80% 成功率，用户体验也从“等 9 分钟才知道结果”变为“10 秒先看到可用效果”。

---

## 阶段 3：混合云 inpaint（可与阶段2并行）

实现：

```text
本地切层 → union mask → 一次 Nano masked inpaint → 高质量 L1
```

优先级甚至可高于完整 direct layer decomposition，因为它：

- 保留本地像素锁定；
- 避免 N 次生成；
- 云端只做最不可替代的 hallucination；
- 比完全本地 LaMa 更擅长复杂语义背景。

预期：

| 方案 | 端到端拆层 |
|---|---:|
| agy 串行 4 层 | ~540s |
| 本地切层 + agy 一次 inpaint | ~145s |
| 本地切层 + direct masked inpaint | 可能 30–120s，需实测 |
| 全本地 LaMa | 6–20s |

---

## 阶段 4：长期渲染架构演进（2–4 个月研究）

方向：

1. scene.json 增加 depth map；
2. 每层内部 depth-aware displacement；
3. soft edge layer ownership；
4. LDI/color+depth inpainting；
5. 低层数模拟连续景深；
6. 可选 mesh/point splatting 渲染。

这将减少“必须 5 层才立体”的压力，并改善头发、烟雾、树叶等传统硬切层弱项。

---

# 11. 端到端耗时对比表

## 11.1 拖入 1080p 图、不启用文生图

| 方案 | 超分 | 拆层机制 | 预计总耗时 | 备注 |
|---|---|---|---:|---|
| 现状 4 层 agy | 开启 60–180s | 540s | **10–12min** | 接近/超过总 timeout |
| 现状 4 层 agy | 关闭 | 540s | **~9min** | 用户实测一致 |
| 现状 3 层 agy | 关闭 | 405s | **~6.8min** | 确定节省 25% |
| agy 3并发 4层 | 关闭 | 270–300s 理论 | **4.5–5min** | 限流/一致性风险 |
| Nano direct decomposition | 不需要本地 SR | 180–300s估算 | **3–5min** | 官方称复杂拆分可数分钟 |
| 本地切层 + agy 1次 inpaint | 不需要 | 10s + 135s | **~2.4min** | 推荐的混合云 |
| 全本地 hybrid | 不需要 | 6–20s | **<0.5min** | 首选长期体验 |
| 全本地 low-end | 不需要 | 20–40s | **<1min** | 仍远快于现状 |

## 11.2 文本生成 + 拆层

| 方案 | 组成 | 预计总耗时 |
|---|---|---:|
| 当前 agy 生图 + SR + 4层拆层 | 135 + 60–180 + 540 | **12.25–14.25min** |
| 当前 agy 生图 + 3层拆层、无SR | 135 + 405 | **9min** |
| agy 生图 + 本地 hybrid 拆层 | 135 + 6–20 | **2.35–2.6min** |
| direct API 生图 + direct decomposition | 生图不确定 + 180–300 | **约4–7min，需实测** |
| direct API 生图 + 本地 hybrid | 生图不确定 + 6–20 | **可能 <1–2min，但无公开 latency 数据，不能承诺** |

---

# 12. 最终推荐排序

## 推荐 1：产品架构上采用“双速 pipeline”

**Fast path：**

```text
本地 depth + matting + LaMa → 3层草稿 → 秒级预览
```

**Quality path：**

```text
可选后台 Nano inpaint / decomposition 精修
```

这是最能解决用户体验问题的方案。用户不再把“生成壁纸”理解为一个 10 分钟黑盒，而是 10 秒内得到反馈。

## 推荐 2：立即停止把 agy agentic 拆层作为唯一路径

原因：

- 隐藏配额；
- 1K cap；
- 无 alpha/resolution/seed控制；
- tool 串行；
- image-generator retry 不透明；
- harvest 机制脆弱；
- 产物缺乏硬 QA。

它可作为 fallback，但不应是唯一生产路径。

## 推荐 3：云端路径优先“单请求 API”而非“多 agent 并发”

直接 Gemini API 的确定性、输出契约、分辨率、alpha、计费、timeout 都比 agy 好。即使成本付费，也比订阅登录状态下的隐藏限流更适合商业产品。

## 推荐 4：本地模型首发组合

- Depth Anything V2 Small int8；
- BiRefNet-lite，fallback IS-Net；
- OpenCV quantized LaMa；
- Microsoft.ML.OnnxRuntime CPU；
- 后续再评估 WinML。

## 推荐 5：不要投入过多精力做 agy 内部并行

并行确实可能把 4 层从 540s 降到约 270s，但：

- 无法解决生成一致性和 alpha QA；
- 更容易触发配额；
- 依赖 agy 未稳定行为；
- 上限仍受 135s/层制约。

它值得作为一周以内实验，不值得作为长期架构核心。

---

# 13. 建议的实证验收计划

在正式投入前，建议做一个小型 benchmark set，而不是凭感觉选型：

## 测试集

至少 30 张图：

- 5 张人像；
- 5 张动漫/插画；
- 5 张风景；
- 5 张室内；
- 5 张复杂多物体；
- 5 张近景框景明显。

## 指标

1. 端到端耗时；
2. 深度/matting/inpaint 分阶段耗时；
3. alpha edge-band error（用合成 ground truth 小幅集）；
4. 零位回叠 MAE/PSNR；
5. 最大位移下的 crescent artifact 人工评分；
6. 失败率：无主体、主体缺失、mask 碎片化、inpaint 穿帮；
7. 商业 license 检查表。

## 通过标准建议

- 本地 fast path p50 <15s，p90 <30s；
- 70% 典型壁纸场景无需人工干预；
- 复杂场景能自动检测低置信度并提示“建议云端精修”；
- 零位回叠误差接近无损；
- 中等强度 mouse parallax 下无明显连续 halo。

---

# 14. 最重要的不确定性清单

1. **agy 135 秒内部构成未拆分**：必须用 stream-json 才能知道多少是生成、多少是子 agent/重试/上下文。
2. **Nano direct decomposition 延迟没有权威 benchmark**：官方只说复杂任务可数分钟并建议 timeout ≥300s。
3. **BiRefNet-lite 的边缘质量与 full BiRefNet 的差距**：公开独立 edge-band 测试主要测 full/general，lite 需要自测。
4. **深度切层成功率高度依赖场景**：特别是插画、反射、透明材质、多主体、云雾。
5. **模型权重 license 与训练数据 license 的衍生关系存在法律灰区**：MIT/Apache 声明是有利条件，但不能替代法务意见。
6. **DirectML/WinML 对 BiRefNet DeformConv 的加速效果必须实测**：官方 DirectML 文档明确 DeformConv 支持有限。
7. **中间层被遮挡表面的 alpha reconstruct 是本地方法最大理论缺口**：LaMa 能补 RGB，但不能自然知道被遮住物体的完整 alpha 形状。

---

## 最终一句话结论

**如果目标是把“拆层”从 9 分钟变成秒级，唯一数量级正确的方向是本地程序化深度/抠图/LaMa；如果目标是保持最强语义质量，云端生成应缩减为一次 inpaint 或一次 direct decomposition，而不是每层一次 agentic 生成。**  
对 TaoView 这种桌面分发产品，最佳路线不是单纯替换模型，而是重构为“本地秒级草稿 + 可选云端精修 + 严格 alpha/回叠 QA”的双速架构。