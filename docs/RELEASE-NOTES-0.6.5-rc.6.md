# KoePilot for Windows `v0.6.5-rc.6`

本版本重构了目标起步与双脑监督的推理链路，将 KoePilot 从被动看屏搜索升级为具备**前置依赖推演、持续思维链、受控只读感知与长程独立核验**的轻量规划桌面助手，并修复了多起 Windows 11 桌面执行与编辑器交互问题。

## 主要更新

### 1. 轻量规划大脑与持续思维链（`GoalStart` / `ReasoningState` / `DualBrain`）
- **第一性原理前置推演**：无前台应用或提出开放式目标时，先区分本机环境信息、可外部核实的客观前提与只能由用户提供的个人前提，支持四种结构化起步决策：只读核实（`gather`）、直接综合交付（`answer` + 右上角要点浮卡）、单句精准追问（`ask`）或启动应用落地执行（`launch_app`）。
- **跨步认知黑板（`ReasoningState` + `EnvironmentContext`）**：每轮自动注入本地只读日期、星期、本周末日期、时区与可见窗口；主控在跨步之间持续维护「已核实事实 / 未解前置条件 / 近期推演链」，并把已核实事实直接同步给视觉快脑，断点暂停/恢复完整保留，改口或结束时清空。
- **全链路分档思考**：修复主控在已有起步计划后关闭思考的问题，改为首轮/遇阻/停滞深度思考（百炼官方接口 `qwen3.5-plus` 384 / `qwen3.6-3.7-plus` 512 / `qwen4-max` 768 token）与常规步进轻快思考（96 / 128 token）双档协同，同时扩展监督会话上下文窗口至 900 字符；服务端返回 HTTP 400/422 时自动回退兼容模式。

### 2. 四项严格受控的只读感知工具（`AgentTools`）
- `location_weather`：不留盘、不保留原始 IP 的近似省市定位 + 百炼联网实况与本周末逐日天气核实。
- `web_research`：基于百炼原生 `enable_search` 的紧凑纯文本事实调研（供规划与跨应用整理复用，不再为了查资料盲开浏览器敲搜索框）。
- `system_health`：只读采样实时 CPU%、高 CPU 进程、物理内存、系统盘空间与内存占用前 8 进程，用于本机卡顿归因诊断。
- `list_folder`：严格限定「桌面 / 下载 / 文档」目录的文件名与修改时间只读清单（不读文件内容、不跑终端、不写入或删除磁盘）。
- 通过 `GoalStart.RequiresDesktopAction` 强制所有写文档、播放、改设置、文件整理等桌面交付任务必须打开应用落地并验收；原有登录、付费、删除、外发、API Key、人工接管与 Rust 内核审校门控全部保持不变。

### 3. 长程任务、断点恢复与独立复核
- 起步计划、验收项、最近三次复核、阶段证据与认知黑板随任务延续；双脑最终复核可附带最近两张内存阶段验收图（每张 <= 2 MiB，不落盘）。
- 自然语言多槽位追问补全（支持出发地/所在城市、预算、日期、人数，90 秒内有效），并扩展安全快捷方式解析（支持微信、QQ、剪映等已安装应用）。

### 4. 实机桌面执行稳定性修复
- **富 UIA 编辑器误判修复**：`CaptureScreen` 诚实记录 `AxTraversalComplete` 并增加 2ms 级 `TryReadFocusedMeta` 直读焦点控件，修复 Windows 11 记事本等应用在 UIA 树扫描超过 185ms 时被误判为不透明 R2 表面、导致 `type(..., enter:true)` 的回车被静默剥离的问题。
- **连续写作光标与局部变化同步**：已聚焦 `Document` 续写时自动剥离重复旧坐标点击（`type.keep_caret`），避免段落插错行；`DualBrain.NotifyStepObserved` 与 `LongHorizonEngine` 接收 `AwaitReaction` 已确认的局部变化（`settled`/`typed`），避免全屏缩略图差异偏小时误判停滞。
- **浏览器搜索与错误自愈**：修复 Edge/Chrome 多标签零宽字符新标签页识别、`search` 后复用未跳转旧帧、预派发失败误判重复，以及 `type_multiline` / `key_unsupported` 精准纠偏反馈。

## 已验证项

- **全量离线与本地环回测试全部通过（0 警告）**：Rust 核心 20 项测试、`MicGateTests.js`、Windows 离线单元测试、`--goal-start-test`、`--goal-complex-test`、`--horizon-test`、`--steer-test`、`--panel-test`、`--goal-window-test`（真实 Windows 计算器窗口归属冒烟）及 `build.ps1 -Test -Package`。
- **真机实测（百炼真实 API）**：已完成周末规划（先定位查天气再查冬季开放场所）、本机卡顿实时诊断、下载目录只读盘点、版权下架片源核实与本地片源排查，以及跨应用调研对比写入记事本新标签页并独立核验通过。推荐使用 `qwen4-max` 作为主控模型（或 `qwen3.7-plus` 作为性价比备选）；升级不会静默修改原有配置。

## 下载与升级

下载 `KoePilot-Windows-0.6.5-rc.6-x64.zip` 和 `SHA256SUMS.txt`，核对校验值，退出旧版并完整解压至独立目录，运行 `KoePilot.exe`。程序未签名。使用同一 Windows 账户升级时，KoePilot 会自动读取已有设置与声纹。

[Windows 使用指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.6/Windows/README.md) · [实机验收指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.6/docs/LIVE-ACCEPTANCE.md) · [许可证](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.6/LICENSE) · [第三方声明](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.6/NOTICE)
