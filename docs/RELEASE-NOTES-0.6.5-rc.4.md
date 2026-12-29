# KoePilot for Windows `v0.6.5-rc.4`

**首次设置只需一个 API Key。** 点击悬浮条上的齿轮，粘贴阿里云百炼北京地域的密钥，按回车或点击「保存」。程序会在本机加密保存设置，不会自动发起通话或截图。

## 模型与偏好

- 新方案默认使用 `qwen3.8-flash` 处理视觉任务，使用 `qwen3.8-omni-flash-realtime` 进行实时通话。自动看屏默认关闭，通话默认限时 5 分钟。
- 展开「高级设置」即可分别选择视觉执行、实时语音、慢脑规划、高清定位和外放转写模型，支持手填模型 ID。可用模型取决于服务地域和账号权限。
- 选择「更多设置」可管理自定义服务、独立密钥、多套方案、声纹、看屏和费用限制。保存和取消按钮始终可见。
- 已有方案保留原模型。只换模型时将 API Key 留空即可。更改实时模型或密钥后，下次接通前会重新请求授权。

## 下载与升级

下载 `KoePilot-Windows-0.6.5-rc.4-x64.zip` 和 `SHA256SUMS.txt`，核对校验值，退出旧版并完整解压至独立目录，运行 `KoePilot.exe`。程序未签名。使用同一 Windows 账户升级时，KoePilot 会读取已有设置。

[Windows 使用指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.4/Windows/README.md) · [实机验收指南](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.4/docs/LIVE-ACCEPTANCE.md) · [许可证](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.4/LICENSE) · [第三方声明](https://github.com/sumireaka/KoePilot/blob/v0.6.5-rc.4/NOTICE)
