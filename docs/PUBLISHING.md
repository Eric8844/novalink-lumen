# 发布

发版的完整顺序见最后一节。**最容易漏掉的是第 2 步（归档上一版本）**：`dist/` 被 `.gitignore` 忽略，下一次 `dotnet publish` 会原地覆盖上一个版本的安装包，覆盖即永久丢失。

发版当次的逐项勾选清单见 [RELEASE-v1.4.1.md](RELEASE-v1.4.1.md)——**清单不等于已发布**，执行发布动作前请把本文件读完。

## 1. 版本号（唯一入口：`scripts/bump-version.ps1`）

版本号没有单一真源：**15 条代码位置 + 3 份整文件替换的文档**。不要手改，用脚本：

```powershell
# 先看会改哪些位置，不落盘
powershell -ExecutionPolicy Bypass -File scripts\bump-version.ps1 -From 1.4.1 -To 1.4.2 -DryRun

# 确认无误再落盘
powershell -ExecutionPolicy Bypass -File scripts\bump-version.ps1 -From 1.4.1 -To 1.4.2
```

权威清单 = 脚本里的代码 `$sites` 白名单 + 文档整文件替换清单（`$docFiles`）。代码位置逐条校验：任何一处文件内容与“期望的旧版本”对不上就立即中止，不会留下改了一半的仓库；文档（README / AGENTS / 本文件）按整文件替换，只跳过 powershell 命令示例里的 `-From/-To` 行。改完只打印 `git diff --stat`，**不自动 commit、不自动打 tag**。

白名单覆盖的位置：

| 位置 | 内容 |
|---|---|
| `src/NovaLink.Lumen/NovaLink.Lumen.csproj` | `<Version>`、`<ApplicationVersion>` |
| `installer/installer.nsi` | `APP_VERSION`、`VIProductVersion`、`Data_Backup_v<上一版>` |
| `Services/Updates/UpdateService.cs` | `CurrentVersion`、资产名注释示例 |
| `Services/Http/HttpService.cs` | `UserAgent` |
| `Services/Minecraft/LaunchService.cs` | 两处 `launcher_version` |
| `Views/ShellPage.xaml`、`MainWindow.xaml` | 侧栏与启动画面版本文案 |
| `Views/Pages/SettingsPage.xaml(.cs)` | 设置页版本与版本策略文案 |
| 文档 | `README.md`、`AGENTS.md`、本文件（整文件替换，`-From/-To` 示例行除外） |

`CHANGELOG.md` 是叙述性内容，**人工写**（脚本会提示遗留）。

勿误改：`csproj` 里 Win2D 的 `Version="1.4.0"`、`Package.appxmanifest` 的 `1.0.0.0`。

**已知白名单缺口**：`src/NovaLink.Lumen.Services/Storage/VersionSourceDetector.cs:23` 的 `TargetVersion`（以及同文件 `:26` 的 `FallbackSourceVersion`）不在 `$sites` 里，`bump-version.ps1` 不会改它——每次 bump 后必须手动同步，发版前用 `Select-String -Pattern '1\.4\.'` 扫一遍该文件。

## 2. 归档上一版本（构建之前）

### 2.1 打附注标签

每个已发布版本都有两个标签：

- 发布标签（例如轻量标签 `v1.4.0`）—— **已发布，永不移动、不删除、不重打**；
- 归档标签 `vX.Y.Z-archive`（附注标签）—— 承载产物 sha256 等元数据。

```powershell
git tag -a v1.4.0-archive 031a2f6 -m "v1.4.0 release archive"
git push origin v1.4.0-archive
```

### 2.2 冻结产物

```powershell
powershell -ExecutionPolicy Bypass -File scripts\archive-release.ps1 -Version 1.4.0 -CheckOnly  # 只校验
powershell -ExecutionPolicy Bypass -File scripts\archive-release.ps1 -Version 1.4.0            # 真归档
```

脚本做的事（顺序不能变）：

1. 版本号默认取 csproj 的 `<Version>`，定位 `archives/<版本>/`；
2. 校验版本标签存在，且指向的提交与 `-Commit`（默认 HEAD）一致；
3. 校验 `dist/NovaLinkLumen-Setup.exe` 的产品版本与版本一致（防止把 1.4.1 的包归档成 1.4.0）；
4. 幂等：`MANIFEST.json` 已存在且安装包 sha256 一致 → 跳过；不一致 → **退出码 2，绝不覆盖**；
5. 复制安装包 + `robocopy /MIR dist/release archives/<版本>/release`；
6. `git archive` 生成 `source-<版本>.tar.gz`；
7. 生成 `SHA256SUMS`（安装包、源码快照、`release/` 全量）；
8. **最后**写 `MANIFEST.json` —— 它存在即代表归档完成；
9. 可选 `-Mirror <目录>` 再镜像一份到外部盘/网盘。

> **1.5.0 起要先同步归档脚本**：`scripts/archive-release.ps1:84` 仍固定找 `dist/NovaLinkLumen-Setup.exe`（`:113` 的报错文案也写死这个名字），而新产物是 `dist/NovaLinkLumen-WinUI-Setup-<版本>.exe`。不改这两个地方，归档会直接失败。`scripts/build.ps1:82` 的产物校验同理。

### 2.3 什么进 git

```text
archives/
  README.md                       进 git
  v1.4.0/
    MANIFEST.json                 进 git（完成标记 + 全部校验值）
    SHA256SUMS                    进 git
    NovaLinkLumen-Setup.exe       不进 git（约 68 MB）
    source-v1.4.0.tar.gz          不进 git
    release/                      不进 git（发布目录全量快照）
```

规则与校验方法见 [archives/README.md](../archives/README.md)。

## 3. 构建自包含版本

```powershell
# 测试版（不写通道时默认 Preview）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 正式版：显式传通道（build.ps1 会把 -Channel 透传给 dotnet publish 与安装器）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -Channel Stable

# 也可以手写 publish（通道参数必须带上）
dotnet publish src/NovaLink.Lumen/NovaLink.Lumen.csproj -c Release -r win-x64 --self-contained true `
  -p:Platform=x64 -p:NovaLinkChannel=Stable -o dist/release
makensis installer/installer.nsi
```

> **通道是编译期写死的**：`NovaLinkChannel` 不传时默认 `Preview`。这个属性必须在**两个工程**里都成立 —— `src/NovaLink.Lumen/NovaLink.Lumen.csproj`（UI/启动器版本号）与 `src/NovaLink.Lumen.Services/NovaLink.Lumen.Services.csproj`（`LauncherChannelInfo` 就住在 Services 里，用 `#if NOVALINK_PREVIEW` 判断通道）。只改 App 工程会让更新器永远按正式版仓库检查，测试版收不到自己的更新。正式发版**必须**显式传 `-p:NovaLinkChannel=Stable`。测试版流程见 6.1。

> **脚本同步状态（1.5.0 起）**：`scripts/build.ps1` 已支持 `-Channel Preview|Stable`、`-NsisPath`、`-SkipArchiveCheck`，并按 `dist\NovaLinkLumen-WinUI-Setup-<版本>.exe` 交叉校验产品版本、打印 SHA256；`scripts/archive-release.ps1` 已适配新产物名（并保留旧名回退，方便归档 1.4.0/1.4.1）；`scripts/bump-version.ps1` 白名单 17 条、共 32 处。`-NsisPath` 本机示例：`"D:\AI service\NovaLink-Lumen-WinUI\tools\nsis\Bin\makensis.exe"`（NSIS 3.13；3.0.4.1 编 250 MB 数据会报 `Internal compiler error #12345: error creating mmap`）。

脚本依次做：

