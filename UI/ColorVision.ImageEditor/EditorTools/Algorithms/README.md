# ImageEditor 算法入口

本目录包含算法分析台、命令及本地分析适配器。具体算法实现和发布门禁以各自的 provider 和 Runtime 为准。

## 按执行链定位

- 画布右键的“算法工作台”和右侧工具栏的“算法分析台”共用当前视图的命令。`AlgorithmsContextMenu` 从当前 Runtime/Catalog 投影命令。基础页的 `WorkbenchImageProcessing` 负责普通像素变换的预览与应用，`WorkbenchCorrectionEditor` 负责几何变换、镜头畸变校正、成像校正和图像配准的参数、预设及参考文件。当前格式、provider 门禁和会话规则见[统一图像算法平台](../../../../docs/02-developer-guide/core-concepts/image-algorithm-platform-v1.md)。
- `Calculate/FindLightBeads` 与 `Calculate/P2`：直接调用 native 的本地分析入口，不应套用远端模板或统一 Runner 的全部保证。灯珠计数、Ghost、旋转模板与双目标定调试边界见[本地 native 分析](../../../../docs/04-api-reference/algorithms/local-native-analysis.md)（`algorithms.local-native-analysis`）。
- 图像打开、普通绘图、source/rendered 保存与结果叠加的区别见[ImageEditor 契约](../../../../docs/04-api-reference/ui-components/ColorVision.ImageEditor.md)。Engine 远端模板另从[算法与模板知识入口](../../../../docs/04-api-reference/algorithms/README.md)定位。

## 使用前先确认

“应用”只提交当前内存图，不会自动保存源文件。三项变换与校正在提交后显示详情。图像配准只显示测量结果，保持源图不变。取消预览只恢复所属会话的源图。直接调用无参数工具时，须等实际应用完成再读取或导出。

命令是否可用取决于发现链、上下文、格式、发布及依赖检查。阈值处理默认采用 0–255 标称刻度，非 8-bit 中值滤波也有核大小限制。

本地分析需要匹配的 native DLL/ABI；P2 双目窗口生成的标定仅供调试，不可直接用于真实测量。查看源码无需启动应用、连接设备、运行图片集合或写文件。这些链接面向匹配版本的完整源码仓库，不保证文档随独立程序集交付。
