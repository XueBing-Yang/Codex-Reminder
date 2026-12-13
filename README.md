# Codex Reminder

Codex Reminder 是一个 Windows 托盘程序。Windows 上的 Codex 或 Google Antigravity 结束本轮执行后，程序把通知发送到预先配置的 QQ 或个人微信。每次选择一个发送渠道。

## 开始使用

1. 将 `Codex-Reminder.exe` 放到固定目录，再双击运行。支持带空格的路径。适用于带 .NET Framework 4.8 的 Windows 10 或 11，无需管理员权限。
2. 在「任务来源」安装需要的 Hook，可以同时安装两个。重开对应应用。若 Codex 提示有待审核的 Hook，在应用的 Hook 设置中审核并信任 `Codex Reminder`，CLI 也可以通过 `/hooks` 完成。
3. 在「收件渠道」按下方说明配置 QQ 或微信，点击「保存设置」，再点「测试发送」，确认手机收到消息。
4. 关闭窗口会保留托盘运行。可以勾选「Windows 登录后启动」并保存。需要停止后台发送时，从托盘菜单选择「退出」。

更新时，从托盘菜单退出旧版，再从同一路径打开新版 EXE。新版会加载已有的本机设置和微信绑定。

程序默认发送任务来源、项目目录名和结束时间。勾选「附带任务摘要」后，Codex 通知会附带最后一条回复的摘录，Antigravity 通知会附带最后一条用户指令的摘录。请按接收账号的用途决定是否开启。

### QQ 私聊

在同一台机器上运行并登录 [NapCatQQ](https://github.com/NapNeko/NapCatQQ) 或兼容的 [OneBot 11](https://github.com/botuniverse/onebot-11/blob/master/api/public.md) 服务，在其网络设置中启用 **HTTP Server**。绑定到 `127.0.0.1`，选择端口（例如 `3000`），并配置 Access Token。把 HTTP 地址、Access Token 和目标 QQ 号填入 Codex Reminder。确认发送端 QQ 能向该账号发起私聊。使用 NapCat 时，界面里填写的是 OneBot HTTP Server 的 Token。

### 个人微信

选择「个人微信」，点击「扫码绑定微信」。用**接收通知的手机微信**扫码并确认，随后用同一账号向新绑定的机器人发送一条消息，保存并测试。通知由机器人发到扫码账号的私聊。手机要求验证码时，按窗口提示输入。若微信会话凭证失效，可向机器人再发一条消息，必要时重新扫码。[腾讯微信 iLink 协议](https://github.com/Tencent/openclaw-weixin/blob/main/docs/protocol_zh_CN.md)

## 任务事件和发送状态

- Codex 使用本地 `Stop` Hook，以 `turn_id` 去重。一个长任务如果包含多个独立轮次，Codex 可能发出多次结束事件。适用于 Windows 原生本地执行的 Codex。[Codex Hooks](https://learn.chatgpt.com/docs/hooks)
- Antigravity App 和 IDE 使用全局 `Stop` Hook，仅接收主会话已经完全空闲且正常结束的事件。通知表明本轮执行结束，任务成果以应用中的回复为准。[Antigravity Hooks](https://antigravity.google/docs/hooks/)
- Hook 将通知写入本地队列，托盘程序负责发送和重试一天内的待发送消息。「消息记录」显示渠道确认或失败原因。网络中断发生在发送成功之后时，重试 QQ 可能产生重复消息。
- 本地数据位于 `%LOCALAPPDATA%\Codex-Reminder`。渠道凭证使用当前 Windows 用户的 DPAPI 加密，待发送消息的正文暂存于本地，发送结束后从该记录中移除。
- 安装和移除只编辑本程序的 Hook 条目，已有的配置文件会在原目录备份。Codex 配置位于 `%USERPROFILE%\.codex\hooks.json`（定义了 `CODEX_HOME` 时使用该目录），Antigravity 配置位于 `%USERPROFILE%\.gemini\config\hooks.json`。若移动 EXE，重新安装 Hook 并更新开机启动设置。
- Windows Hook 的 PowerShell `-EncodedCommand` 以 UTF-16LE 编码来兼容含空格的路径。解码后会看到本地 EXE 路径、`--hook` 参数和标准输入输出转发。网络请求由托盘程序处理。

## 构建

在 Windows 10 或 11 上安装 .NET SDK 8 或更新版本，然后在仓库根目录运行构建脚本。

```powershell
.\build.ps1
```

输出位于 `dist\Codex-Reminder.exe`。构建无需下载 NuGet 包，运行时只需 Windows 的 .NET Framework 4.8。二维码编码使用随源码分发的 MIT 许可 QRCoder-Slim。
"# Codex-Reminder" 
