---
knowledge_id: "ui.image-editor-settings-plan"
knowledge_type: "decision"
status: "current"
summary: "图像设置的作用范围、默认值与标定档案保存、视图隔离和扩展入口。"
aliases: ["ImageViewPreferences", "ConfigurationCode", "图像设置", "当前有效", "全局与当前", "外接设置", "设置作用范围", "设置提供方", "ImageViewSettingsEntry", "ImageViewSettingsWindow", "标定状态隔离", "ImageSettingsSession"]
code_paths: ["UI/ColorVision.ImageEditor/ImageViewPreferences.cs", "UI/ColorVision.ImageEditor/Tif/TifOpenConfig.cs", "UI/ColorVision.ImageEditor/Settings", "UI/ColorVision.ImageEditor/ImageView.xaml.cs", "UI/ColorVision.ImageEditor/ImageView.Configuration.cs", "UI/ColorVision.ImageEditor/ImageViewConfig.cs", "UI/ColorVision.ImageEditor/EditorTools/Filters", "UI/ColorVision.ImageEditor/EditorTools/PseudoColor", "UI/ColorVision.ImageEditor/Draw/Ruler", "UI/ColorVision.ImageEditor/Draw/Text/DefalutTextAttribute.cs", "UI/ColorVision.ImageEditor/Draw/Special/ToolReferenceLine.cs", "UI/ColorVision.UI/PropertyEditor/SettingsPropertyPresenter.cs", "Engine/ColorVision.Engine/Media/CvcieDisplaySettingProvider.cs", "Engine/ColorVision.Engine/Media/CvcieMouseProbeSettingProvider.cs", "Engine/ColorVision.Engine/Media/CvcieMouseProbeOptions.cs", "UI/ColorVision.ImageEditor/Presentation/ImageShaderPresentation.cs", "UI/ColorVision.ImageEditor/Presentation/ImageDisplayEffects.cs"]
related: ["ui.image-editor", "ui.image-editor-context", "ui.configuration", "ui.property-grid", "engine.file-io"]
---

# 图像设置：作用范围、保存和扩展

宿主只决定窗口配置编号。工具向 `ImageView.Preferences` 取全局或窗口配置，未声明的运行状态留在控件。Engine 扩展也使用这两个入口。

## 页面与生效范围

| 分区 | 页面与内容 | 生效和保存 |
| --- | --- | --- |
| 当前视图 | 显示、工具栏 | 立即影响此视图，不持久化 |
| 当前视图 | 伪彩配色、显示滤镜参数、CVCIE 探针 | 同编号共享。效果开关、自动范围和上下限留在各自视图 |
| 当前视图 | 标定与单位 | 使用此视图的有效标定；“保存到此来源档案”才更新档案 |
| 当前视图 | 参考线 | 确认后更新窗口配置。无编号时只修改当前视图 |
| 应用偏好 | 显示与性能 | 所有视图共用缩放上下限和像素显示阈值 |
| 应用偏好 | 创建时默认值 | 新视图的位图缩放模式、滤镜参数、伪彩配色、探针和新标注文字的初值 |
| 应用偏好 | 文件打开 | TIFF 浮点显示转换和 CVCIE 真彩显示共用全局偏好，修改后不自动重读当前文件 |
| 当前图像 | 图像信息、扩展与诊断 | 只读摘要、技术属性、打开器和支持后缀，提供复制与刷新 |
| 扩展 | 尚未声明作用范围的旧条目 | 显示外部管理提示，保存委托只由该条目的显式按钮调用 |

窗口按稳定页面 ID 导航，只有旧兼容条目回退到分组文本。搜索匹配页面、条目和可编辑属性名称。普通页面使用一个主滚动容器；当前值与默认值不依据“恰有两个条目”自动左右并排。

`SettingsPropertyPresenter` 位于 `ColorVision.UI`，复用属性编辑器、验证和可见性绑定，读取 `Display` 资源元数据及 `DisplayName / Description`。属性按本地化的 `Display.GroupName` 或 `Category` 分区。带 `Range` 且显式选择 `SliderPropertiesEditor` 的数值项提供滑块和文本输入。

## 局部状态和默认值

