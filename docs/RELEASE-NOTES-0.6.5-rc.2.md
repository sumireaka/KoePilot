# AirCue for Windows `v0.6.5-rc.2`

基于 [YuyanYYt/AirCue](https://github.com/YuyanYYt/AirCue)（Apache-2.0）的 Windows x64 原生便携发布候选版，采用 **.NET Framework 4.8 + WPF + Win32 + Windows UI Automation + WebView2 + 共享 Rust 安全内核**，Windows 10/11 免装额外运行时，解压即用。

## 主要亮点

### 1. 完整同步 macOS `v0.6.1–v0.6.5` 核心安全与视觉追踪能力
- **Rust 安全内核同步至 `v0.6.5`（`d49bc4f`）**：两层不可逆标签守卫与 Unicode 零宽/变体规避清洗、5 款 GPU 终端识别、单键（`a-z`/`0-9`/标点/`shift+*`）与 DOM 按键别名、`hold_ms`（25–2500ms）长按、`follow` 视觉追踪动作以及可执行校验错误。
- **坐标系与抓帧精度**：14px ViT 截图对齐；设置页支持 0–1000 归一化 / 图像像素坐标系（兼容 Qwen `[x,y]`/`box` 解包）；窗口绑定每步红十字准星离屏标注。
- **起声时间轴与多模态支持**：`LocalPCMOnsetTracker` 零 RTT 本地起声检测 + `VoiceOnsetSceneTimeline` 纯内存去重关键帧时间轴（锁屏与密码管理器即时清零，临时附帧不污染 KV 前缀）；支持 DeepSeek V4+ 多模态分类。
- **输入门控、算术核验与进度守卫**：`TextInputGate` 正向可编辑与数字键盘校验、P0 确定性本机 `ArithmeticVerificationGuard` 算术核验、`ProgressGuard` + `FastBurstCycleDetector` 3 步画面回弹检测、`OutputTokenBudget`（1024→4096→8192 自动升级）、四步受限流式 `ActionBatch`。
- **零 AX 不透明应用保护（R2）**：四级 `AXSurfaceCapability`、1:1 像素 `VisualCaretDetector`（含等亮度绿色光标、闪烁、占位符淡出、空心聚焦框与三遍 1D 分隔线裁剪）、严格草稿/发送分离与 90s 跨轮防重发账本。
- **实时视觉追踪与低延迟语音流**：通用 `VisualTargetTracker`（20Hz 所有者隔离闭环控制）、0ms 流式语义松手、软/硬暂停双态 `LiveDispatchGate`、ASR 早切分、悬空条件合并与多字纠错守卫。

### 2. 目标驱动自主决策推理与视觉复核（`rc.2` 新增）
- **不依赖逐步指令**：直接表达结果型或模糊场景目标（如「把系统托盘时间显示秒数」「帮我查下周末去滑雪泡温泉的天气和注意事项」「把下载目录里的发票按月份归档」），主控规划与单脑自主恢复会自行选择可逆路径、多标签调研与受阻换路。
- **可逆准备 + 凭据/API Key 强门控**：新增 `ApiAccess` 凭据与 API Key 识别守卫，长期记忆自动拒绝写入 API Key、银行卡号及长混合凭据；涉及登录、创建/复制 API Key、预订、付款、外发、删除时先做好可逆准备，再于敏感门控停下交由本人确认。
- **误点红圈局部放大（`PressedCrop`）**：点击未引发预期界面变化时，下一轮自动附带红圈中心放大图（不污染 KV 前缀）辅助自纠偏。
- **并发小目标精定位（`SecondLookVoter`）**：极窄/密集控件支持并发局部放大投票（含 `not_here` 防提前短路与防伪共识修复，两票一致即早停）。
- **右上角结论浮卡与关键区域高亮（`SummaryCardOverlay`）**：多源调研与待确认结论可在屏幕右上角展示暗色半透明要点浮卡（可选黄色高亮框），不抢焦点、排除截屏。

### 3. Windows 既有特色能力完整保留
- 3D-Speaker CAM++ 本机声纹验证（标准/宽松两档）、百炼独立普通话 ASR 与麦克风优先防串音；
- 非独占指针租借与低级键鼠接管钩子、Esc 急停、锁屏/休眠自动中止；
- 费用账本与每日/总预算控制、DPAPI 本地加密配置与最近任务历史、开机自启与安装/卸载脚本。

## 下载与安装

1. 下载下方 **`AirCue-Windows-0.6.5-rc.2-x64.zip`**（或 `AirCue-Windows-x64.zip`），右键**全部解压缩**到独立目录。
2. 双击运行 `AirCue.exe`（若弹出 SmartScreen 提示，点「更多信息 → 仍要运行」；本候选版暂未做 Authenticode 代码签名）。
3. 可选：在解压目录运行 `powershell -ExecutionPolicy Bypass -File .\install.ps1` 安装到 `%LOCALAPPDATA%\Programs\AirCue` 并创建开始菜单快捷方式（加 `-StartWithWindows` 可设开机自启）。

## 自动化验证记录

- Rust 安全内核：`cargo test` **20/20 passed**
- C# 5 / .NET Framework 4.8 编译：**0 警告、0 错误**
- Node 麦克风门控测试（16 / 44.1 / 48 kHz）：**3/3 passed**
- .NET 全量离线单测（含 `MacParityV065Tests`、`AutonomousReasoningTests`、`DualBrainTests`、`CostLedgerTests`、`PointerLeaseTests` 等）：**全部通过**
- WPF 集成环回测试：`--panel-test`、`--horizon-test`、`--steer-test`、`--rtc-test`：**全部通过**

> 说明：本版为发布候选版（未签名），真实云端百炼 WebRTC 视频通话、双屏混合 DPI 缩放与真实微信/QQ 客户端草稿发送建议先在无敏感数据窗口试用。

## SHA-256 校验值

| 文件 | SHA-256 |
| --- | --- |
| `AirCue-Windows-0.6.5-rc.2-x64.zip` (`AirCue-Windows-x64.zip`) | `ff6cc39646910f88355fb62b9415e0a1b23003e9b02cddc64cf1715668354bbe` |
| `AirCue.exe` | `6432170d500a075706742e941778db39b0e1129dc9a9026132fc9715446a0d89` |
| `cptdive_core.dll` | `fd082c209fa4198fa7af2f696b643b48a257851d6e839a39397697c307880df8` |

## 开源协议

基于 [YuyanYYt/AirCue](https://github.com/YuyanYYt/AirCue)，遵循 **Apache-2.0** 协议；随包附带 `LICENSE`、`SayHand-LICENSE.txt`、`Speaker-NOTICES.txt` 与 WebView2 许可声明。
