# AirCue Windows vs macOS v0.6.1–v0.6.5 移植对齐清单

> Windows 0.6.5-rc.1 的验收范围见 [候选版记录](Windows-0.6.5-rc.1.md)。下表按上游功能组织，涵盖移植的算法和本机实现。真实账号、双屏与外部聊天客户端仍待验证。
>
> 语音暂停始于本机识别到起声。已交给 Windows 的输入无法撤回，松手和旧动作取消受音频分帧、设备及系统调度影响。关键帧回看只复用已开启的实时看屏预览，110/280/650 毫秒为算法参数。实际采样受预览频率和隐私检查限制。

> 对齐基线：上游 `YuyanYYt/AirCue` `origin/main` 从 `v0.6.0`（`f2ec80c`）推进至 `v0.6.5`（`d49bc4f`）的 6 次主要更新。
> 目标工程：Windows x64 原生移植（`Windows/`，C# 5 / .NET Framework 4.8 / WPF）+ 共享 Rust 安全内核（`Core/`）。

---

## 1. 上游 macOS `v0.6.1`–`v0.6.5` 更新摘要与移植状态

| 上游版本 / 提交 | 核心特性 | Windows 移植状态 | 对应实现文件 |
| --- | --- | --- | --- |
| **v0.6.1** (`c028d70`) | 三层键盘优先漏斗（Layer 1 本机快捷键 / Layer 2 `KeyboardSafe` 15 组高危热键屏蔽 / Layer 3 视觉执行）；`ActionBatch` 4 步 TAB 表单流（5 重焦点/密码框校验）；`ignore_ambient` 环境杂音丢弃工具；模型无关坐标解包（Qwen `[x,y]`/`box`/`bbox`） | ✅ 已移植 | `LiveSpeechFlow.cs`, `ActionBatch.cs`, `BatchGuard.cs`, `LiveTaskState.cs`, `Vision.cs`, `VoiceRouting.cs` |
| **v0.6.2** (`81beecd`) | 14px ViT 对齐截图（≤1.2% 宽高比误差）；通用 `CoordinateSpace` 坐标系选择器（归一化 0–1000 / 图像像素 +40px 容差，含持久化与 KV 签名隔离）；共享 KV `reasoning_effort="low"` 反思 + 7 秒冷却；反盲目确认规则；窗口绑定每步红十字准星离屏标注；Rust + C# 两层不可逆标签守卫与 Unicode 零宽/变体规避清洗；`AudioInputGuardPolicy`（1.25s 打字抑制 + 80ms 合成按键豁免 + 锁屏暂停）；15 秒窗口限定复述滚动快路径 | ✅ 已移植 | `Desktop.cs`, `WgcCapture.cs`, `Preferences.cs`, `Panel.xaml`, `PanelController.cs`, `SharedVisionKVSession.cs`, `OutputTokenBudget.cs`, `PostBurstReflection.cs`, `LiveSpeechFlow.cs`, `InputHook.cs`, `Core/src/lib.rs` |
| **v0.6.3** (`8bbbeb3`) + `b8620da` | `LocalPCMOnsetTracker` 零 RTT 本地起声检测（2 帧防抖 + 300ms 静音复位）；`VoiceOnsetSceneTimeline` 纯内存去重关键帧环缓冲（冻结参考亮度慢漂检测、第 2 帧刷新、110/280/650ms 三档自适应采样、起声对齐回溯、密码管理器/锁屏即时清零）；`SharedVisionKVSession` 临时 `extraImageLabels` 附加不污染 KV 前缀；DeepSeek V4+ 多模态视觉分类 | ✅ 已移植 | `VoiceOnsetTimeline.cs`, `SharedVisionKVSession.cs`, `Vision.cs`, `DualBrain.cs`, `PanelController.cs` |
| **Wave 5** (`8fee8fd`) | `TextInputGate` & `TextInputLicense`（正向可编辑能力/数字键盘校验，拒绝不可编辑列表单元格）；P0 确定性本机 `ArithmeticVerificationGuard`（支持中英文/负小数/百分比/千分位算式拦截错误回报）；上下文感知 `ProgressGuard`（低风险点位跨上下文自动释放、高风险发送按钮持久保护、三态 `[EXECUTED]`/`[BLOCKED]` 历史）；解耦 `OutputTokenBudget`（1024→4096→8192 `finish_reason="length"` 自动升级）；`LiveEarlyClauseGate` 首句安全提取 | ✅ 已移植 | `KeyboardInputGuard.cs`, `ProgressGuard.cs`, `OutputTokenBudget.cs`, `ChatStream.cs`, `Vision.cs`, `LiveSpeechFlow.cs`, `PanelController.cs` |
| **v0.6.4** (`9a9a08a`) | 四级 `AXSurfaceCapability`（`R0/R1/R2/R3`）；零 AX 不透明应用 1:1 像素 `VisualCaretDetector`（含微信绿 `#07C160` 等亮度光标、闪烁检测、占位符淡出、空心聚焦框、三遍 1D 分隔线裁剪、`HeaderVisualFingerprint`）；严格 R2 草稿/发送分离（`R2DraftState`）+ 跨轮 `SendAttemptLedger`（90s TTL）+ `OpaqueTaskContext`（180s TTL）+ 禁止 R2 批次；字符串感知 `SanitizeJsonCommas`；Rust Core 5 款 GPU 终端识别 | ✅ 已移植 | `KeyboardInputGuard.cs`, `VisualCaretDetector.cs`, `R2DraftLedger.cs`, `ActionBatch.cs`, `Vision.cs`, `Desktop.cs`, `PanelController.cs`, `Core/src/lib.rs` |
| **v0.6.5** (`d49bc4f`) | 通用 `VisualTargetTracker`（`follow` 动作、零空闲内存懒加载环缓冲、稀疏颜色+边缘模板、动态工具自遮挡标定、Layer B 空心框 AND-veto、宽域 `BootstrapStep`、刚体载体扩展、20Hz 所有者隔离闭环控制器）；流式语义松手（`SpeechReleaseGate` + `HeldInputState`）；软暂停/硬暂停双态 `LiveDispatchGate`；ASR 早切分（`TranscriptCursor`）；悬空条件合并 / 纯感叹词过滤 / 多字纠错守卫（`SpeechConditionGuard`）；条件等待配额（15 轮/60s）+ 短等 RTT 扣除 + 二次点击开关警示 + 禁用控件 1 次冷却豁免与等待恢复；`FastBurstCycleDetector`（3 步画面回弹 + 5/12 步上限 + 切窗清理）；Rust Core 单键/DOM 别名/`hold_ms`/`Action::Follow`/可执行校验错误 | ✅ 已移植 | `VisualTargetTracker.cs`, `LiveSpeechFlow.cs`, `ProgressGuard.cs`, `Desktop.cs`, `Vision.cs`, `CoreReview.cs`, `VoiceRouting.cs`, `PanelController.cs`, `Core/src/lib.rs`, `Core/src/tokenizer.rs` |

