---
knowledge_id: "delivery.scripts"
knowledge_type: "guide"
status: "current"
summary: "主程序、插件和项目包的正式发布入口、只读校验与上传清理副作用。"
aliases: ["发布","打包","release.bat","package_project.bat","只做本地构建","版本标签","auto-tag.yml"]
code_paths: [".github/workflows/auto-tag.yml","Directory.Build.props","Scripts/release.bat","Scripts/build.py","Scripts/build_update.py","Scripts/generate_shared_files.py","Scripts/installer_shared_files.py","Scripts/package_project.bat","Scripts/package_plugin.bat","Scripts/package_cvxp.py","Scripts/build_spectrum.py","Scripts/export_offline_updates.py"]
related: ["delivery.index","delivery.testing","delivery.backend","delivery.update","delivery.code-statistics","ui.publishing"]
---

# 构建与发布脚本

本页说明主程序、插件和项目包的发布入口、上传配置与失败处理。源码规模与历史图表使用独立的[代码统计工具](./code-statistics.md)，UI NuGet 发布见[包构建与发布](../../04-api-reference/ui-components/publishing.md)。

## 选择入口

用户明确指定产物时按指定范围发布。直接说“发布”时，按本次交付改动涉及的产物选择入口。只改插件或客户项目时，只发布受影响的独立包。只改主程序或随主程序交付的共享代码时，只发布主程序。两者都改时，分别走各自的发布入口。

主程序发布使用当前 Git 分支和整个工作区，构建和发布说明涵盖其他对话已保存到同一工作区的待发布主程序改动。主程序和独立插件、客户项目各自发布。只有用户明确要求时才收窄范围、切换或创建分支、创建发布工作区，或抽取当前对话的改动单独发布。

