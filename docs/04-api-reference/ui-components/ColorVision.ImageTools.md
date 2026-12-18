---
knowledge_id: "ui.image-tools"
knowledge_type: "topic"
status: "current"
summary: "ImageTools 的内置模块注册、景深融合文件夹菜单与运行依赖。"
aliases: ["ColorVision.ImageTools", "ImageToolsModule", "FusionFolderMenuContribution", "colorvision.image-tools.fusion"]
code_paths: ["UI/ColorVision.ImageTools/README.md","UI/ColorVision.ImageTools/ImageToolsModule.cs","UI/ColorVision.ImageTools/ColorVision.ImageTools.csproj","UI/ColorVision.ImageTools/Fusion/FusionFolderMenuContribution.cs","UI/ColorVision.Common/Interfaces/Assembly/ModuleCatalog.cs","ColorVision/BuiltInModules.cs"]
related: ["ui.index", "ui.solution", "ui.image-editor", "ui.image-fusion", "plugins.model"]
---

# ColorVision.ImageTools 模块与景深融合入口

`ImageToolsModule.Register` 将 `ColorVision.ImageTools` 程序集加入宿主的 `ModuleCatalog`，供工作区发现其菜单贡献。宿主应在目录封存前调用注册方法。注册本身不会枚举文件或执行融合。程序集过滤与发现规则见[模块装载与发现](../../02-developer-guide/plugin-development/overview.md)。

在解决方案资源树中单选一个存在的文件夹，右键选择“景深融合”。`FusionFolderMenuContribution` 在执行命令时调用 `FileFusion.GetFolderFiles`，再打开 `FusionWindow`。窗口沿用 `ColorVision.Solution.Fusion` 命名空间，实现在 ImageTools 程序集中。普通文件夹的默认打开方式仍由 [Solution](./ColorVision.Solution.md) 管理。

[景深融合](./image-fusion.md)说明输入限制、CPU/CUDA 选择与结果生命周期。构建前应核对 [native 依赖](../../02-developer-guide/engine-development/opencv-integration.md)。以下命令会还原依赖并生成本地制品，验证时还应单独检查宿主菜单和执行环境。

```powershell
dotnet build .\UI\ColorVision.ImageTools\ColorVision.ImageTools.csproj -c Release -p:Platform=x64
```