---

## 2. 平台差异与未移植 / 保留项说明

- **保留的 Windows 既有安全边界**：3D-Speaker 本地声纹核验、敏感应用/密码框拦截、Esc 急停、PointerLease 指针租借与低级输入钩子用户接管、DPAPI 加密配置与费用账本均完整保留，无回退。
- **macOS 专属未适用项**：macOS ScreenCaptureKit / Accessibility AXObserver 原生桥接、macOS `shell` 执行器（Windows 端保持纯 GUI 安全边界，未向视觉模型开放 shell 执行）、macOS 应用公证与 Homebrew 打包脚本。
- **需真机/真实账号人工验收项**：真实百炼 WebRTC/WebSocket 语音通话下的起声、暂停和松手延迟、双屏 DPI 缩放真机拖拽/追踪、微信/QQ 真实 PC 客户端 R2 草稿与发送拦截体验。
- **上游附注**：上游仓库另新建了实验性分支 `origin/feat/windows-aircue`（基于 .NET 8+ / C# 11+ 重写）；本次移植全部落在当前工作区自维护的 `Windows/`（.NET Framework 4.8 / C# 5，实时通话使用 WebView2）与 `Core/` 中，未变更当前 git 分支或任何本机安装/个人配置。

---

## 3. 验证结果（2026-12-28）

全部离线构建、单元测试及 WPF 环回集成测试均以 **0 编译警告、0 错误、退出码 0** 通过：

1. **Rust 核心** (`cargo test` & `cargo rustc --release` in `Core/`): **20/20 passed**（含 `follow_action_validation_ffi_and_review`、`single_keys_dom_aliases_hold_ms_and_strict_chord_blocking`、`two_tier_irreversible_labels_and_unicode_evasion_regressions`、`safe_compound_exclusions_preserve_irreversible_gating`、`actionable_validation_error_messages`）。
2. **Windows 构建** (`Windows/build.ps1 -Test`, `/langversion:5`): `AirCue.exe` 与 `AirCue.Tests.exe` 零警告通过编译。
3. **Node 音频门控测试** (`MicGateTests.js`): 16000 / 44100 / 48000 Hz **3/3 passed**。
4. **.NET 离线全量测试** (`AirCue.Tests.exe`): 全部既有测试套件 + 新增 `MacParityV065Tests`（覆盖 Wave 2–6C 全部核心算法与守卫）全部通过。
5. **WPF 面板环回测试** (`AirCue.Tests.exe --panel-test`): 全部通过。
6. **长程任务与预算环回测试** (`AirCue.Tests.exe --horizon-test`): 全部通过（26→34 步扩展、独立核验、费用账本与断点续跑）。