- `view.Preferences.Global<T>()` 在同一进程共享并自动保存。没有记录时由 `new T()` 提供初值。没有视图的入口使用 `ImageViewPreferences.GetGlobal<T>()`。算法分类、各分类选择、收藏和确认的可复用参数使用这一范围。
- `view.Preferences.Profile<T>()` 按宿主提供的 `ImageView.ConfigurationCode` 区分窗口，去除首尾空白、区分大小写。相机使用 `Camera:<设备 Code>`。同编号同步，首次缺项时深复制当前全局值，修改后才保存。无编号时使用本视图的独立副本，普通编辑不会写入配置。
- `ResetProfile<T>()` 清除该项覆盖并复制当前全局值。`SetAsDefault<T>()` 将窗口配置复制到全局，已有副本保持原值。`ResetGlobal<T>()` 恢复代码初值。设置页可用 `ImageSettingsAction.ProfileDefaults<T>(view)` 提供前两项操作。

配置类型使用可无参构造的 `INotifyPropertyChanged` 对象，只包含应保存的字段。集合原位修改后要通知所属属性，也可以替换整个集合。切换编号或重新加载应用配置时，通过 `ConfigurationCodeChanged` 重新获取当前对象。图像路径、自动范围、ROI 和结果等运行数据无需登记。

参考线开关、拖动及归中只改变本视图。首次显示或读取设置时才创建图元。编辑确认后一次性发布参数，取消时不写入。切换配置会原位更新图元并结束拖动。

### 显示滤镜

`ImageShaderPresentation` 将窗口配置 `DisplayShaderFilterOptions` 与本视图的 `IsEnabled` 组合，负责 effect 附着与释放。工具栏和设置页使用同一状态。调节参数会更新使用同一编号的视图，其他视图的启用状态保持不变。

统一滤镜页把“应用默认值”和“将当前设为默认”放在参数卡片之前，避免长参数列表把动作隐藏到滚动区域底部。参数按基础显示、白平衡与通道、色调调整、阈值与高亮、滤镜伪彩分区；有界数值在滑块拖动时立即更新当前视图，右侧文本框保留键盘精确输入。

`Temperature` 和 `Tint` 是默认值均为 `0`、范围为 `-1..1` 的显示白平衡控制。正色温提高红色并降低蓝色，正色调提高红蓝并降低绿色。负值方向相反。两者转换为 RGB 增益后与手动增益相乘，只改变显示。

显示滤镜保留 `ImagePresentation.SceneEffect` 的完整画布作用范围，图像与叠加内容一起受影响；滤镜状态变化会立即重绘，不提交源像素，也不保证后台 source 输出包含该效果。图像/叠加承载与输出限制见[ImageEditor](../../04-api-reference/ui-components/ColorVision.ImageEditor.md)。

工具栏设置按钮打开统一图像设置窗口的滤镜页。旧 `DisplayShaderFilterWindow` 类型保留给兼容调用方，但不再是这个工具的默认入口。

右键矩形或圆形选择“局部灰度增益”，也可从图像或滤镜按钮的右键菜单打开“灰度增益曲线”。单击添加锚点，拖动调整，右键删除内部锚点。“预览增益”可临时对照原图，“取消”恢复进入前的状态。JSON 文件只保存灰度和增益，不保存区域。

`GrayGainController` 在当前视图的图像层按显示亮度（0 到 255）查表，将同一增益用于三个颜色通道。范围跟随所选图元，删除图元或换图会清除效果。标注、源像素和测量结果不参与增益调整。


### 伪彩与探针的换图行为

同一视图切换图像时保留伪彩配色与自动范围偏好，但关闭效果并按新图像位深重置范围，需重新启用效果。只有配色方案进入窗口配置。自动范围在新源已赋值后计算；controller 提供状态与不可变参数请求，连续帧由 `ImageStreamPresentation` 处理、检查有效期并发布，工具不再拥有或释放基础处理能力。具体源/显示分离和过期拒绝见[编辑器上下文](../../04-api-reference/ui-components/image-editor-context.md)。

右键点击图像工具栏的伪彩色按钮，可切换自动范围或配色，并打开「伪彩色」设置页。右键点击 FX，可切换显示通道、反色、阈值模式或滤镜伪彩，并打开「显示滤镜」设置页。快捷菜单与设置页使用相同配置，左键切换对应效果的启用状态。

CVCIE 探针通过 `Profile<CvcieMouseProbeOptions>()` 获取形状和尺寸。切换文件保留偏好，已排队的采样保留发起时的参数。默认页始终可用，局部条目只在适用图像中注册。

