# 哈基米 Windows 桌面版 0.3.0

从桌面「哈基米」进入 Antigravity 聊天。右击任务栏通知区的「米」图标，可以设置模型快捷键、打开控件中文提示、查看用量、更换图标或检查更新。聊天使用本机 Google 官方桌面程序的独立副本，登录和模型权限由官方客户端处理。

## 下载、安装与升级

源码可从 [main 分支下载](https://github.com/LittleQxy/antigravity-hakimi-windows/archive/refs/heads/main.zip)。带预编译启动器的版本发布在 [GitHub Releases](https://github.com/LittleQxy/antigravity-hakimi-windows/releases)，每个安装包配有 SHA-256。

1. 在 Windows 10/11 64 位安装 [Google Antigravity App](https://antigravity.google/download)，用自己的账号登录。下载页中另列的 Antigravity IDE 属于另一款产品。
2. 将下载的 ZIP 完整解压到新目录。升级旧版时，先保存工作并退出哈基米聊天、用量看板和托盘，再双击新版 **Install.cmd**。安装器找不到官方 App 时，选择含有 `Antigravity.exe` 和 `resources\app.asar` 的官方安装目录。
3. 安装后，桌面有 **哈基米**，开始菜单还有 **哈基米用量** 和 **哈基米维护**。用量统计需要 [Node.js 22 或更高版本](https://nodejs.org/en/download)，安装后重新打开看板。旧版用户如果手动注册过侧栏插件，使用下文的插件命令再安装一次以更新面板。

安装器在本机检查 Google LLC 的 Authenticode 签名，复制官方程序并逐文件比对 SHA-256，以 .NET Framework 的 C# 编译器生成 `Hakimi.exe`。安装位置为 `%LOCALAPPDATA%\Programs\HakimiDesktop`。运行安装器需要允许执行本地 Windows PowerShell 5.1 脚本，以及带有 WPF 辅助功能程序集的 .NET Framework 4.8 或兼容版本。安装脚本使用当前用户权限。

手动指定官方来源时，在解压目录的 Windows PowerShell 中用实际路径运行下面的命令。

```powershell
.\Install.ps1 -SourceDir "$env:LOCALAPPDATA\Programs\Antigravity"
```

如果已从 Releases 下载原始 ZIP 和同版 SHA256SUMS，可在解压目录运行以下命令安装 CI 生成的启动器。将文件路径换成实际下载位置。

```powershell
$archive = "$env:USERPROFILE\Downloads\Hakimi-Windows-0.3.0.zip"
$checksumFile = "$env:USERPROFILE\Downloads\SHA256SUMS"
$expected = ((Get-Content -LiteralPath $checksumFile -TotalCount 1) -split '\s+')[0]
.\Install.ps1 -ReleaseArchive $archive -ExpectedSha256 $expected
```

## 在聊天里使用

### 模型、思考档位与消息分叉

快捷键仅在哈基米副本位于前台、托盘进程运行时生效。模型操作需先展开输入框边的原生模型菜单，并将鼠标留在菜单里。「收藏」保存你指向的可见模型或能辨别所属模型的 Effort 档位。以后在对应菜单中按收藏键选择。

| 默认按键 | 操作 |
|---|---|
| Ctrl+Alt+Shift+1 / 2 / 3 | 保存鼠标所指的选项到对应收藏位 |
| Ctrl+Alt+1 / 2 / 3 | 选择对应收藏位 |
| Ctrl+Alt+N / P | 按可见菜单顺序选择下一个 / 上一个模型 |
| Ctrl+Alt+H | 从快捷轮换中跳过鼠标所指模型，再按恢复。原生菜单仍可选择该模型 |
| Ctrl+Alt+U | 打开当前桌面模型菜单中原有的 View Usage 额度入口 |
| Ctrl+Alt+F | 对焦点所在回复触发原生 Fork。先用 Tab 聚焦目标回复操作栏的复制、评价或 Fork 按钮 |

在「模型与 Fork 快捷键」里点选输入框后按新组合键，再保存。Delete 可清除单项绑定。轮换需要宿主公开可判定的选中状态。选项重名、菜单不可识别或目标回复缺少 Fork 时，客户端会提示原因。Fork 的目标位置及是否提供 Git worktree 取决于宿主版本、界面布局和项目。[Google 对话分叉说明](https://antigravity.google/docs/learn/context-and-tokens/) · [官方设置与界面布局](https://antigravity.google/docs/settings/)

### 中文提示和图标

在托盘勾选「控件中文提示」。鼠标停在哈基米的按钮、菜单、页签或勾选项上约半秒，匹配到本地词典时便显示中文。此版复用了上游 4,678 条静态对照，只读取支持控件的辅助功能名称。悬浮提示用独立浮层显示，聊天正文和宿主界面原文保持原样。[词典来源及许可](localization/NOTICE.txt)

「图标 → 选择并预览」支持 ICO、PNG、JPG。确认预览后，托盘、哈基米用量窗口及自有快捷方式采用新图标。也可一键还原。选择保存在用户外观目录，升级后继续使用。官方聊天窗口和独立托盘入口的图标可能不同。

## 用量、上下文与额度

双击「米」图标或从开始菜单打开「哈基米用量」。选择今天、近 7、30、90 或 365 天，点击刷新或按 Ctrl+R。两个用量面板以本地日期归集去重后的桌面与 CLI 归档。热力图可查看单日用量。模型速度按模型和 Effort 分组，展示每组最近最多 200 条有效样本的速度中位数及桌面、CLI 来源数量。缓存命中率按 Token 加权，仅计入同时记录未缓存输入和缓存读取的样本，界面显示覆盖数。

桌面缓存提醒取所选时段最近一条带用量的桌面调用。只有同一会话、模型及可辨别档位有过缓存命中，且当前未缓存输入达到阈值，才提示检查低命中。首轮、小样本或字段不全均单独标明。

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

托盘启动后及运行期间会定期对比副本与本机官方 App。发现更高版本时，在托盘打开「版本与诊断」，或从开始菜单打开「哈基米维护」。点击「同步桌面副本」，保存工作后退出聊天及其后台进程，维护窗口会等待退出后再校验和替换。维护窗口独立运行，可取消等待。同步只升级桌面宿主。哈基米本体则独立检查本项目的 GitHub 稳定版，发现新版可从维护窗口打开对应的发布页，确认后安装。

「版本与诊断」显示安装路径、来源与副本版本、签名及插件状态。也可以在 Windows PowerShell 中运行以下只读诊断。

```powershell
& "$env:LOCALAPPDATA\Programs\HakimiDesktop\Maintenance.ps1" -Action Doctor
```

哈基米为 Electron 指定独立窗口资料目录 `%LOCALAPPDATA%\HakimiDesktop\Profile`。账号、历史和系统登录链接可能与官方客户端共用。需要区分窗口所属程序时，可在任务管理器中打开文件所在位置。

卸载时先恢复自行配置的 CLI 状态栏，在 Antigravity 插件管理中卸载手动注册的侧栏插件。退出哈基米后，通过 Windows「已安装的应用 → Hakimi Desktop」卸载，或运行 `Uninstall.cmd`。用户资料和历史会保留。如果登录链接仍指向已卸载的副本，完全退出后重新打开官方 App。

## 与 macOS 项目的对应关系

| macOS 原项目功能 | Windows 0.3 |
|---|---|
| 独立安装、健康诊断、自定义图标 | 已实现，图标作用于哈基米自己的 Windows 入口 |
| 界面汉化 | 常用控件悬浮中文提示。整页原位汉化仍有差距 |
| 模型显隐、Effort 与快捷键 | 可收藏、切换并从快捷轮换中排除模型。上下文为当前已打开的原生菜单，原生列表的可见性由宿主控制 |
| 指定消息 Fork、Git worktree | 触发指定回复已有的原生 Fork。没有原生按钮的历史回复、额外的逐消息按钮及 Shift+点击手势尚未覆盖 |
| 历史热力图、缓存命中率和速率 | 已实现本地归档统计。桌面额度通过原生入口查看。CLI 可单独上报实时快照 |
| 桌面上下文与缓存告警、Markdown 单波浪线修复 | 已提供最近桌面调用的缓存提醒。桌面顶栏实时上下文和聊天 Markdown 修复尚未移植 |
| 双源升级 | 分别检查本机官方桌面版本和本仓库 GitHub 稳定版。宿主能同步，哈基米自身更新从发布页下载安装。 |
| 多账号冷切换、Remote SSH 增强 | 仍使用官方登录与 SSH 流程，尚未移植 macOS 账号冷切换及远端增强 |

Windows 真机上的辅助功能树、并排登录、升级和卸载仍待验证。[参考仓库](https://github.com/cli117/antigravity-hakimi/tree/632a6d0dc5869f4bb4341965be64f185378625ec)

## 维护者发布

将版本提交推到默认分支，在 Actions 的 **Publish Windows release** 中选择默认分支，输入与 `VERSION` 匹配的版本号（例如 `v0.3.0`）。工作流在 Windows 编译触发时的提交，生成安装 ZIP 和 `SHA256SUMS`。发布前会创建缺失的版本标签并核对产物，已有标签若指向其他提交则会停止。普通源码推送不会触发构建。[发布工作流](.github/workflows/windows-release.yml)