0. **归档闸门**：`archives/` 下除当前版本外最新的目录若缺少 `MANIFEST.json` → 直接报错并提示先跑 `archive-release.ps1`（逃生阀 `-SkipArchiveCheck` 只给无 `archives/` 的 CI 用，本地发版不许加）；
1. `dotnet publish`（自带 `-p:Platform=x64`，slnx 遗留 x86 平台会和 csproj 打架）；
2. 找 makensis（`NOVALINK_NSIS` → PATH → `%ProgramFiles%\NSIS` → `tools/nsis/Bin`）；
3. 编译安装器，并核对产物产品版本与 csproj `<Version>` 一致；
4. 打印安装包路径、大小、SHA256。

单独执行 publish 时命令是：

```powershell
dotnet publish src/NovaLink.Lumen/NovaLink.Lumen.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o dist/release
```

确认 `dist/release` 至少包含：

- `NovaLink.Lumen.exe`
- `NovaLink.Lumen.pri`
- `Assets/AppIcon.ico`
- `Assets/Images/` 下的图标与 Hero 图
- Windows App SDK 与 .NET 运行时文件

## 4. 生成安装包

安装 NSIS 3.0.4+，然后：

```powershell
makensis installer/installer.nsi
```

产物：`dist/NovaLinkLumen-WinUI-Setup-<版本>.exe`（v1.5.0 起文件名带版本号，由 `installer/installer.nsi` 的 `OutFile` 决定，可用 `/DOUT=` 覆盖）。

### 4.1 本机 NSIS 3.0.4.1 生成不了安装包（2026-11-01 实测）

这台机器上的 NSIS 3.0.4.1（`D:\AI service\desktop\.cache\nsis\nsis-3.0.4.1\Bin\makensis.exe`）编译到写输出阶段会失败：

```text
Internal compiler error #12345: error creating mmap the size of 40378334.
Error - aborting creation process
```

用一个 1 MB 的最小脚本复现，报的是 `Can't open output file`；同目录用 PowerShell / .NET 写文件完全正常，
换成 NSIS 3.13 或 **3.10** 立刻成功 —— 属于这个 2019 年的 32 位旧版在新系统上的环境问题，不是脚本问题。

> **2026-11-07 发布 v1.5.2 时的最终结论（推翻上文「与 HIPS 无关」的判断）**：把官方 `nsis-3.10.zip` 便携版解压到
> `D:\AI service\desktop\.cache\nsis\nsis-3.10\` 之后，**在这个目录里运行 makensis 仍然失败**（3.04 与 3.10 都报
> `Internal compiler error #12345: error creating mmap the size of 40378846` / `Can't open output file`，最小空脚本、
> 换 TEMP / dist / 用户目录输出全部复现）；但 PowerShell 自己往该目录写文件、`tar`、复制 exe 都正常。
> 把整份 NSIS 3.10 复制到用户目录后**立刻成功**（253 MB 安装数据、LZMA，约 1 分钟），因此判定为火绒 HIPS
> （`D:\Huorong\Sysdiag\bin\HipsTray.exe` / `wsctrlsvc`）拦截 `desktop\.cache\nsis\` 路径下 makensis 的 mmap 写盘。
> 本机可用的路径是 `%LOCALAPPDATA%\NovaLinkBuild\nsis-3.10\makensis.exe`；`NOVALINK_NSIS` 也应指向这份副本。

绕过办法（本机发版用这条）：

```powershell
# 1) 取 NSIS：chocolatey 的 nsis.portable 包里就是官方 zip（本机已解压过 3.10）
$dst = Join-Path $env:LOCALAPPDATA 'NovaLinkBuild\nsis-3.10'
New-Item -ItemType Directory -Force -Path (Split-Path $dst) | Out-Null
Copy-Item 'D:\AI service\desktop\.cache\nsis\nsis-3.10' $dst -Recurse -Force

