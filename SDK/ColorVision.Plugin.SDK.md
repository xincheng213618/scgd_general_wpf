# ColorVision 外部插件 SDK

外部插件开发从 [AGENTS.md](./ColorVision.PluginKit/AGENTS.md) 开始。参照 [SDK 文档](./ColorVision.PluginKit/docs/ColorVision.Plugin.SDK.md) 可使用 .NET SDK 与 PowerShell 独立构建、制作和检查本地 `.cvxp`。[ColorVision Plugin Kit](./ColorVision.PluginKit/README.md) 说明如何生成供开发者解压使用的轻量 SDK ZIP。

仓库外插件可选用 `cvplugin.exe` 或 `SDK/ColorVision.PluginKit/scripts/package_cvxp.py`；仓库内官方插件使用根目录 `Scripts/package_plugin.bat`，Spectrum 使用专用的 `Scripts/Spectrum.bat`。配置、参数和错误排查见[PluginKit SDK 打包器](../docs/02-developer-guide/plugin-development/sdk-packaging.md)。

ColorVision 包版本、插件版本和最低宿主版本分别以实际 NuGet 源、插件项目文件及 `manifest.json` 为准，不在本页复制固定值。