### 标定

`ImageCalibrationConfig.Profiles` 保存档案；每个 `ImageViewConfig.Calibration` 保存独立有效值。该对象由比例尺和画布中的 `DrawingVisualRuler` 读取，修改一个视图不会影响另一个视图。

`ApplyToView` 解析显式 `CalibrationSourceKey`，否则使用相机厂家/型号键，再回退 `Default`。`CalibrationProfileKey` 保存解析结果，不能回填成显式输入键，否则后续相机信息会被旧键遮蔽。读取未知来源回退默认档案而不创建持久档案；同一来源再次应用默认保留局部调整，`reload: true` 才重新应用档案。来源变化只更新所属视图。

“保存到此来源档案”检查窗口捕获的档案键仍对应当前来源，然后从该视图的标定对象保存。厂家/型号组合不保证设备唯一；需要设备级档案时由宿主提供稳定键。既有配置类型、`Default` 和来源键格式保留，不自动重命名历史配置。

未绑定视图的旧比例尺和尺子静态 API 仍使用 `DefalutTextAttribute.Defalut` 作为兼容回退。新代码必须从上下文取得标定，不继续使用静态有效值。物理长度只接受正有限值，其他值归一到 1。

## 保存与错误

`ImageViewPreferences` 只读写应用配置的 `ImageEditor.Preferences` 节。首次使用从代码初值开始，不读取或迁移旧参数。属性变化后延迟 300 ms 合并保存，切换配置编号和释放视图时提交待保存项。写入在文件锁内合并当前改动。`ImageSettingsSession` 跟踪设置页的 `Application / Defaults` 目标，显式保存时调用 `Flush()`。

- 只浏览不新建持久记录。手动保存和完成操作会提交待保存的偏好。
- 一个目标成功保存后更新比较基线；保存后再关闭不会重复写入。部分目标失败时，只保留失败目标等待重试。
- “将当前设为默认”是独立动作，成功后同步该默认目标的基线；当前值不会因为普通关闭而升级为默认值。
- 输入验证失败会定位对应页面并阻止保存/完成。存储失败保留窗口并显示错误；用户可重试或选择“关闭，稍后再保存”。后者不回滚已即时生效的内存改动，也不保证它们已经落盘。
- 来源标定使用 `ImageSettingsPersistence.Save` 校验所属实例并保存。相机预览的清晰度由 `DisplayCameraConfig.RealtimeFocus` 按设备保存。
- 旧条目未声明范围时不在关闭时自动调用保存委托。它们需要显式保存按钮，提供方应逐项补齐范围和目标身份。

换图后禁用旧图像和来源标定页。切换窗口编号还会禁用旧窗口设置页。应用配置重载后须重新打开设置窗口，防止旧对象写回。关闭窗口时解绑事件。

## 扩展协议

`ImageViewSettingsEntry` 保留原构造签名，并补充 `Id`、`OwnerId`、`CategoryId`、`Scope`、`Order`、说明、只读标志、属性白名单、可选视图工厂和显式动作。

`RegisterSettings` 保留旧入口；需要卸载的提供方使用返回 `IDisposable` 的 `RegisterSettingsProvider`。窗口逐个隔离 provider 异常，以 `OwnerId + Id` 去重并按顺序展示。视图释放清空注册；注册句柄重复释放无副作用。

文件打开扩展可直接绑定全局偏好。

```csharp
var config = imageView.Preferences.Global<CvcieDisplayConfig>();
new ImageViewSettingsEntry(SettingsText.FileOpening, "CVCIE", config,
    ImageViewPreferences.Flush)
{
    Id = "cvcie-display",
    OwnerId = "Engine",
    CategoryId = ImageSettingsCategories.FileOpening,
    Scope = ImageSettingsScope.Defaults,
    Description = SettingsText.FileHint
};
```

外接模块与 ImageEditor 只共享协议，不共享业务控制器。自定义 `CreateView` 必须自己保证只读契约及资源生命周期；通用宿主无法推断专用控件是否写入数据。

## 验证

用同编号、不同编号和空编号分别验证同步、重开、修改全局默认值和清除覆盖。确认未提交的算法草稿、参考线拖动和伪彩自动范围不会跨窗口传播。

用实际 WPF 资源核对布局和主题。跨屏 DPI、真实设备图像与外部二进制宿主分别验收。
