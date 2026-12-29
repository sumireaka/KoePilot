# KoePilot for Windows · 独立 Windows x64 原生版

Windows 10/11 实时语音 + 视觉自主桌面助手，采用 **.NET Framework 4.8 + WPF + Win32 + Windows UI Automation + WebView2 + 共享 Rust 安全内核**，免装额外运行时、单压缩包解压即用。

**简体中文** | [English](README.en.md)

[![Releases](https://img.shields.io/github/v/release/sumireaka/KoePilot?include_prereleases&style=flat-square)](https://github.com/sumireaka/KoePilot/releases)
[![Platform](https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-1D1D1F?style=flat-square)](#快速开始)
[![Runtime](https://img.shields.io/badge/Runtime-.NET%20Framework%204.8%20%2B%20Rust-F05138?style=flat-square)](#从源码构建与测试)
[![License](https://img.shields.io/badge/License-Apache--2.0-blue?style=flat-square)](LICENSE)

> **项目说明与致谢**：本仓库基于 [YuyanYYt/AirCue](https://github.com/YuyanYYt/AirCue)（Apache-2.0）移植与持续演进，并借鉴了 [Lenfaa/SayHand](https://github.com/Lenfaa/SayHand)（MIT）的非独占指针租借、局部放大与并发精定位思路。由于上游正在推进其自有的 Windows 版本，本仓库独立维护面向 Windows 10/11 的 **.NET Framework 4.8 零额外运行时依赖原生实现**。

---

## 核心特性

- **目标驱动自主决策推理**：支持开放式与模糊目标（如「把系统托盘时间显示秒数」「帮我查下周末去滑雪泡温泉的天气和注意事项」「把下载目录里的发票按月份归档」），主控双脑规划与单脑自主恢复自动选路、跨页调研与遇阻换路；到达登录、API Key/凭据、付款、预订、外发、删除等敏感门控时自动停下交由本人确认。
- **同步 macOS `v0.6.1–v0.6.5` 安全与视觉追踪能力**：
  - 共享 Rust 安全内核同步至 `v0.6.5`：两层不可逆标签守卫与 Unicode 规避清洗、5 款 GPU 终端识别、单键/DOM 别名/`hold_ms`、`follow` 视觉追踪。
  - 14px ViT 截屏对齐、千分比 / 图像像素通用坐标系、每步红十字准星离屏标注、`SharedVisionKVSession` 前缀缓存复用。
  - 零 RTT 起声时间轴（`VoiceOnsetSceneTimeline`，锁屏与密码管理器即时清零）、P0 本机算术核验（`ArithmeticVerificationGuard`）、四级 `AXSurfaceCapability` 与零 AX 不透明应用 1:1 像素光标检测（`VisualCaretDetector`）+ 草稿/发送分离（`R2DraftState`）+ 90 秒跨轮防重发账本。
  - 通用 `VisualTargetTracker`（20Hz 所有者隔离追踪）、0ms 流式语义松手、软/硬暂停门控、`FastBurstCycleDetector` 3 步画面回弹检测。
- **视觉自纠与结论浮卡**：
  - 误点未生效时自动附带红圈中心局部放大图（`PressedCrop`，不污染 KV 前缀）；
  - 极窄小目标支持并发局部放大投票（`SecondLookVoter`，含 `not_here` 防提前短路与防伪共识修复）；
  - 多源调研与待确认结论自动在右上角展示暗色半透明要点浮卡 + 可选屏幕黄色高亮框（`SummaryCardOverlay`，不抢焦点、排除截屏）。
- **Windows 原生体验与安全边界**：
  - **3D-Speaker CAM++ 本机声纹验证**（标准/宽松两档）、百炼独立普通话 ASR 与麦克风优先防串音；
  - **非独占指针租借 + 低级键鼠接管钩子**（用户一碰键鼠立即交还控制权）、Esc 急停、锁屏/休眠自动中止；
  - **三档操作速度与受限四步流式批次**、费用账本与每日/总预算控制、DPAPI 本地加密配置、长期记忆凭据/卡号/API Key 过滤。

> [!WARNING]
> 视觉模型会实际操作你的鼠标和键盘，存在误读与误点可能。截图和语音会发送至你自己配置的模型服务商。当前版本未做 Authenticode 代码签名，请先在无敏感数据的窗口试用。

---

## 快速开始

1. 在 [GitHub Releases](https://github.com/sumireaka/KoePilot/releases) 下载对应版本的 **`KoePilot-Windows-<版本>-x64.zip`**，核对 `SHA256SUMS.txt` 后完整解压到独立文件夹。已有 `v0.6.5-rc.2` 的历史发布包仍使用 `AirCue-Windows-*` 命名；请勿把旧包与新源码混用。
2. 运行新包中的 `KoePilot.exe`（历史 AirCue 包为 `AirCue.exe`）。当前候选版未签名，请核对下载来源与校验值。
3. 点击悬浮条齿轮，粘贴阿里云百炼北京地域的 API Key，点击「保存」。视觉和实时语音会自动使用推荐模型。「高级设置」可以分别选模型，「更多设置」可以配置其他服务、声纹、看屏和费用。
4. 按 `Alt + 空格` 接通实时语音，或按 `Ctrl + Alt + 空格` 输入任务目标；随时按 **`Esc`** 急停。实时自动看屏默认关闭，需要在设置中主动开启；改变实时模型、服务或共享范围后将重新确认。
5. 可选安装与开机自启：在解压目录执行 `powershell -ExecutionPolicy Bypass -File .\install.ps1`（加 `-StartWithWindows` 可创建开机启动项）。

详细使用、设置项、声纹录入与验收记录见：
- [Windows 完整功能与使用手册](Windows/README.md)
- [macOS v0.6.1–v0.6.5 移植对齐清单](docs/Windows-vs-macOS-v0.6.5.md)
- [v0.6.5-rc.6 轻量规划大脑与持续思维链说明](docs/RELEASE-NOTES-0.6.5-rc.6.md)
- [v0.6.5-rc.5 实时交互提速与安全接管说明](docs/RELEASE-NOTES-0.6.5-rc.5.md)
- [v0.6.5-rc.4 简洁设置版说明](docs/RELEASE-NOTES-0.6.5-rc.4.md)
- [v0.6.5-rc.3 历史发布说明](docs/RELEASE-NOTES-0.6.5-rc.3.md)
- [实时通话 A/B 及实机验收指南](docs/LIVE-ACCEPTANCE.md)
- [v0.6.5-rc.2 历史发布说明](docs/RELEASE-NOTES-0.6.5-rc.2.md)

---

## 从源码构建与测试

**环境要求**：Windows 10/11 x64、系统自带 .NET Framework 4.8（`csc.exe`）、Rust 1.85+（MSVC 工具链）、Node.js（用于音频门控测试）。

```powershell
# 编译 Rust 安全内核 + Windows 客户端并运行全量离线测试
powershell -ExecutionPolicy Bypass -File .\Windows\build.ps1 -Test

# 构建、测试并生成便携包 Windows\dist\KoePilot-Windows-x64.zip 与 SHA256SUMS.txt
powershell -ExecutionPolicy Bypass -File .\Windows\build.ps1 -Package

# 可选 WPF 环回集成测试（建议在桌面空闲时运行）
.\Windows\bin\KoePilot.Tests.exe --panel-test
.\Windows\bin\KoePilot.Tests.exe --horizon-test
.\Windows\bin\KoePilot.Tests.exe --steer-test
.\Windows\bin\KoePilot.Tests.exe --rtc-test
```

构建脚本会自动下载并校验 SHA-256 的 Microsoft WebView2 SDK、`sherpa-onnx` CPU 运行库与 3D-Speaker 中文声纹模型。

---

## 开源协议与第三方声明

- 本项目遵循 **[Apache-2.0](LICENSE)** 开源协议，详见 [LICENSE](LICENSE) 与 [NOTICE](NOTICE)。
- 第三方许可文件随便携包与源码一并保留：[SayHand-LICENSE.txt](Windows/SayHand-LICENSE.txt)、[Speaker-NOTICES.txt](Windows/Speaker-NOTICES.txt) 以及构建期提取的 WebView2 许可声明。
