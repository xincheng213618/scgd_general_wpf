# ColorVision.ImageTools

`ColorVision.ImageTools` provides the WPF focus-stacking window and its folder menu command. Its implementation uses the `ColorVision.Solution.Fusion` namespace.

## Source and knowledge

- `ImageToolsModule.cs` and `Fusion/FusionFolderMenuContribution.cs` cover [registration and the folder command](../../docs/04-api-reference/ui-components/ColorVision.ImageTools.md) (`ui.image-tools`).
- `Fusion/`: [CPU/CUDA execution, input restrictions, and result lifetime](../../docs/04-api-reference/ui-components/image-fusion.md) (`ui.image-fusion`).

These are the canonical contracts, not separate user/developer manuals. This README is packed at the NuGet package root; `docs/` is not included by this project. The relative links work in the [source repository](https://github.com/xincheng213618/scgd_general_wpf); package consumers must consult the matching source version rather than assume the latest branch describes an older package.

## Install

Use the published `ColorVision.ImageTools` package version that matches the other ColorVision packages in the host. Do not copy a version from this README; the project and package feed are the sources of truth.

The package targets `net10.0-windows7.0` and is intended for Windows WPF applications. Frameworks, dependencies, and packaging inputs are defined in [ColorVision.ImageTools.csproj](./ColorVision.ImageTools.csproj) and the referenced projects. Keep the matching ColorVision Common, UI, Solution, Core, and ImageEditor packages aligned; Core/native image operations require compatible x64 runtime DLLs. A package reference does not prove those DLLs or CUDA are usable on the host.

## Register the module

Register the assembly with the same `ModuleCatalog` used by the host, before it is sealed:

```csharp
using ColorVision.ImageTools;

// moduleCatalog is supplied by the host.
ImageToolsModule.Register(moduleCatalog);
```

Registration adds the assembly to the catalog. The host discovers the folder command and opens the fusion window when the user selects that command.

## Runtime boundaries

- Fusion reads source files through native DLLs; Auto does not retry on CPU after a GPU failure. The current CUDA fitting window has an out-of-bounds risk for 2–4 images, including Auto when it selects GPU. Do not treat the UI's two-file minimum as safe GPU support; check the full input contract before execution.
- Closing the fusion window does not cancel an in-flight native call. A displayed result is not a saved file or a validated measurement. Loading files, running native code, and saving results have distinct effects and require the relevant task scope.