# 2) 指给 build.ps1（脚本里已有 NOVALINK_NSIS 候选，无需改代码）
powershell -ExecutionPolicy Bypass -File scripts\build.ps1 -NsisPath (Join-Path $dst 'makensis.exe')
```
> 关键：**不要把 makensis 留在 `desktop\.cache` 里跑**，那份会被 HIPS 拦住 mmap；先复制到用户目录再跑。

`installer/installer.nsi` 的 `StrFunc.nsh` 用法已兼容两版（新版 `${Using:StrFunc} StrStr`，旧版 `!insertmacro FUNCTION_STRING_StrStr`）。
另外：**改 `installer.nsi` 之后必须确认它仍是 UTF-8 带 BOM**（`Unicode true` + 中文注释需要 BOM），
否则 makensis 会报 `Bad text encoding: installer/installer.nsi:1`。

安装器行为：

- 安装到 `%LOCALAPPDATA%\Programs\NovaLink Lumen`
- 写入当前用户卸载注册表项（含 `DataBackupDir`）
- 创建开始菜单启动 / 卸载快捷方式
- 安装前先结束正在运行的 `NovaLink.Lumen.exe`（否则 `File /r` 会因文件占用失败）
- 覆盖旧 Electron 稳定版与旧 WinUI 预览版，**但保留用户数据**
- 升级安装前把现有 `lumen.json` 与 `plugins/` 快照到 `Data_Backup_v<版本>\installer-snapshot\`（失败只记日志，不阻塞安装）
- 删除旧版本目录前做路径守卫：路径为空、等于数据根、或以 `LauncherData` / `\Data` / `Data_Backup` 结尾时**跳过删除**并写安装日志（`%TEMP%\NovaLinkLumen-install.log`）
- 卸载时问两次：第一问是否删除启动器数据（**默认保留**，文案里列出将被删的目录）；第二问是否同时删除数据备份（**默认保留**，建议保留以便回滚）
- 删除安装目录前断言它不等于数据根目录

三条不变量（写进 `installer/installer.nsi` 顶部注释）：

1. 卸载器只能删显式路径，永不出现 `RMDir /r "$LOCALAPPDATA\NovaLink Lumen"` 这类父目录通配；
2. 备份目录永远在 `LauncherData` 子树之外；
3. 升级安装不删任何用户数据。

发布前手动验证：

- 静默安装与普通安装都能完成
- 开始菜单出现“NovaLink Lumen”和“卸载 NovaLink Lumen”
- Windows 设置 → 应用 中能看到 NovaLink Lumen
- 卸载入口能启动卸载程序
- 卸载后用户数据仍存在（除非明确选择删除）
- 卸载第一问选“是”时 `LauncherData` 消失、但 `Data_Backup_v*` 仍在；第二问选“否”时备份仍在
- 旧版本升级后账户与实例仍在
- v1.4.0 正在运行时直接安装 v1.4.1 能完成，且 `Data_Backup_v1.4.0\installer-snapshot\lumen.json` 存在
- 首次启动 v1.4.1 后 `%LOCALAPPDATA%\NovaLink Lumen\Data_Backup_v1.4.0\BACKUP-INFO.json` 出现
- `NovaLink.Lumen.exe --restore-data-backup` 能生成 `LauncherData.rollback-<时间戳>` 并恢复数据

Lens 玻璃 2.0 手动验证（2026-11-07 新增）：

- 逐页看全屏磨砂：首页、发现、库、论坛、设置的卡片都有一层玻璃（发现页日志有 `透镜扫描：卡 N，行卡 M …`，N/M 都应大于 0）；库页滚到 100 行以后每行仍是玻璃带
- 指针在卡片/按钮/弹窗边缘移动时，能看到跟随指针的柔光与沿控件内缘的一道折射光；移开或停住约 0.6 秒后光带消失
- 四处分段栏都只剩「当前选中项」一枚胶囊：发现页「内容 / 启动器插件」、发现页类型栏、论坛「话题 / 动态」、库页四个页签；来回切换不留残影，旧版残留药丸会被清掉
- 设置 →「外观与性能」→「玻璃材质」：五枚挡位胶囊可点，选「自动」或点【重新检测】出现约 1.4 秒的分步扫描动画，结束后显示结果 chip；日志有一行 `自动画质：...`
- 玻璃挡位选「关闭」后只剩背景星空、页面仍可正常点；再切回「自动」会重新检测

插件系统手动验证（v1.4.1 新增）：

> **v1.5.0 起插件默认关闭**：下面这些插件验证都要先在 **设置 → 实验性 →「启动器插件」** 打开并点【立即重启】（或手动重启）；不打开时应验的反而是「插件完全不加载」（见本节末尾 1.5.0 清单第 1 条）。临时也可用 `NovaLink.Lumen.exe --experimental-plugins` 启动一次。

- `NovaLink.Lumen.exe --safe-mode` 能启动，侧栏没有插件导航项，设置页「插件」显示安全模式横幅，点「重新启用」后重启恢复
- `NovaLink.Lumen.exe --no-plugins` 与设置 `NOVALINK_SAFE_MODE=1` 同样不加载插件；正常启动时不出现安全模式横幅
- 把 `docs/plugin-template/` 下编译好的 `hello.world` 插件复制到 `%LOCALAPPDATA%\NovaLink Lumen\LauncherData\plugins\hello.world\`，重启后侧栏出现插件导航项，点开能看到插件页面（不是“插件页面加载失败”）
- 把 `docs/plugin-template/script-hello/` 复制到同一插件目录，重启后设置页「插件」列表出现「脚本示例」；日志搜 `plugin:script-hello` 能看到初始化日志，且 `runCount` 每次启动 +1
- 脚本钩子生效：`onTextReplace`/`onNotification`/`onDownloadRequest` 至少各验证一次实际效果（改文本、屏蔽通知、改写下载地址）
- 故意写坏 `scripts/main.js`（例如 `throw new Error("boom")`），启动器仍能正常启动，设置页该插件显示加载失败原因，日志有 `脚本执行失败：`
- 卸载启动器并选择删除数据后，`Data_Backup_v*` 仍在；插件目录随 `LauncherData` 删除，但备份里的 `plugins/` 快照可找回
- 在设置页停用某插件后重启，导航项消失；重新启用后恢复
- 「安装插件包…」选一个 `.lumenplugin`：弹「插件已安装」，插件目录出现 `plugins/<id>`，重启后列表里出现该插件
- 对同一文件再点一次「安装插件包…」：弹「无法安装这个插件」并提示先删除旧目录（不覆盖、不报异常）
- 故意改坏包内 `plugin.json`（删字段/坏 JSON）再装：给出中文原因，插件目录里不留半成品，启动器不崩
- 发现页「启动器插件」商店：断网或 GitHub 不可达时显示空态与中文提示（不崩、不卡死），有缓存时先显示缓存内容
- 在商店里安装一个插件（例如模板仓库）：提示安装成功，`plugins/<id>` 出现，重启后插件生效并在列表里可见
- `--dev-mode` 启动后，设置 → 插件 → 开发者工具点「选择源码目录并打包…」选 `docs/plugin-template`：约 10 秒内显示「已打包并安装」，`docs/plugin-template/dist/hello.world.lumenplugin` 生成
- 插件正在运行时再打包一次同名插件：不弹异常，提示「已打包，重启后替换」；点【立即重启】后新进程日志出现「旧版本插件目录已挪进回收站」与「已应用排队中的插件更新」，插件页面正常打开，`plugin-updates` 清空、`plugin-trash` 为空
- 插件越权读取被拒（信任边界）：先打开 `<数据根>\lumen.json`，确认 `accessToken` / `refreshToken` / `novalinkToken` / `forumToken` 四个字段都是 `enc:` 开头的密文、没有明文令牌；再深度验证——临时给 `docs/plugin-template/Hello.World.csproj` 加一条对 `src\NovaLink.Lumen.Services\NovaLink.Lumen.Services.csproj` 的 `ProjectReference`（同样 `Private=false`），在 `HelloPlugin.Initialize` 末尾加 try/catch 调 `new SecretProtector().Unprotect("x")`，打包安装后重启；日志应出现「信任边界生效：插件不能读取启动器保存的账户凭据…」，**不应**出现「守卫失效」。验证完撤掉这两处临时改动

第三方论坛与弹窗玻璃手动验证（v1.5.2 重写）：

- 论坛页只剩「苦力怕论坛 / MineBBS」两个站点 chip，不再出现 Hypixel / SpigotMC；两站切换后左栏分别是约 36 条与 21 条主题，页面里不再有网页边框、站点导航或广告
- 苦力怕论坛点开任意主题：右栏原生显示标题、版块、作者、时间、正文、图片与回复，文字可选中；MineBBS 未登录点开主题时显示「正文需要在社区页面内查看（可能需要登录）」与【登录后重试】【浏览器打开】，不得显示空白或直接崩溃
- 点【登录社区】弹出启动器玻璃弹窗内嵌站点登录页；勾选「保持登录状态」登录后关闭弹窗，按钮文字变成社区用户名；**退出并重启启动器**后按钮仍是用户名，不要求重新登录（Cookie 保存在 `%LOCALAPPDATA%\NovaLink Lumen\WebView2`）
- 登录 MineBBS 后再点同一主题：右栏应能原生显示正文；若站点仍返回登录墙，至少保留中文兜底与【登录后重试】，不能静默失败
- 【发帖】【在社区回复】打开的是同一登录态的社区页面弹窗；发布后关闭弹窗，列表与详情能刷新到新内容（站点审核/验证码由站点页面自己处理）
- 论坛页右上【刷新】回到列表顶部，第一条主题卡不被「最新主题」标题裁掉；【浏览器打开】唤起系统浏览器；离开论坛再回来，任务管理器里 msedgewebview2 子进程随离开回落到进入前的基线
- WebView2 缓存写在 `%LOCALAPPDATA%\NovaLink Lumen\WebView2\EBWebView`，安装目录下不出现 EBWebView
- 按钮视觉巡检（深色与浅色）：登录/刷新/浏览器打开/发帖/站点 chip/弹窗主次按钮都是同一套 11~12px 圆角矩形 + 玻璃底 + 1px 玻璃边，不允许出现高度一半的胶囊或椭圆；悬停与按下有轻微位移/缩放，不出现分层重影
- 深色背景连续停留 10 分钟（首页 + 论坛 + 库来回切）：方块地面动画仍连续，任务管理器 CPU 不随时间递增、内存不持续上涨；切到后台或最小化后 CPU 回落到接近 0
- 库页按住滚轮/触控板连续向下滚，同时把鼠标在页面空白和列表上来回移动：带 `--perf-hud` 时「背景」应保持约 45~50fps，不应跌到 20~30fps 后不恢复；把鼠标停在窗口内不动 10 秒也不应降档
- 把鼠标移出启动器窗口并静音等待 8 秒：背景允许降到约 45fps（HUD 显示约 40）；鼠标移回窗口后 1~2 秒内回到约 50fps
- 设置 → 账户与右上头像菜单都不再出现「NovaLink 登录」「绑定 / 解绑 Microsoft」；Microsoft / 离线 / LittleSkin 登录仍正常
- 模组详情、删除确认、快讯等任意弹窗：深色与浅色下正文都没有背后卡片文字叠影，弹窗按钮是玻璃底 + 1px 玻璃边，顶部柔光仍在

性能 HUD 手动验证（2026-11-14 新增）：

- 用 `NovaLink.Lumen.exe --perf-hud` 或先设 `NOVALINK_PERF_HUD=1` 再启动：窗口左下角出现「PERF HUD」，面板在主页/版本/发现/库/论坛/设置都保持可见，且鼠标能穿过面板点到后面的卡片与按钮
- 「背景」行的 FPS 与帧时间应互相吻合（约 `FPS = 1000 / ms`）；打开/关闭「玻璃材质」或切换页面时数值会变化，但不应长期卡在 `--.-`
- 「窗口」行显示启动器合成帧率与帧时间，以及最近窗口内最慢 1% 帧换算的 1% Low；窗口最小化后数值停止刷新，恢复前台后继续
- 按 F9 面板隐藏，再按 F9 重新出现；F9 不应触发页面导航、搜索框输入或浏览器默认行为
- 关闭 HUD 后（重启不带 `--perf-hud`）不应残留面板；`lumen.json` 中不应出现任何 perf-hud 配置项
- 带 `--perf-hud --fps-limit 60` 启动：HUD 标题显示「背景锁 60」，指针在窗口内静止 10 秒以上背景仍按 60 上限出帧、不再掉到 45 档；实际 FPS 可能低于 60（单帧超过 16.7ms 时），但不应超过 60
- 带 `--fps-limit 30` 启动：背景 FPS 应接近 30（允许 27~30），窗口行仍显示显示器合成帧率（不受此参数影响），确认该参数只限制背景

页面加载与流畅度手动验证（v1.4.1 新增，v1.5.2 按虚拟化列表更新）：

- 进入「库」（100+ 模组的实例）：0.3 秒内出现转圈 + 「正在扫描模组...」+ 骨架条，随后列表快速出现；加载期间拖动窗口、切换左侧导航、看背景方块地面都仍然在动
- 依次进「版本实例 / 首页 / 发现（内容与启动器插件两个分段）/ 论坛 / 库」，每页都有对应的中文加载提示，加载完成后自动收起，不残留遮挡层
- 在「库」里切换 模组 / 世界 / 资源包 / 光影 四个 tab：不再整屏卡住，切换后列表立即出现；把 100+ 行的模组列表滚到最底部再滚回顶部，行卡、图标、玻璃样式都正常，不出现空白行
- 发现 → 原版游戏 → 点开「快照版」（750 个版本）：点击后立刻展开，启动器不卡死、鼠标能继续操作；组内滚动只渲染视口附近的行，滚到底部也不掉帧；「正式版」「远古版」「愚人节版」同样能正常展开
- 发现 → 内容：点一次「加载更多」，页脚计数从「已显示 18 / …」变成 36，列表不回跳到顶部，新卡片接着原有位置出现；继续滚动三列卡片不变形
- 发现 → 启动器插件 / 服务器：列表、三列服务器卡与「加载更多」正常；断网时仍显示中文空态或缓存，不卡死
- 版本实例页：12 个实例时左侧列表选中态正确；安装更多实例后，滚动左侧列表选中项仍能高亮，右侧详情跟着切换
- 版本选择弹窗（安装模组时选版本）：某个加载器版本较多时，弹窗内该组有独立的滚动区，展开与滚动不卡；选中版本后按钮状态正确
- 快速连点两个页面（例如点了「库」马上点「发现」）：旧页面的渲染被丢弃，不会把卡片加进错误的页面，也不抛异常

快讯与音乐台手动验证（v1.4.1 新增）：

- 首页快讯：点开一条**没有 `readMoreLink`** 的条目（官方更新日志条目只有 `contentPath`），「在浏览器打开」按钮应**完全隐藏**（不是置灰）；正文上方先出现「正在读取正文…」，读到后整段替换为官方 JSON 的 `body`（纯文本、可滚动、可选中复制），状态行收起；不弹任何错误框
- 首页快讯：断网点开任意一条无链接条目（或正文 404）：正文读取失败后回落到摘要，状态行变成「这条快讯暂时只有摘要，稍后再试或到官网查看。」，仍然不弹错误框；代码层面相对路径 / `ms-appx:` 等非 `http(s)` 链接同样按“没有链接”处理（`NewsDialog.ResolveHttpLink`）
- 首页快讯：点开一条**带合法链接**的条目，点「在浏览器打开」能唤起默认浏览器并跳到原网页，成功后弹窗关闭；若系统没有默认浏览器导致唤起失败，弹窗内出现一行可选中复制的「没能唤起浏览器，可以手动复制链接：…」，不叠第二个对话框
- 音乐台：鼠标移到右下角音乐面板上，面板放大到 1.05 倍（约 180ms）并在控制条上方展开详情（进度条、当前时间 / 总时长、`第 N / M 首 · 播放方式 · 音量 X%`），控制按钮位置不动；等 3 秒确认进度条在走、时间在变（约 450ms 刷新一次）；移开鼠标后恢复原尺寸且播放不中断
- 音乐台：暂停播放后悬停，进度条停在当前位置不继续前进；切到下一首后「第几首共几首」与总时长同步变化；把曲目清空后再次显示，详情区回到收起态

上次启动与游玩记录（v1.4.1 修复）：

- 先记下版本页某实例的「最后启动」值（新装用户是「尚未启动」）；点「开始游戏」等游戏真的进到主菜单，再退出游戏
- 版本页该实例「最后启动」变成刚才的时间、列表右侧变成「刚刚」，详情卡与首页「上次游玩」同步更新；实例列表按最近启动排序时该实例排到最前
- `<数据根>\lumen.json` 的 `instanceMeta.<实例 id>` 出现 `lastPlayed`（毫秒时间戳）与随游玩时长增长的 `playtimeMs`；游戏退出后当前页面自动刷新一次
- 反例：把 Java 路径指到一个不存在的位置再点「开始游戏」，启动失败时 `lastPlayed` **不应**被改写（只有进程成功起来才算一次游玩）
1.5.0 手动验证（实验性插件开关 / 音乐台 / 快讯）：

- 插件实验性开关默认关闭：没有打开过开关时，**设置 → 实验性 →「启动器插件」为关**；侧栏没有插件导航项、「发现」页没有「启动器插件」商店分段、设置左侧分类里没有「插件」；日志只有一行 `[INFO] [plugins] 实验性功能未开启：本次不加载任何插件。`；已存在的 `plugins\<id>` 目录与插件数据（如脚本插件的 `settings.json`）仍在、未被删除
- 打开开关并重启：插件导航项与「发现 → 启动器插件」恢复，设置页「插件」列表能看到已安装插件；再关闭并重启，入口消失但插件目录与数据仍然保留（重新打开即恢复）
- 命令行优先：实验性开关打开时，`NovaLink.Lumen.exe --safe-mode`、`--no-plugins` 或 `NOVALINK_SAFE_MODE=1` 仍然不加载任何插件，设置页显示安全模式横幅
- 音乐台拖动进度：悬停展开详情后拖动进度滑块（`MusicProgress`），播放位置实时跟随（时间文本同步变化）、松手后继续播放；暂停状态下拖动也能定位，恢复播放从新位置开始；拖动期间不会被 450ms 自动刷新拉回去
- 音乐台音量：拖动音量滑块时声音大小实时变化、右侧百分比同步；鼠标移开收起详情时把值写回 `<数据根>\lumen.json` 的 `MusicVolume`，重启启动器后音量保持
- 音乐台浮层按钮可点：详情展开状态下点【上一首】/【播放暂停】/【下一首】都有反应，进度与音量滑块也能拖动（修复前详情区整块不可命中，出现“悬停后点不动”）；点音乐台空白处也能展开/收起详情（悬停不一定触发时用这个）
- 音乐台滑块外观：两条滑块都有可见的灰色轨道 + 薄荷色圆点滑块，已播放部分为薄荷色（不是系统默认的细蓝条）；音量百分比与 `lumen.json` 的 `MusicVolume` 一致、不为 0（曾经保存成 0）
- 音乐台收起：再次点击音乐台时，外框高度与内容透明度一起过渡，不应出现「进度条先消失、外框停一下再收起」的两段式
- 卡片点击与悬停：在首页/版本/发现卡片上来回悬停并点击，不应出现缩放抖一下、位置跳一下的抽搐（进入只做一次上浮 + 放大）
- 快讯图片：点开一条正文含图片的快讯，图片按原始比例完整显示（最大高度 240，不裁切、不拉伸变形）；点击图片打开全屏预览（黑底铺满窗口），点【关闭预览】/点空白处/按 Esc 都能关闭；预览里只有这一张图，没有左右切换；图片地址坏掉时预览显示「该图片无法显示」

浅色与液态玻璃手动验证（v1.5.0 新增）：

- 设置 → 外观与性能 → 主题切「浅色」后逐页浏览：首页 hero 上的文字仍是浅色（压在照片上）、四张主卡有描边与顶部高光、分类 chip 与下拉框可读；**账户下拉菜单（右上角头像）文字为深色、能看清**（修复前是白底白字）
- 浅色下点开任意一个模组详情：正文与「English original」为深色可读；简介翻译超过 4 秒时出现「暂时没有中文简介，请直接看下方英文原文。」而不是一直卡在「正在翻译简介…」
- 浅色下打开插件商店：「启动器插件」的卡片不再是纯白平块，有边界与一点玻璃质感；主按钮为强调色深字
- 任意弹窗（模组详情/快讯/插件文档/删除确认）边缘与正文区都有玻璃层与 1px 顶高光；浅色下正文不透明到能读、深色下仍能看到背景方格透出
- 主题切回深色后重复上面几项：对比度、玻璃、高光都正常（浅色改动不能把深色改坏）
- 浅色下打开「选择版本」弹窗（发现 → 任意模组「简介」→ 版本行）：折叠标题、版本行、类型标签（游戏 / Fabric）、选中行与底部「点击任意版本本应用…」都能读清（修复前是灰底灰字）
- 浅色下点开论坛任意话题详情：「返回话题」是浅底细边按钮而不是灰块，话题卡只有一层边框，回复区淡玻璃；深色下同样能读
- 各页内容区右侧滚动时不压住文字：首页/版本/发现/论坛/库/设置滚到最底，最后一列文字与滚动条之间有留白

插件删除与实时刷新手动验证（v1.5.0 新增）：

- 设置 → 插件 → 某个插件行右侧【删除】：弹二次确认「确定要删除「X」吗？插件文件会被移除，它保存过的数据会保留在插件数据目录里。」；确认后该行消失、左侧导航对应的插件项同步消失、提示「已删除「X」，插件文件和列表项都已移除。」
- 插件正在运行时删除：日志出现「旧版本插件目录已挪进回收站」，目录被整体改名进 `plugin-trash`（**不会**出现只剩 dll、plugin.json 已被删的坏目录）；下次启动 plugin-trash 与 plugin-deletes 都被清理，且 `plugin-data\<id>` 仍在
- 在资源管理器里往 `%LOCALAPPDATA%\NovaLink Lumen\LauncherData\plugins` 新建一个合法插件目录：几秒内设置页插件列表自动多出一行、左侧导航出现新入口，提示「插件目录有变化，列表已自动更新。」（不需要重启）
- 在资源管理器里删掉一个插件目录：几秒内该行消失、导航项消失；插件在后台写自己的缓存/设置文件时**不应**触发刷新（日志里没有「插件目录已变化」）
- 库页：往当前实例的 mods 目录丢入一个 jar，约 1 秒内列表自动多出一行（不需点刷新）；删掉则消失

主页 3D 人物与卡片高光手动验证（v1.5.2 新增）：

- 卡片顶部不再有横线：首页（hero / 继续旅程 / 账号 / 版本实例 / 快讯）、版本页（列表卡 / 详情卡 / 实例信息卡）、库页、发现页、论坛页的卡片顶边只能看到玻璃描边，**没有**单独一条 1.5px 亮线
- 弹窗顶部是柔光而不是硬线：打开模组详情、快讯、插件文档任一弹窗，顶部过渡是渐变白光（60px），浅色下不像被裁一刀
- 主页账号卡右上有方块人：人物与账号皮肤一致（微软账号看在线皮肤、离线账号看本地上传的皮肤）；缓慢左右转身并轻微起伏；脚下有投影、身后有很淡的薄荷光；右上角箭头按钮不压在头上
- 切到没有皮肤的离线账号（设置 → 账户里选一个纯离线号）再回首页：人物变成默认史蒂夫（棕发、青绿上衣、蓝裤），不只是灰块
- 皮肤坏掉或断网：日志出现「加载皮肤失败，改用默认皮肤」，界面回落史蒂夫，不出现空白/黑块
- 浅色与深色各看一次：人物在浅色玻璃上没有发灰、在深色上不过曝；关掉再开启动器，人物立刻按当前账号皮肤显示（缓存命中，无长时间空窗）

Lens 玻璃材质手动验证（v1.5.2 新增）：

- 深色主题：卡片是「薄烟灰玻璃」而不是一块发白的板子 —— 能透出背后方块的模糊轮廓，正文对比度足够；浅色主题是「高调奶白玻璃」，白而不过曝
- 卡片边缘只有一圈细描边 + 1px 内侧顶部高光，按下/悬停/拖动时不出现「多出一圈边」或两层轮廓（旧版位移折射会把边缘像素往内拉）
- 设置 → 外观与性能 →「玻璃材质」：只剩【画质自适应】【边缘高光】【镜面反射】三项，不再有「折射强度」「色散」滑杆；说明文字提到「一次模糊采样」
- 关掉玻璃（画质选「关闭」）后界面仍可用：只保留背景星空与薄雾，不出现黑块或整层消失
- 大窗口（>=1800 宽）与 4K 下滚轮滚动时不卡顿、拖动窗口时卡片内的模糊跟随而不是拖影

Lens 折射着色器手动验证（v1.5.2 开发中新增）：

- 深色主题发现页：18 张 Modrinth 卡每张都能透出背后方块的轻微弯折，卡片内无白色滤镜/白雾，边缘只有一圈很细的原生 1px 冷白/青色描边（不是粗白边或 shader 亮边）
- 库页 58+ 行模组：每行都有一条独立玻璃带，行内背景只轻微弯折，不能整行糊成竖条；滚动时行卡边缘不拖亮边
- 设置页大面板：面板明显是透明玻璃（能看到背后的方块与光晕），正文对比度仍够读；弹窗同理
- 浅色主题重复以上三项：玻璃变奶白但仍能透出背后内容，边缘描边不刺眼

库页滚动与玻璃时序手动验证（v1.5.2 新增）：

- 库页选一个有 70 行以上模组的实例，滚轮往下滚 10 格：「模组 / 全选 / 批量启用 / 删除选中」那一行与更上方的标题区不应出现任何行卡形状的淡玻璃带或描边（旧版往上滚会把行卡透镜画到标题栏，出现「上滑后的鬼影」）
- 滚到列表中部再一路滚回顶部，标题区始终干净；深色、浅色主题各看一次
- 切换实例或点库页四个页签让列表重新渲染：行卡出现的第一帧就应带玻璃（不能先看到一层透明底、过几百毫秒才补玻璃）
- 发现页与设置页滚动同样不得出现残影（滚动视口裁剪不能把该画的玻璃也裁掉）

库页统计手动验证（v1.5.2 新增）：

- 库页统计行显示的是**当前实例**的数字（例如「76 模组 · 4 世界 · 7 资源 · 占用 2.4 GB · 12 个实例」），切换「当前实例」下拉后数字立刻变成新实例的统计（不能用旧数字，也不能一直显示全库合计 545 模组）
- 往当前实例的 mods 目录丢一个 jar / 删掉一个：列表自动刷新的同时，统计里的模组数与占用一起变
- 点【刷新】与切页签后统计保持与当前实例一致

音乐记忆与加载提示手动验证（v1.5.2 新增）：

- 记住上次听到哪里：播放音乐 → 拖到 01:30 左右 → 点【暂停】→ 正常关闭启动器 → 重开：音乐台显示同一首歌、同一时间点（约 01:30），并且**保持暂停**、不会自己响；点播放后从该位置继续
- 暂停状态被正确记住：关闭时的日志那条「保存播放状态：曲目 0，位置 90 秒，播放中 False」要与界面一致（曾经明明暂停却写了 True，重启后自动响）
- 播放中退出：上次是在播放，重开后自动从原位置继续（“启动时自动播放”为开时）
- 设置 → 外观与性能 → 背景音乐卡片：两个开关「记住上次听到哪里」「启动时自动播放」都在，切换后立即写进 lumen.json 的 musicRememberPosition / musicAutoplay；关掉「记住」后再重开启动器，音乐回到第一首从头开始
- 发现页加载只剩一套：进入「发现」时页面上只能看到一条居中加载提示（转圈 + 正在读取 Modrinth 资源…），筛选栏下方**不应**再出现骨架卡或第二层加载动画；约一秒后直接上内容
- 原版游戏页（发现 → 原版游戏）同样只有一套加载提示，不会骨架卡与居中提示同时出现
- 切歌不卡：连续点【下一首】数次，界面保持可点（同时点左侧导航能立刻切页），进度与标题正常更新；日志里每次都有「频谱分析已连接：…」

崩溃弹窗 / 一键修复 / 高性能回退手动验证（v1.5.2 开发中新增）：

- 进度条走到 100% 且游戏窗口出现后，进度弹窗的标题应变成「实例运行中」、副标题「游戏已进入，关闭游戏后本任务才会结束」、阶段「运行中」，进度中心（右下角小卡）显示 100%；**不得**停在 58%（旧版把「启动完成」和「进入游戏」混成一个阶段）
- 游戏启动后立刻用任务管理器结束 java.exe：约 2-5 秒内弹出「游戏崩溃了」，标题下是「<实例名> · 退出码 -1」，正文有诊断说明（日志匹配不到特征时用兜底文案「游戏进程以退出码 -1 结束，日志里没有匹配到已知的崩溃特征。…」），按钮为【查看日志尾部（N 行）】【打开完整日志】【关闭】【一键尝试解决】
- 进度弹窗还开着时触发崩溃：崩溃弹窗必须能盖到最上层（不被「弹窗被占用」吞掉），日志不应出现「弹窗被占用，无法展示崩溃详情」
- 点【一键尝试解决】：出现「已尝试修复」结果弹窗，列出实际做过的步骤（清理原生库缓存 / 重新校验并补齐游戏文件 / 高性能模式是否改动），失败时说明原因而不是静默
- 设置 → 游戏与 Java 底部「游戏内高性能优化」：开启后启动游戏，lumen.json 的 inGamePerformance=true 且启动参数含 G1GC；开启状态下让游戏崩溃，重开设置页开关应自动变回关，并出现横幅「上次因游戏崩溃已自动关闭（原因：…），可以重新开启。」+【清除提示】；点【清除提示】后横幅消失且 lumen.json 的 inGamePerformanceRollbackReason 被清空
- 发现 → 服务器：hero 卡是「寻找服务器游玩」+ 搜索框，下接类型 chips（全部/生存/空岛/起床战争/PvP/创造/模组/更多类型）、「同一局域网」「我的收藏」两张并排卡，然后是三列服务器卡；状态行显示「已加载 N 台服务器，其中 M 台现在在线」
- 点【加载更多】：追加下一页（每页 20 台），底部显示「已显示 N 台 · 第 X 页」；搜索一个关键词再搜索空字符串应回到目录第一页；断网时显示中文错误 + 【重试】，不抛未处理异常
- 服务器卡点【详情】：弹窗显示地址/版本/MOTD/在线人数/延迟，可【复制地址】【加入收藏】；收藏后出现在「我的收藏」，重启启动器仍在

滚动折射时序手动验证（v1.5.2 开发中新增）：

- 发现页长列表用滚轮快速下滚：滚动过程中卡片内仍有折射玻璃（不能退化成无模糊的薄雾），边缘的 1px 原生描边与折射全程都在；玻璃不能整层消失再出现，也不能出现亮边拖在卡片后面
- 停手后玻璃与卡片位置一致，卡片边缘没有残留的亮边或旧位置的重影
- 库页 70+ 行模组列表、版本实例列表同样快速滚动，行卡不得出现亮边拖影；短行卡的折射不能强到把背景糊成竖条；浅色主题重复一次

性能与资源回收手动验证（v1.5.2 开发中新增）：

- 200Hz 屏幕上停在发现页空转 5 秒，`NovaLink.Lumen` 的 CPU 时间应从旧版约 8 秒降到约 4~5 秒；界面滚动、玻璃与分段栏动画仍流畅，不能出现明显掉帧或玻璃消失
- 发现页点两次【加载更多】后切到设置再切回发现：结果区回到首屏 18 张（底部显示「已显示 18 / …」），不出现空白、重复卡片或禁用状态的【加载更多】；进程内存不应随来回切换持续线性上涨
- 严格页面回收（v1.5.2 开发中新增）：在首页与库页之间用鼠标来回切 8 次（不要用 UIA 自动化点击，UIA 本身会让被测进程多出 Event 句柄），每次进入库页选择框应能正常勾选、点「全选」变成「已选 58 项」；任务管理器里句柄数不应再每次 +40，托管堆可用 `dotnet-dump analyze` 的 `dumpheap -stat -live` 看到总量只有几 MB；原生内存仍可能缓慢上涨，属当前已知遗留
- 库页自定义选择框：未选中是 20×20 细边圆角方框，选中后填主题色并显示对勾；点行首切换只影响该行，点「全选」在「全选 / 已选 N 项」之间切换；勾选后「批量启用 / 批量禁用 / 更新选中 / 删除选中」才可点
- 空闲内存回收：停在首页 10~20 秒不动，任务管理器的工作集应稳定在约 45~55 MB（发现页玻璃持续重绘，可能 48~65 MB）；最小化 10 秒后应降到约 10 MB 以内，恢复窗口 2~3 秒内回到正常值且界面不闪、不白屏。专用字节（提交大小）约 200 MB 属 WinUI 3 + .NET + Win2D 的正常下限，不要用 50 MB 工作集去要求私有提交
- 后台与自适应帧率：窗口被其它应用盖住或最小化时，CPU 占用应明显下降（全屏 Win2D 停止）；前台不动 1.5 秒后动画仍按时间轴播放但刷新降到 60fps，静音且静止 8 秒后降到 30fps；鼠标移入、滚轮、按键或点任意控件后应立即回到 120fps，不能出现动画卡住或玻璃停止更新
- 性能回归：首页空转 10 秒的 CPU 时间约 2.8~3.0 秒（旧版 5.33 秒），发现页滚动/玻璃/分段栏动画保持流畅；任何页面都不得因为回收或限帧出现文字发虚、卡片位置跳动、音乐进度不更新

AI 辅助手动验证（v1.5.2 开发中新增）：
- 设置 → AI 辅助：分类在「实验性」与「关于」之间，面板标题「AI 帮忙看报错」；「选择模型」列表默认只有一行「NovaLink 内置 GLM / 不用填密钥，开箱即用」并标「正在使用」；**不应出现网址、模型名、密钥输入框等技术字段**
- 点【添加模型】：弹窗标题「添加模型」，含「常用服务（可选）」下拉（自己填写 / 智谱 GLM / OpenAI / DeepSeek / 月之暗面 Kimi / 阿里云百炼（通义）/ 硅基流动）；选一个常用服务后网址与模型名自动填好，名称空时填服务商名。字段为名称、网址、模型名、密钥（可选）。校验：名称空提示「给这个模型起个名字吧…」；网址不是 http/https 提示「网址要以 http:// 或 https:// 开头。」；模型名空提示「模型名不能为空，服务商文档里能找到。」
- 保存后列表出现新行并标「正在使用」，状态为「已切换到「<名称>」，可以直接点「测试连接」。」；重启启动器后仍选中该模型、行仍保留；点内置行立刻切回，状态「现在用的是 NovaLink 内置 GLM，不用密钥，直接可用。」
- 自定义行右侧有【编辑】【删除】：编辑可改名称/网址/模型名/密钥，保存后列表名称即时更新；删除弹「删除模型 / 只从这台电脑上移除，不会影响服务商那边的密钥。」，取消不生效，确认后行消失；若删的是当前模型，自动切回内置并同步状态
- 点自定义行上的【编辑】【删除】不应顺带切换模型（行本身负责选中，按钮点击必须被吃掉）
- 内置模型点【测试连接】：不填任何密钥也应返回「「NovaLink 内置 GLM」连接正常（N 秒）：…」；`%LOCALAPPDATA%\NovaLink Lumen\LauncherData\ai.json` 里不应出现内置 Key 的明文；用户自己填的密钥只写在本机 ai.json
- 旧配置迁移：把 `ai.json` 改成 `Provider` 为 `zhipu`、BaseUrl `https://open.bigmodel.cn/api/paas/v4`、Model `glm-4-flash-250414`、无 Profiles，重启后列表应出现一条「智谱 GLM」并选中，状态「现在用的是「智谱 GLM」。」；没有地址/模型的旧配置回落到内置模型
- 自己添加的模型没填密钥时：点【测试连接】应显示「这个模型还没填密钥：设置 → AI 辅助 → 编辑它，补上密钥。」，不抛未处理异常；崩溃弹窗仍有【让 AI 看看】，点了只显示上面这句提示
- 配置好任一模型后让游戏崩溃：点【让 AI 看看】→ 按钮区变成「AI 正在看…（通常 5–20 秒）」→ 弹窗内出现分析文本（可选中）+【复制这段】+【再看一次】+「AI 说的，仅供参考」；**不应**另弹第二个弹窗
- 脱敏：日志里带 `--accessToken`、`--uuid`、`access_token`、`session`、`api_key`、`Bearer`、`C:\Users\<用户名>\` 与 UUID 的行，发出去前都应变成 `<已隐藏>` / `<用户>` / `<uuid>`
- 失败文案应是大白话，例如「连接不上：检查一下网络，或者看看模型填的网址对不对。」「这个模型没有权限，或者密钥不对：设置 → AI 辅助 → 编辑它，重新填一下。」「AI 想了 75 秒还没好，可能是网络慢或排队，稍后再试。」「AI 那边暂时出错（HTTP N），稍后再试。」；这些情况都不应抛未处理异常，可【再看一次】
- 关闭「让 AI 帮忙」开关后崩溃弹窗不出现 AI 区域，但已添加的模型保留；重新打开后仍在
- 浅色主题（浅色 · 日光玻璃）下检查 AI 面板：模型行、选中边框、「正在使用」、添加/测试按钮与隐私说明都应清晰可读


## 5. 计算校验值

```powershell
Get-FileHash dist/NovaLinkLumen-WinUI-Setup-<版本>.exe -Algorithm SHA256
```

把 SHA256 写入 Release 说明。

## 6. GitHub Release（双资产，硬要求）

> **v1.5.0 起：产物文件名已自带 `WinUI` 与 `-Setup-<版本>`，只需上传一份 `NovaLinkLumen-WinUI-Setup-<版本>.exe`。** 下面的“上传两个资产”是为仍在使用 v1.4.x 的老客户端保留的历史流程；测试版见 6.1。

1. 创建与 `<Version>` 一致的 tag，例如 `v1.4.1`。
2. 上传**两个**资产：
   - `NovaLinkLumen-Setup.exe`（NSIS 原始产物，文件名不带版本号）
   - `NovaLinkLumen-WinUI-Setup-1.4.1.exe`（把同一个文件 `Copy-Item` 改名，内容一致）

   ```powershell
   Copy-Item dist/NovaLinkLumen-Setup.exe dist/NovaLinkLumen-WinUI-Setup-1.4.1.exe
   ```
3. Release 说明包含：更新内容、系统要求、SHA256（两个资产相同）、已知问题。
4. 确认 `releases/latest/download/NovaLinkLumen-Setup.exe` 与 `releases/latest/download/NovaLinkLumen-WinUI-Setup-1.4.1.exe` 都能 302 到最新资产。

**为什么必须双资产**：应用内更新器 `UpdateService.cs:52-55` 只接受文件名含 `WinUI` 或匹配 `-Setup-\d+\.\d+\.\d+` 的 exe，而 NSIS 产物叫 `NovaLinkLumen-Setup.exe`，两者匹配不上 —— 这是 v1.4.0 自动更新永远判定“已是最新”的根因之一。只传一个资产，存量 v1.4.0 客户端就永远收不到 v1.4.1。代价是一次 release 约 136 MB（两个 68 MB 资产）。

单次发布空间吃紧时，先保证 `NovaLinkLumen-WinUI-Setup-<版本>.exe` 上传成功，它是让老客户端能升级的唯一入口。

### 6.1 测试版（Preview）发布流程

测试版和正式版是同一套代码的两个通道，**通道在编译期就写死**，运行期无法切换或伪造：

- 构建测试版：`powershell -ExecutionPolicy Bypass -File scripts\build.ps1` 即可（未指定通道时默认 `Preview`）；要显式写出通道就用 `dotnet publish ... -p:NovaLinkChannel=Preview`。
- 构建正式版：**必须**显式指定通道：`scripts\build.ps1 -Channel Stable`，或手写 `dotnet publish ... -p:NovaLinkChannel=Stable`。默认（不传）编出来的是测试版。
- 产物：`dist\NovaLinkLumen-WinUI-Setup-<版本>.exe`，例如 `NovaLinkLumen-WinUI-Setup-1.5.2.exe`。两个通道文件名规则相同，靠发布到哪个仓库区分。
- 发布仓库：`Eric8844/novalink-lumen-preview`。该仓库**只放安装包、更新日志与说明，不推送源码**。
- tag：`v1.5.2-preview.1`，后续递增 `-preview.2`、`-preview.3`；正式版是纯数字 `v1.5.2`。
- 资产：只上传一份 `NovaLinkLumen-WinUI-Setup-1.5.2.exe` 即可（新命名天然含 `WinUI` 与 `-Setup-1.5.2`，能通过更新器的资产过滤），不再需要 v1.4.x 时代的双份改名。
- Release 说明写清：本版包含什么、已知问题、SHA256。
- **不要勾「Set as a pre-release」**：更新器用的是 `releases/latest` 接口（`src/NovaLink.Lumen.Services/Updates/UpdateService.cs:30-31`），GitHub 的 latest 不返回标记为 pre-release 的 Release。测试版与正式版靠**仓库 + tag** 区分，不需要 pre-release 标记。
- 客户端行为以 `src/NovaLink.Lumen.Services/Updates/LauncherChannel.cs`（通道常量与仓库地址）与 `UpdateService`（标签过滤：测试版只接受 `-preview` / `-beta` / `-rc`，正式版只接受纯数字）为准；跨通道的 Release 会被直接忽略并写一条 `[updates] 忽略跨通道更新：…` 日志。
- 预览版序号比较用**入口程序集**的 `InformationalVersion`（`Assembly.GetEntryAssembly()`）：App 工程的 `<InformationalVersion>1.5.2-preview.N` 才是真源，Services 程序集不带这个后缀。

**注意**：产物的 SHA256 会写进 Release 说明，重建一次安装包就要同步改一次；`releases/latest/download/<资产名>` 是客户端更新器的唯一下载入口，重传资产后要 HEAD 一次确认字节数一致。

### 6.2 发版记录（Release 台账）

每发一版把这一行补上；sha256 与字节数必须与上传到 GitHub 的资产一致，客户端更新器只认 `releases/latest` 与资产名里的 `-Setup-x.y.z`。

| 版本 | 发布日 | tag / 提交 | Release | 资产 | 字节 | SHA256 |
|---|---|---|---|---|---|---|
| 1.5.2 | 2026-11-07 | `v1.5.2` / `4beca1f` | [releases 仓 437465141](https://github.com/Eric8844/novalink-lumen-releases/releases/tag/v1.5.2) · [源码仓](https://github.com/Eric8844/novalink-lumen/releases/tag/v1.5.2) | `NovaLinkLumen-WinUI-Setup-1.5.2.exe` | 69,398,948 | `F909B785741483C44AE61B4BF035B94BE061498477B833CCD74ECE07484F6F2A` |
| 1.5.0 | 2026-11-01 | `v1.5.0` / `b3dd3f5` | [releases 仓 430474319](https://github.com/Eric8844/novalink-lumen-releases/releases/tag/v1.5.0) · [源码仓](https://github.com/Eric8844/novalink-lumen/releases/tag/v1.5.0) | `NovaLinkLumen-WinUI-Setup-1.5.0.exe` | 69,297,059 | `3818225BD4E17076AB9A0014DBF78E0B4025C42712DEB03346BB2CA8ACFB02E5` |

## 7. 官网与更新接口

如果使用独立更新接口，返回：

```json
{
  "version": "NovaLinkLumen V1.4.1_Desktop",
  "download_url": "https://github.com/<owner>/<repo>/releases/latest/download/NovaLinkLumen-WinUI-Setup-1.4.1.exe",
  "filename": "NovaLinkLumen-WinUI-Setup-1.4.1.exe"
}
```

不要把管理员密码、API Key、SMTP 授权码或服务器凭据写入仓库或 Release 说明。

## 8. 回滚

保留上一个版本的安装包与 Release。若新版本出现阻断问题：

- 将 `latest` 指回上一个 Release；
- 在 Release 说明中标注问题与回滚方式；
- 不要删除用户数据目录。

用户侧回滚数据：

```powershell
# 把当前数据改名成 LauncherData.rollback-<时间戳>，再从 Data_Backup_v<源版本> 恢复
NovaLink.Lumen.exe --restore-data-backup
```

## 9. 一次完整发版的顺序

```powershell
# 0) 分支干净、CI 绿
git status

