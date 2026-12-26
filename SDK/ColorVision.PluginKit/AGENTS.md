# 用 ColorVision Plugin Kit 开发外部插件

从本文件所在目录读取 [README.md](README.md) 和 [工程模板、菜单示例与打包规范](docs/ColorVision.Plugin.SDK.md)。使用 .NET SDK 和 PowerShell 即可交付本地 `.cvxp`，无需主仓库、Python 或 `cvplugin.exe`。先找到用户的插件工程，检查已有的 `.csproj`、`manifest.json` 和入口代码。将新工程放在独立目录，保留已有插件的说明、配置和稳定标识。

## 从一个能加载的菜单开始

1. 使用 Windows、.NET 10 SDK、`net10.0-windows`、x64。通过 NuGet 引用与目标宿主兼容的 `ColorVision.UI`，按实际包源或现有项目选版本。宿主版本、NuGet 版本、插件版本分别确认。无需引用 ColorVision 主仓库项目。
2. 新建 WPF 插件时启用 `UseWPF`。仅供宿主加载可用 `Library`。需要双击独立运行时用 `WinExe` 并实现 App 和窗口启动入口。宿主加载 DLL 时不会运行插件的 App 启动流程。
3. 按模板第 2、3 节配置 `manifest.json` 并复制到输出根目录。新项目建议让工程名、程序集名和 manifest `id` 一致。`dllpath` 指向实际 DLL。升级保留原 `id`，`requires` 记录实际最低宿主版本。
4. 用公开、可无参构造的 `ColorVision.UI.Menus.IMenuItemProvider` 实现 `GetMenuItems()`，返回带 `Header` 和 `Command` 的 `MenuItemMetadata`。工具菜单用 `OwnerGuid = MenuItemConstants.Tool`。在命令中打开自己的窗口。宿主发现接口实现，不能靠 manifest 的 `entry_point` 调用代码。按需使用 `ColorVision.UI.IInitializer.InitializeAsync()` 和 `ColorVision.UI.IConfig`，不要依赖旧的 `IPlugin` 回调。

## 先验证本地构建

在可信插件工程目录执行，替换示例工程名。构建会还原依赖、执行项目构建目标并写入本地输出。

```powershell
dotnet build .\DemoPlugin.csproj -c Release -p:Platform=x64
```

检查实际输出目录中的主 DLL、manifest 和私有依赖。仅在获准的测试宿主安装或覆盖插件，重启后检查加载日志、菜单及点击结果。若菜单缺失，依次检查 DLL 路径、依赖、provider 构造和菜单目标窗口。分别报告编译、打包、宿主验证的结果。

## 直接生成本地插件包

- 按开发指南第 5 节用标准 ZIP API 组包。以 manifest `id` 为唯一顶层目录，用主 DLL 的 `FileVersion` 核对 manifest 版本和 `<id>-<FileVersion>.cvxp` 文件名。
- 保留私有运行依赖及资源，按目标宿主清单剥离共享文件，将实际剥离的相对路径写入 `stripped_files.json`。不按 DLL 前缀猜测。不要把本 SDK 的说明、配置、凭据或测试数据打入用户插件。
- 重新打开归档，核对路径、主 DLL、manifest、依赖与剥离清单。交付本地文件路径，说明目标宿主和未验证项。仅在明确要求时上传或发布。若用户已有 `cvplugin` 工作流，注意显式 `--config` 常规打包会上传，即使配置关闭了上传。
- 分发工具包时保留 [LICENSE.txt](LICENSE.txt)。SDK 的许可不覆盖宿主、第三方依赖或用户插件。
