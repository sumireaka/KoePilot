# KoePilot for Windows `v0.6.5-rc.5`

本版本围绕日常实时协作体验完成了 **P0 实时交互提速与安全接管** 改进，并补齐百炼 WebSocket 实时通道的自定义补充指令传递。

## 主要更新

### 1. 边说边做（稳定首句提前执行）
- 实时语音链路接入 `EarlyClauseCoordinator` 与 `LiveEarlyClauseGate.SafeLeadingClause()`：长复合指令（如「帮我播放这个视频，然后你帮我盯着画面」「帮我打开 B 站，然后看一下首页」）在首句稳定确认后即可提前准备并启动首个低风险可逆动作。
- 最终字幕定稿时自动剥离已处理前缀、仅执行尚未完成的尾句，防止重复点击/播放及迟到工具回包。
- 改口、否定或条件句（如「播放……不对，先别播放」）立即取消旧准备并阻止后续误触发；声纹保护开启、引导模式及外放转写期间绝不提前触发动作。

### 2. 缩短连续动作间隙与本机 UIA 快路径
- **帧与图像管线优化**：`ActionFrames` 复用同窗已核对稳定帧及预计算像素网格；批次后续纯键盘步骤跳过冗余截图编码与 UIA 扫描；缓存 JPEG 编码器、优化 1080p 缩放路径，并复用悬浮标注层消除每步创建/销毁窗口开销；`Target.Available()` 与抓屏并行执行。
- **UIA 扫描与本机快路径**：`CollectInteractiveControls` 使用 UIA `CacheRequest` 并仅对浏览器/WebView 进程执行 `Document` 深搜；对已确认唯一、低风险且通过前景/遮挡/敏感校验的控件启用免借用指针的 `InvokePattern` 与 `ScrollPattern` 快路径，不支持或无画面变化时自动回退视觉坐标路径。保留三档操作速度与动作前后核验。
- **离线 10 步基准对照**（`KoePilot.Tests.exe --perf-bench`，同机同夹具，15ms 环回延迟）：
  - 1080p CPU 图像管线 P50：`72.0ms → 17.9ms`（P95：`77.3ms → 18.7ms`）
  - 10 步任务总耗时 P50：均衡档 `2673ms → 1079ms`，快速档 `4286ms → 829ms`
  - 步间间隙 P50：均衡档 `176ms → 61ms`，快速档 `351ms → 61ms`；成功率 3/3、误操作 0。

### 3. 更自然的鼠标接管与软暂停恢复
- 低级键鼠钩子在检测到手动接管时异步通知并立即释放已持有键鼠、取消在途派发、解除钩子进入软暂停，保留目标、步数预算、历史与阶段证据，不再直接将任务判为失败终止。
- HUD 明确显示「你已接管 · 已暂停（点继续或说「继续」）」，恢复前强制清空旧帧缓存并重抓最新画面核对结果。
- `Esc`、悬浮条 `■`、语音停止与系统锁屏/休眠仍强制硬停止，不被软暂停替代。

### 4. 性能基线遥测与协议修正
- 扩展 `LiveTelemetry`、`Timeline`（`step.cycle`、`first_action_dispatched`、`early_clause_*`、`takeover_*`、`agent.finish` 统计）与 `measure-live.ps1` 的 P50/P95 汇总，仅记录时间、状态和计数，不记录密钥、音频、字幕或截图。
- 修正 `RealtimeProtocol.BuildDashScopeWsSessionUpdate()` 未向 `LiveInstructions()` 传入 `CustomInstructions` 的问题。

## 已验证与待实机验证项

- **已通过离线与本地环回测试**：Rust 核心 20 项测试、`MicGateTests.js`、Windows 离线单元测试、`--panel-test`（含 P0-B 边说边做、P0-D 接管软暂停与硬停止）、`--steer-test`（含声纹旁人拦截）、`--horizon-test`、`--settings-test`、`--rtc-test`、`--perf-bench` 及 `build.ps1 -Package`。
- **仍需用户真机实测**：真实云端实时语音（独立 ASR / 原生音频 A/B 与实际扬声器停止听感）、双屏混合 DPI 与真实网页/客户端（如 B 站、记事本、聊天客户端）中的 UIA 快路径回退和真实硬件抢占体验。

## 下载与升级

下载 `KoePilot-Windows-0.6.5-rc.5-x64.zip` 和 `SHA256SUMS.txt`，核对校验值，退出旧版并完整解压至独立目录，运行 `KoePilot.exe`。程序未签名。使用同一 Windows 账户升级时，KoePilot 会读取已有设置。

[Windows 使用指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.5/Windows/README.md) · [实机验收指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.5/docs/LIVE-ACCEPTANCE.md) · [许可证](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.5/LICENSE) · [第三方声明](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.5/NOTICE)