# 1) 冻结上一版：附注标签 + 归档（dist/ 里还是上一版产物时做）
git tag -a v1.4.0-archive 031a2f6 -m "v1.4.0 release archive"
git push origin v1.4.0-archive
powershell -ExecutionPolicy Bypass -File scripts\archive-release.ps1 -Version 1.4.0

# 2) 统一版本号
powershell -ExecutionPolicy Bypass -File scripts\bump-version.ps1 -From 1.4.1 -To 1.4.2
#    手工补 CHANGELOG.md，git diff 复核

# 3) 构建（闸门会自动确认第 1 步做过）
#    测试版不带参数（默认 Preview）；正式版必须显式 Stable，build.ps1 目前不透传，见第 3 节
powershell -ExecutionPolicy Bypass -File scripts\build.ps1

# 4) 手测（见第 4 节清单），算 SHA256

# 5) 打发布标签、建 Release，上传单份资产 dist/NovaLinkLumen-WinUI-Setup-<版本>.exe
#    正式版 tag 用纯数字 vX.Y.Z；测试版走 6.1（tag vX.Y.Z-preview.N、独立仓库、不勾 pre-release）
git tag -a v1.4.2 -m "NovaLink Lumen v1.4.2"
git push origin v1.4.2

# 6) 下一个版本开工前，给这一版补归档标签并归档（回到第 1 步）
```

## 10. 界面回归清单（玻璃 / 卡片受光 / 分段栏，2026-11-07 起每个版本都要过一遍）

> 这一轮改的是渲染与控件模板层，出问题大多表现为「看不出来但很丑」，所以按截图逐条对照，别只看能不能启动。

- [ ] **分段栏胶囊**（发现页「内容 / 启动器插件」与类型栏、论坛「话题 / 动态」、库页「模组 / 世界 / 资源包 / 光影」）：选中项是一枚**不透明**圆角胶囊，圆角正好是按钮高度的一半；切换、快速连点、悬停移入移出后胶囊都不消失、不溢出到相邻按钮上，文字在深色主题是强调色、浅色主题是深色
- [ ] **滑动胶囊**：切换分段栏（发现页、类型栏、论坛、库页）与左侧导航时，胶囊从旧位置滑到新位置，途中会明显拉长再回弹（不是瞬间跳过去、也不是每项各亮一块底色）；快速连点不会叠出第二枚，纵向导航的胶囊是竖直滑动
- [ ] **主题切换后胶囊配色**：深色 ↔ 浅色来回切换后，胶囊底色跟着换（不是残留上一个主题的颜色），切换后胶囊仍停在当前选中项下面
- [ ] **库页标签行**：只有两层圆角——「当前实例」轨道与页签轨道，ComboBox 自身不画第二圈边框；缩放窗口、切浅色主题后仍然只有一层
- [ ] **设置页滚动**：滚动「外观与性能」等长面板时，背景玻璃的模糊与边缘高光全程都在（不能出现「滚动时变成一张平底图、停手 0.14 秒后才恢复」）
- [ ] **卡片受光（整卡）**：鼠标贴着卡片不同边缘移动时，**整张卡**沿「卡片中心→光标」方向被照亮（不只是边缘一圈亮线），光标落点处还有一团柔光；鼠标停在卡中心与停在卡边缘，受光面走向要跟着变；移开鼠标后光全部熄灭，不能留下残光
- [ ] **远处卡片不亮**：把光标放在屏幕一头，另一头的卡片必须**完全不亮**（不能像旧版那样每张卡都有一圈固定高光）；光标离某张卡 100~200px 之外时它不该有任何受光，靠近后才逐渐变亮
- [ ] **滚动时玻璃与卡片不错位**：库页 / 发现页长列表滚轮滚动时，模糊玻璃与边缘折射全程都在；不能出现亮边留在旧位置、卡片与透镜错开、或整层玻璃消失再出现；停手后不残留重影
- [ ] **切栏后没有幽灵玻璃**（发现页「内容 ↔ 启动器插件」、库页「模组 / 世界 / 资源包 / 光影」、设置页各分类来回切）：页面上不能出现**没有内容的空玻璃卡**，也不能**两张卡叠在一起**；切回原栏后玻璃随真卡片正常出现，不需要滚动或重进页面才恢复
- [ ] **折叠面板不留玻璃**：折叠起来的空状态、加载骨架、隐藏分区（例如切栏后不可见的那一栏、插件商店加载前的骨架卡）都不参与玻璃 —— 背景层不得在它们最后布局的位置上留下透镜
- [ ] **原版游戏列表每一行都有玻璃**：发现页切到「原版游戏」，版本列表每一行（含已安装 / 最新标记）都是一条独立玻璃带 —— 滚动时行与背景透镜同步移动，不是整列一块灰底、也不能出现「标着 GlassCard 但背后没透镜」的行
- [ ] **玻璃折射**：显卡挡位为「质量 / 自动（高质量）」时，卡片背后的背景随光标有轻微位移；不得出现环带接缝或阶梯分界线
- [ ] **画质挡位**：设置 →「外观与性能」→「玻璃材质」选「自动」会先播 1.4s 扫描动画；日志有一行 `[glass] 自动画质：…`；选「关闭」后整屏不再出现模糊但界面仍可读
- [ ] **音乐台是独立浮动胶囊，内容从它后面穿过**：有曲目时发现页 / 库页滚动，未到底时最后几行可以从半透明音乐台**下面**穿过去（透过胶囊能隐约看到文字移动）；一直滚到窗口最底时，最后一行（发现页「已显示 18 / 78,227」）**允许被胶囊压住**，内容到窗口底为止、胶囊下方不再留白；把窗口拉宽让音乐台变高也不会挤出新的底部留白；没有曲目时胶囊收起，页面底部没有任何预留空间
- [ ] **暂停音乐后背景不动**：暂停后库页 / 发现页的深色方块地形只剩极轻微浮动（约播放时的 12%），不再是完整的起伏；恢复播放后起伏立刻回来
- [ ] **点音乐台按钮不重载页面**：在首页依次点播放 / 暂停、播放方式、下一首、上一首，2 秒内不出现「正在加载首页…」「正在读取…」这类整页加载提示（音乐状态只写盘、不广播触发页面重载）