| 场景 | 使用入口 | 说明 |
| --- | --- | --- |
| 主程序正式发布 | `Scripts\release.bat` | 唯一正常入口，发布并验收签名安装包。有历史基线时同时发布增量包，无历史基线时用本版全量 ZIP 建立基线 |
| 发布插件包 | `Scripts\package_plugin.bat <PluginName>` | 面向 `Plugins/<PluginName>/`，上传尝试结束后删除本地 `.cvxp` |
| 发布项目包 | `Scripts\package_project.bat <ProjectName>` | 面向 `Projects/<ProjectName>/`，上传尝试结束后删除本地 `.cvxp` |
| 发布 Spectrum 独立包和插件包 | `Scripts\Spectrum.bat --release-notes "<说明>"` | 同时维护独立更新源和 ColorVision 插件更新源，完整远程验收后才删除本地 `.cvxp` |
| 仅发布 Spectrum 独立版 | `py Scripts\build_spectrum.py --upload --standalone-only --release-notes "<说明>"` | 签名并发布独立 ZIP，回读独立清单和下载内容 |
| 导出离线更新文件夹 | `py Scripts\export_offline_updates.py --out <空目录> --from-version <现场版本> [--plugins <ID,...>]` | 只读取更新服务，导出主程序增量链、完整安装包和指定插件及 SHA-256 清单，供断网现场作为更新来源；用法见[离线更新文件夹](../deployment/auto-update.md#离线更新文件夹) |
| 发布外部编译产物 | `py Scripts\package_cvxp.py --src-dir <输出目录>` | 适合只拿到插件输出目录的场景 |
| 只校验插件清单 | `py Scripts\package_cvxp.py --project-file <插件.csproj> --validate-only` | 不构建、不打包、不上传 |
| 刷新两份共享文件表 | `py Scripts\generate_shared_files.py` | 从当前 Release x64 宿主输出一次扫描，同时更新仓库与 Plugin Kit 镜像 |
| 校验共享文件表 | `py Scripts\generate_shared_files.py --check` | 只比较 `shared_files` 集合，忽略时间戳、顺序和重复项 |

`release.bat` 通过 `build.py` 统一构建、打包和发布，从 `build_update.py` 取得本版全量 ZIP 和增量包，并把产物交给 `verify_release.py` 验收。正式发布统一执行 `release.bat`。`build_update.py` 直接执行会进入打包和上传流程，包括传入 `--help` 时。

## 正式发布

以下命令会签名、打包并修改远端发布状态，只在用户明确要求发布时执行；文档或代码审阅不授予发布权限。

对于主程序或仓库级的「发布」「打包发布」「直接打包」「快速发布」，按以下快速发布流程操作。

1. 更新根目录 `Directory.Build.props` 的 `VersionPrefix`。用户指定版本时使用指定值，否则将本地现有版本的最后一段加一。版本从本地读取，无需先查远端。
2. 在根 `CHANGELOG.md` 顶部新增本次版本的一至三条用户可感知变化。发布说明省略测试、文档、文件名、类名、重构过程及逐提交记录。同一三段版本系列的条目全部保留。切换系列时，将旧系列完整合并到 `docs/_history/CHANGELOG.md`，保留已有历史并避免重复，根日志从新系列开始。同系列发布只改根日志。有记录缺失时从 Git 历史补回现有条目，缺乏记录的版本无需补写。
3. 从原工作区执行一次 `Scripts\release.bat` 并报告结果。由脚本完成构建、安装器校验、上传和并行验收。准备工作限于版本和日志，沿用脚本提供的验收结果。

```powershell
Scripts\release.bat
```

快速发布省略单独测试、预构建、知识检索或 impact 分析、深度 diff 或历史审查、重复远端与下载校验。仅在补齐缺失的版本日志时读取对应历史。脚本失败时只检查失败阶段，按证据做一次修正并重跑一次。扩大排查范围由用户决定。

只有显式要求「完整发布」才在快速验收之外增加独立测试、深入的改动范围审查、完整制品下载和哈希校验。同步远端分支与标签时，仍须遵守下述授权要求。完整发布或需要手动留存产物时，使用 `Scripts\release.bat --keep-local-artifacts` 跳过发布后的本地清理。

快速发布不自动提交。可按任务需要将已验证的改动单独提交到本地。发布、打标签和推送各需用户明确要求。记录发布版本时，将 `Directory.Build.props` 和根 `CHANGELOG.md` 一起提交。获准推送后，先同步再推送，随后核对远端分支。公开日志只记录用户可感知变化。

主程序、ServiceHost 和 OperationsWatchdog 共用根目录 `Directory.Build.props` 的 `VersionPrefix`。增量包携带完整的 `ServiceHost/` 和 `OperationsWatchdog/`，支持 ZIP 部署后的首次安装，以及下一次增量更新对旧安装的修复。

WinRAR、Everything 和 SSCOM 默认和 `ColorVision.aip` 一起存放在 `%USERPROFILE%\Documents\Advanced Installer\Projects\ColorVision`，可用环境变量 `COLORVISION_DESKTOP_TOOLS` 单独指定工具的绝对目录。普通编译只复制本机已有的工具，不联网补件。下载引擎的 `aria2c.exe` 仍由 UI.Desktop 提供。

正式打包时，脚本只从所选 ColorVision 后台的「工具下载」补齐缺少的 EXE，分别使用 `/download/Tool/Everything/`、`/download/Tool/Winrar/` 和 `/download/Tool/SSCOM/`。后台地址沿用 `--upload-url`、`COLORVISION_UPLOAD_URL` 或默认配置。脚本按 `Scripts/desktop_delivery_paths.py` 校验下载大小和 SHA-256，验证通过后才保存到工具目录。离线打包可提前备齐三个文件。已有源文件的 SHA-256 不符时停止打包，保留原件。确认来源并移走不符的文件后，再次打包即可重新下载。更换版本时核对来源、签名、分发授权和安装路径。

打包时修复输出副本，安装工程缺少同路径映射时停止。本地两份共享清单保留正式交付路径。安装包和全量 ZIP 仍使用 `Assets/InstallTool` 和 `Assets/Tool`，增量包只携带新增或内容有变化的工具。

安装工程 `ColorVision.aip` 中，开始菜单和桌面的 ColorVision 快捷方式使用目标 `ColorVision.exe` 的默认图标。这样增量更新替换 EXE 后，快捷方式也能读取新版图标。给快捷方式指定自定义图标会让 Windows Installer 创建独立的图标副本；正式打包前 `build.py` 会检查这两项。安装包自身和“已安装的应用”列表仍使用各自的图标资源。

`docs/_history/CHANGELOG.md` 保存既有旧版记录和已经结束的版本系列，仅供仓库内回顾。只在三段版本系列切换时合并上一系列，同系列的日常发布不修改历史文件。历史文件不作为主程序 changelog 上传；下划线目录会从公开文档构建中排除。

正式打包需要 Node.js 22+ 和网站依赖（首次在仓库根运行 `npm ci`，需联网）。`build.py` 在 MSBuild 前按源文档同步桌面项目 `Assets/Help/` 中的离线帮助，生成失败就停止。构建安装器前，脚本逐项核对主程序输出及 `ColorVision.aip` 到 `APPDIR/Assets/Help/` 的同路径映射，按文件内容修复输出目录中的旧副本。缺少映射、文件缺失或修复后校验失败都会停止发布。普通 .NET 构建仍直接复制已生成的帮助资源。

桌面安装包、全量 ZIP 和增量 CVX 排除 `DLL/scgd_internal_dll/optional-camera-runtimes.json` 中登记的相机 SDK。正式发布校验每个文件的长度和 SHA-256，通过后先发布到 `Tool/CameraRuntime/<型号>/<SHA-256 小写>/<文件名>`，再发布主程序。桌面端首次按型号使用时从同一后台的 `/download/Tool/...` 下载并再次校验。更新 SDK 时同步更新该清单中的长度、哈希和路径。

旧构建输出中残留的 `runtimes/win-x64/native/pthreadVC2.dll` 不进入全量 ZIP、增量 CVX 和共享文件清单。发布校验要求安装工程移除该文件条目。

发布前会按 SHA-256 校验 OpenCV 原生运行库：OpenCvSharp 的源文件由主程序 `project.assets.json` 中实际解析的 NuGet 版本定位，本地 OpenCV 由 `packages/OpenCV.Release.x64.props` 定位。安装器构建前自动修复输出副本，复制后再次校验；缺少源文件、复制失败或校验不符会停止发布。增量打包前只读复查，包内包含的原生库还会在上传前再次校验，文件大小和修改时间相同不能代替内容一致性。

OpenCV 原生运行库遵循普通内容差分：与所选历史基准内容相同的 DLL 不进入增量包；新增或内容变化的 DLL 正常进入增量包。文件完整性校验只保证内容正确，不会强制把未变化的库加入更新包，也不因历史版本异常增加额外修复载荷。

主程序发布不携带输出根目录的 `CHANGELOG.md`：`build_update.py` 在全量 ZIP 和增量 CVX 中排除该路径，`generate_shared_files.py` 也忽略该文件，避免旧输出副本重新进入共享清单。运行时 `Config/` 和旧版窗口尺寸诊断可能留下的根目录 `window-resize-diagnostics.mode`、`window-resize-traces/` 属于本机产物，不进入主程序全量 ZIP、增量 CVX 或插件共享清单。外部 `ColorVision.aip` 不应包含这些文件；仓库根目录的变更日志原稿继续由 `build.py` 独立上传，插件自己的日志照常随插件包交付。这些规则不清理历史包或已有安装目录。

发布从桌面 `History` 选择旧版基线，生成本地全量 ZIP 和适用的增量包。基线 ZIP 解压到系统临时目录，打包结束后自动清理。

脚本先校验安装包 Authenticode 签名，然后上传安装包和适用的增量包，通过各自的正式下载接口验证 Range 响应和文件大小。包下载验证、`CHANGELOG.md` 和版本化宿主共享清单均通过后才更新 `LATEST_RELEASE`。发布完成后并行验收远端 latest/changelog、实际包下载及 Git 状态。后端 HTTP 接口是唯一发布通道，脚本全部阶段返回零才算发布成功。 [检查更新](../deployment/auto-update.md#检查复用与元数据新鲜度)

快速验收成功后，脚本删除本次发布的本地安装包，以及 `History/update` 目录直属且版本号不高于本次发布的 `ColorVision-Update-[版本].cvx`。对 `History` 直属且版本号不高于本次发布的 `ColorVision-[版本].zip`，每个三段版本系列保留版本号最低的一份作为累计差分基线，即使该系列首版曾使用上一系列的基线生成增量包。发布或验收失败时跳过清理，清理遇到问题时打印警告并维持已发布成功的结果。

服务端增量包清理保留版本号最高的增量包、当前已发布版本范围内最新的两个增量包，以及各版本系列的 `.1` 增量包。新包上传后，已获取旧更新计划的客户端仍可下载上一版增量包。

提交 `LATEST_RELEASE` 前还必须上传该宿主版本的 PluginKit 共享文件清单，目的路径为 `Tool/PluginKit/shared-files/<宿主版本>/net10.0-windows-x64.json`。清单失败会阻止更新版本标记。文件复用现有公开 `/download/Tool/...` 下载通道，不需要启动新服务；客户端按精确目标版本获取并缓存，见 [PluginKit SDK 打包器](../plugin-development/sdk-packaging.md#远端版本化共享清单)。这不是每次重建 `cvplugin.exe`：共享清单随宿主发布，打包器逻辑可以独立升级。

远端清单是“宿主共享集合、全量 ZIP 交付集合、安装器可证明的同路径交付集合”的交集，不直接公开整个编译目录。`installer_shared_files.py` 从 AIP 文件行、组件和目录树还原 APPDIR 下的安装位置；仅认可来源位于当前宿主输出且源/安装相对路径相同的文件。宏、重命名、目录循环或无法确定的映射不声明共享，插件保留这些依赖。原两份本地 `shared_files.json` 的生成/漂移门禁保持原有集合契约，不能把远端较小集合覆盖回本地镜像。元数据校验仍不是实际安装与运行验收。

### Git 版本标签

`.github/workflows/auto-tag.yml` 在推送到 `master` 且触及 `Directory.Build.props` 时触发。它读取当前提交及 `HEAD~1` 的 `VersionPrefix`，版本变化且 `v<VersionPrefix>` 标签尚不存在时，创建并推送 annotated tag；无法读取前一版本时按首次版本处理。比较的是最后两个提交，不是本次推送范围内所有版本变更。

自动标签与 `release.bat` 的制品构建/上传分别执行。标签存在不证明安装源已更新，创建标签也不等于创建 GitHub Release；提交或推送普通文档不授权发布产品。

## 插件和项目包

| 场景 | 命令 |
| --- | --- |
| 仓库内普通插件 | `Scripts\package_plugin.bat Conoscope` |
| 仓库内项目包 | `Scripts\package_project.bat ProjectARVRPro` |
| 外部编译产物 | `py Scripts\package_cvxp.py --src-dir C:\path\to\MyPlugin\bin\x64\Release\net10.0-windows` |

插件、项目包和外部编译包提交 `LATEST_RELEASE` 后，会匿名读回公开版本探针和更新元数据。脚本核对最新版本和对应条目，并在服务端提供哈希时比较本地 CVXP 的 SHA-256。读回不一致或暂时失败会有限重试，最终验证失败时以非零状态退出。流程结束时仍按原规则删除本地 `.cvxp`，包括上传、提交或读回验证失败。

构建和上传前会先校验 `manifest.json` 的插件 ID、DLL 路径和文件大小。需要先单独检查时使用 `--validate-only`。打包读取 `Scripts/shared_files.json`，剔除宿主已共享文件和 `.pdb`，生成 `.cvxp`。仓库内 `Plugins/`、`Projects/` 的默认打包路径会将该集合与当前 Release x64 宿主输出比较。发生双向漂移时自动从当前宿主输出刷新仓库与 Plugin Kit 两份清单，再继续打包。外部 `--src-dir` 和显式 `--shared-files` 保留调用者提供的清单。

`Scripts/package_cvxp.py` 和 Spectrum 的 `build_cvxp` 在比较宿主文件前，按 `DLL/scgd_internal_dll/optional-camera-runtimes.json` 排除输出根目录及 `runtimes/win-x64/native/` 下的按需相机 SDK。这些文件由宿主按型号获取，不写入 `stripped_files.json`。此规则仅用于生成插件包，保留编译输出及独立版各自的打包规则。

带有效清单的 `.cvxp` 是完整插件目录包，不是相对旧版本的差异包。客户端安装前会为现有 `Plugins/<manifest.id>/` 创建校验备份，然后精确替换整个目录；发布脚本不得省略仍由插件运行时需要、但本次源码未变化的私有文件。宿主共享文件仍按 `shared_files.json` 排除。`Scripts/shared_files.json` 与 `SDK/ColorVision.PluginKit/scripts/shared_files.json` 是同一份派生集合的两个消费镜像，不要手工编辑。生成器和仓库内正式打包器都会在集合变化时同步两份文件；集合未变化时不会仅因 `generated_at` 重写。共享集合在所有层级排除本机调试产生的 `*.runtimeconfig.dev.json`，保留正式 `*.runtimeconfig.json`，避免可选开发产物造成干净 CI 构建的清单漂移。CI 可继续用 `--check` 做只读漂移检查。主程序的全量/增量发布不以插件静态清单漂移作为门禁；它按本次运行目录、全量 ZIP 和安装器交集现场生成并上传版本化宿主清单。

存在清单时，`manifest.id` 是唯一的发布身份：它决定服务器目录、`.cvxp` 文件名前缀、包内根目录和最终的 `Plugins/<id>/` 安装目录；`dllpath` 只决定用于读取版本并启动插件的主 DLL。因此第三方插件不需要让项目名、程序集名和插件 ID 完全相同。

## Spectrum 双通道发布

Spectrum 同时提供无需安装 ColorVision 主程序的独立 ZIP，以及可随主程序更新的 `.cvxp` 插件包。双通道发布使用 `Scripts\Spectrum.bat --release-notes "本次变更说明"`。独立 ZIP 使用 Deflate 9 压缩运行文件。

独立 ZIP 跳过图像处理工具使用的原生 OpenCV 5 文件，包括 `opencv_helper.dll`、`opencv_cuda.dll`、`opencv_*500.dll` 和 `OpenCvSharpExtern.dll`。光谱采集使用的 `opencv_world401.dll` 与共享程序集所需的 OpenCvSharp 托管 DLL 继续随包。`.cvxp` 排除按需相机 SDK 后按宿主文件差异打包。

`build_spectrum.py` 从 `Spectrum.exe` 读取四段 PE 版本，并沿用 `package_cvxp.py` 的清单版本同步规则。独立清单使用 canonical UTF-8 JSON，包含版本、UTC 发布时间、发布说明和 ZIP 的文件名、大小、SHA-256；脚本通过 `Cert:\CurrentUser\My` 中 `CN=xincheng`、指纹 `0AFB92F7CF8B33F13C931B327B1BE5DC773F30FA` 的 RSA 私钥生成 PKCS#1 SHA-256 签名，私钥不会导出或上传。

远端写入顺序是先上传尚未对用户可见的 `.cvxp` 文件，再调用独立包原子发布接口，最后提交插件 `LATEST_RELEASE`。随后脚本会校验插件 latest、独立 latest 和 latest-version，重新下载插件包比对长度及 SHA-256，并以 Range 请求重新下载独立 ZIP 做相同校验。任一步骤失败都会以非零状态结束并保留本地 ZIP 和 `.cvxp`；只有全部远程验证通过才删除本地 `.cvxp`。

### 仅发布独立版

使用 `py Scripts\build_spectrum.py --upload --standalone-only --release-notes "本次变更说明"`。独立模式将打包、签名、后端预检、原子发布及远程验收限定在独立 ZIP 和独立更新源，验收包括独立 latest、latest-version 和 Range 下载的长度与 SHA-256。插件清单版本同步和 `.cvxp` 发布属于双通道流程。

本地生成独立 ZIP 使用 `py Scripts\build_spectrum.py --standalone-only`。本地生成两个包使用 `py Scripts\build_spectrum.py`。`--no-zip` 和 `--no-cvxp` 是本地打包选项，正式单通道发布使用 `--standalone-only`。

## 上传配置

远程上传优先使用环境变量，不要在文档或脚本调用里写真实账号密码：

```powershell
$env:COLORVISION_UPLOAD_URL = "http://<host>:<port>"
$env:COLORVISION_UPLOAD_FOLDER = "ColorVision"
$env:COLORVISION_UPLOAD_USERNAME = "<user>"
$env:COLORVISION_UPLOAD_PASSWORD = "<password>"
$env:COLORVISION_UPLOAD_USE_SYSTEM_PROXY = "1"
```

上传脚本先检查后端的 `/api/health` 和 `/api/ready`。项目包和插件包的预检遇到连接异常、超时、HTTP 408、429 或 5xx 时，仅重试失败的端点，每个端点最多尝试三次。其他错误终止上传，日志记录失败的端点。旧后端返回 HTTP 404 时按兼容模式继续上传。

## 内部步骤与其他工具

| 脚本 | 用途 |
| --- | --- |
| `clear-bin.ps1`、`clear-artifacts.ps1` | 删除本地构建产物；执行前确认目标目录和所需产物 |
| `build.py`、`build_update.py` | `release.bat` 内部构建、上传和增量更新步骤 |
| `verify_release.py` | wrapper 的签名、远端元数据、下载大小和 Git 状态验收 |
| `backend_client.py` | 发布脚本共用的认证、预检、重试、流式上传和路径编码 |

修改正式发布路径时先运行相关脚本测试。测试环境发布演练也需要明确的远端写入授权。验收范围按本页「正式发布」执行。

## 常见失败

| 现象 | 先查 |
| --- | --- |
| 主程序发布没有完整成功证据 | 后端预检、上传地址、账号密码、网络代理，以及 `verify_release.py` 验收输出 |
| 有历史基线时增量包失败 | 基线 ZIP 完整性、当前 `ColorVision.exe` 文件版本、上传返回码 |
| `.cvxp` 打包无法刷新共享清单 | 确认 Release x64 宿主输出存在且可写；仓库内正式打包会自动同步两份清单，显式 `--shared-files` 仍由调用者维护 |
| 插件/项目包找不到项目 | 名称是否等于 `Plugins/<Name>/<Name>.csproj` 或 `Projects/<Name>/<Name>.csproj` |
| 上传 401 或连接失败 | 环境变量、后端是否运行、URL 是否正确、代理是否需要启用 |
| Spectrum 发布保留了本地 `.cvxp` | 检查签名证书、独立发布接口响应、两个 latest 以及 Range 下载的大小/SHA-256 验证输出；修复后重新完整发布 |
| 构建失败 | 根据 wrapper 报告定位 MSBuild、Advanced Installer 或外部依赖。快速发布只处理失败阶段 |
