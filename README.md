# 哈基米 Windows 桌面版 0.4.0

从桌面「哈基米」进入 Antigravity 聊天。右击任务栏通知区的「米」图标，可以设置模型快捷键、打开控件中文提示、查看用量、更换图标或检查更新。聊天使用本机 Google 官方桌面程序的独立副本，登录和模型权限由官方客户端处理。

## 下载、安装与升级

在 [GitHub Releases](https://github.com/LittleQxy/antigravity-hakimi-windows/releases) 下载 Windows ZIP，完整解压后双击 **HakimiSetup.exe**。它使用当前用户权限，安装、维护和卸载均由原生 Windows 程序完成，支持默认的 PowerShell Restricted 策略。运行环境为 Windows 10/11 64 位和 .NET Framework 4.8。也可以[下载源码](https://github.com/LittleQxy/antigravity-hakimi-windows/archive/refs/heads/main.zip)自行编译。

1. **选择底包。** 可以复用已安装的 Google Antigravity **App**，或选择「从 Google 下载」。下载路径核对 x64 / ARM64 官方清单、大小和 SHA-512，验证原厂安装包的 Google LLC Authenticode 签名。桌面 EXE 有独立签名时核验该签名，原厂无独立签名的文件则必须逐项匹配已验签底包中的原始内容。只解包到当前用户的缓存，无需运行 Google 安装器。断网时可选「使用离线缓存」。需要支持 7z 的系统 tar.exe 或已安装的 7-Zip。首次下载约 160–170 MB，具体大小由官方清单确定。
2. **打开聊天。** 桌面「哈基米」使用独立资料目录。首次登录或浏览器回跳到另一个窗口时，从开始菜单打开 **哈基米登录**（或托盘「在官方窗口登录」），在 Google 默认窗口完成登录后回到哈基米。此入口直接交给 Google 桌面程序，使用其账号权限和地区要求。真实账号的浏览器登录仍需在使用者的机器上完成。
3. **升级旧版。** 保存工作、退出旧版聊天和托盘，再运行新版安装器。安装目录为 `%LOCALAPPDATA%\Programs\HakimiDesktop`。升级分别检查哈基米和 Google 宿主版本；文件、快捷方式和卸载登记使用同一个恢复记录。中断后重开安装器会尝试恢复。开始菜单另有「哈基米维护」和「哈基米用量」。
4. **使用统计。** 安装 [Node.js 22 或更高版本](https://nodejs.org/en/download)，并让 `node.exe` 在 PATH 中。使用过旧版侧栏插件的用户可按下文命令更新插件。

从解压目录也可指定来源。以下命令只需任选其一。

```powershell
.\HakimiSetup.exe --source-dir "$env:LOCALAPPDATA\Programs\Antigravity"
.\HakimiSetup.exe --fetch-official
.\HakimiSetup.exe --offline
```

发行包附有 `SHA256SUMS`。可使用 Windows 的 `Get-FileHash -Algorithm SHA256` 对照校验。桌面副本保留 Google 分发的原始字节。安装器会明确区分 EXE 自身签名和来自签名安装包的完整文件校验，哈基米自己的 EXE 由公开 Windows CI 构建，目前没有独立的商业代码签名。

## 在聊天里使用

### 模型、思考档位与消息分叉

在托盘「模型与 Fork 快捷键」勾选启用，按需要改键。新装默认不抢占组合键；0.3 的自定义绑定会迁移，与 AltGr 字符输入冲突的旧绑定需要重新设定。模型操作需先展开原生模型菜单，把鼠标留在菜单内。候选依据可见模型行和明确选中标记识别，支持自定义模型及 Minimal 等档位。不能唯一识别时请使用原生菜单。

| 新默认按键 | 操作 |
|---|---|
| Ctrl+Alt+F1 / F2 / F3 | 收藏指向的模型或 Effort 档 |
| Ctrl+Shift+F1 / F2 / F3 | 选择对应收藏位 |
| Ctrl+Shift+F4 | 在目标回复原有的工具栏中触发 Fork；先用 Tab 聚焦该回复的复制、评价或 Fork 按钮 |
| Ctrl+Shift+F5 / F6 | 轮换到下一个 / 上一个模型 |
| Ctrl+Shift+F7 | 切换该模型是否参与快捷轮换 |
| Ctrl+Shift+F8 | 打开当前桌面模型菜单的 View Usage 原生入口 |
| Ctrl+Shift+F9 / F10 / F11 | 升一档、降一档、循环 Effort |

快捷键只能选择已打开菜单中实际可用的模型或档位。托盘还可复制 `/compact`，由你在需要压缩的对话中粘贴发送。Git worktree 和 Fork 的目标位置取决于项目和宿主当前提供的操作。[Google 对话分叉说明](https://antigravity.google/docs/learn/context-and-tokens/)

### 中文提示和图标

在托盘勾选「控件中文提示」。鼠标停在哈基米的按钮、菜单、页签或勾选项上约半秒，匹配到本地词典时便显示中文。此版复用了上游 4,678 条静态对照，只读取支持控件的辅助功能名称。悬浮提示用独立浮层显示，聊天正文和宿主界面原文保持原样。[词典来源及许可](localization/NOTICE.txt)

「图标 → 选择并预览」支持 ICO、PNG、JPG。确认预览后，托盘、哈基米用量窗口及自有快捷方式采用新图标。也可一键还原。选择保存在用户外观目录，升级后继续使用。官方聊天窗口和独立托盘入口的图标可能不同。

## 用量、上下文与额度

双击「米」图标或打开「哈基米用量」。可选 1、7、30、90、365 天及累计；累计总量覆盖全部可读历史，图表和每日明细显示近 365 天。本地索引复用未变化的文件，改变时段无需重新解析所有原始日志。可用 `AG_DIR`、`AG_CLI_DIR` 指定数据根目录。v1/v2 日账本会与去重的原始记录合并；只能从旧汇总恢复的部分不会伪造模型、调用耗时或样本覆盖数。

速度页按模型和 Effort 提供生成速度、首 Token 延迟、完整生成耗时的中位数。失败调用的实际 Token 仍计入用量，其输出不进入速度排行榜。缓存率按有完整字段的 Token 加权；覆盖不全时，两个面板均显示下限或未知。

最近桌面调用的缓存提醒区分小样本、可能冷启动和已有缓存命中后的低命中。已记录的错误按类别脱敏展示。若归档确实提供上下文预算，可见当次调用开始时的估算与上限。打开历史页时，实际归档变化会合并触发刷新。

**桌面额度**来自桌面程序自己的模型页面。**CLI 状态与额度**来自可选的官方 CLI 状态栏。该页显示最近上报的 CLI 模型、上下文比例和额度池。前台打开 CLI 页时每 12 秒只刷新状态快照，5 分钟未上报即过期。历史归档、桌面实时额度和 CLI 快照各用自己的来源，不互相推算。

如需启用 CLI 上报，先在装有 Node.js 的 Windows PowerShell 中生成配置片段。

```powershell
node "$env:LOCALAPPDATA\Programs\HakimiDesktop\plugin\cli-status.cjs" --print-settings
```

将输出的 `statusLine` 项合入 `%USERPROFILE%\.gemini\antigravity-cli\settings.json`，保留文件中其他设置。若已有自定义 `statusLine`，先保留原设置。只有在决定替换该状态栏命令时才合入。再次启动 CLI 并使用会话后可刷新看板。停用时移除新增的配置项或恢复原命令。上报仅在本机保存所需用量字段，不保存提示词、会话标题或账号凭据。[Google CLI 状态栏文档](https://antigravity.google/docs/cli/statusline/)

**应用内侧栏**可使用同一套统计。用量窗口里的「侧栏插件位置」能打开插件目录。通过 App 的插件管理从本地安装，也可以在 PowerShell 中使用以下命令。

```powershell
agy plugin install "$env:LOCALAPPDATA\Programs\HakimiDesktop\plugin"
```

在 App 侧栏「+ → 插件」选择「哈基米用量面板」，点击「读取本地用量」。侧栏需要支持 MCP Apps 的 Antigravity App 2.34.0+。手动安装的插件属于当前用户的 Antigravity 环境，官方 App 中也可能可见。独立用量窗口可直接使用。[Google 侧栏文档](https://antigravity.google/docs/mcp-apps/)

## 更新、诊断和卸载

托盘定期分别检查 Google 桌面宿主与哈基米客户端。宿主源为官方下载缓存时可检查新版 Google 清单；选用本机官方 App 时按该安装的版本同步。在「哈基米维护」点击「同步桌面副本」，保存工作并退出聊天与后台进程。等待、更新前复检采用同一组私有进程判据，只读诊断不占用安装写锁。

有新版哈基米时可在维护窗口选择「下载并安装新版」。程序对照 GitHub 发行资产的 SHA-256、版本和仓库，验证 ZIP 后启动新安装器。新安装器等待使用者退出旧窗口，也可取消等待。

只读诊断命令如下，可在 Windows PowerShell 中查看 JSON。

```powershell
& "$env:LOCALAPPDATA\Programs\HakimiDesktop\HakimiSetup.exe" --doctor --quiet | Out-String
```

哈基米窗口使用 `%LOCALAPPDATA%\HakimiDesktop\Profile`。Windows 的浏览器登录链接是系统级的，Google 签名程序负责注册和处理。请从「哈基米登录」发起登录，由同一默认资料窗口接收回跳。哈基米不读取或转发回跳内容，也不会更改账号资格。

卸载时恢复自行配置的 CLI 状态栏，并从 Antigravity 插件管理移除手工注册的侧栏插件。在 Windows「已安装的应用」中卸载 Hakimi Desktop，或从解压目录运行 `HakimiSetup.exe --uninstall`。个人资料、历史与离线缓存会保留。

## 与 macOS 项目的对应关系

| macOS 原项目功能 | Windows 0.4 |
|---|---|
| 独立安装、健康诊断、自定义图标 | 原生安装及恢复、可从 Google 下载或离线取源。图标作用于哈基米自己的 Windows 入口 |
| 界面汉化 | 常用控件悬浮中文提示。整页原位汉化仍有差距 |
| 模型显隐、Effort 与快捷键 | 可收藏、轮换、排除模型及直接升降 Effort。上下文为当前已打开的原生菜单，原生列表的可见性由宿主控制 |
| 指定消息 Fork、Git worktree | 触发指定回复已有的原生 Fork。没有原生按钮的历史回复、额外的逐消息按钮及 Shift+点击手势尚未覆盖 |
| 历史热力图、缓存命中率和速率 | 已支持旧账本、累计、缓存率、TTFT、耗时、速度中位数。桌面额度通过原生入口查看。CLI 可单独上报实时快照 |
| 桌面上下文与缓存告警、Markdown 单波浪线修复 | 已提供最近调用上下文快照、缓存提醒、脱敏的错误分类和可复制的 /compact。桌面顶栏实时上下文和聊天 Markdown 修复尚未移植 |
| 双源升级 | Google 宿主、GitHub 稳定版均可检查，经用户确认后同步或下载安装。 |
| 多账号冷切换、Remote SSH 增强 | 仍使用官方登录与 SSH 流程，尚未移植 macOS 账号冷切换及远端增强 |

CI 在 Windows x64 上验证原生安装与卸载、故障回滚、签名和启动参数，并运行统计与菜单识别回归。真实账号 OAuth、各版本完整辅助功能树和 ARM64 真机仍需交互验收。[参考仓库](https://github.com/cli117/antigravity-hakimi/tree/632a6d0dc5869f4bb4341965be64f185378625ec)

## 维护者发布

将版本提交推到默认分支，在 Actions 的 **Publish Windows release** 中选择默认分支，输入与 `VERSION` 匹配的版本号（例如 `v0.4.0`）。工作流在 Windows 编译触发时的提交，生成安装 ZIP 和 `SHA256SUMS`。发布前会创建缺失的版本标签并核对产物，已有标签若指向其他提交则会停止。普通源码推送不会触发构建。[发布工作流](.github/workflows/windows-release.yml)
