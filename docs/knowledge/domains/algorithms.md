---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# 算法与模板

> 自动生成的领域目录。修改主题 Markdown 元数据后运行 `node docs/.vitepress/scripts/knowledge.mjs generate`；不要手工编辑。

算法平台、传统模板、计算适配和规划中的能力。 返回[知识总入口](../index.md)。

只读与当前问题相关的主题，再核对源码和测试。`规划`、`历史`不代表当前能力。

- [算法与模板知识入口](../../04-api-reference/algorithms/README.md) — `algorithms.index`
  区分统一 Runner、ImageEditor 直接 native 分析与 Engine 模板/MQTT 算法，并按任务定位专题。

- [ROI 模型与模板入口](../../04-api-reference/algorithms/primitives/roi.md) — `algorithms.roi-routes`
  按用途定位本地发光区与中立算法 ROI 模型，并查阅各自的参数与坐标契约。

- [Engine 模板共享构件](../../04-api-reference/algorithms/primitives/common-modules.md) — `algorithms.template-primitives`
  路由 Engine 模板中的 ROI、POI、Matching 共享构件并区分统一算法平台。

- [显示图案计量](../../04-api-reference/algorithms/detectors/display-metrology.md) — `algorithms.display-metrology`
  本地显示图案计量的入口、共享输入与 RGB 套色、外部鬼影、五点重影间距、方块拖尾宽度、屏体缺陷、灰尘、双目和 Eyebox 等口径。十字 RGB、白框横向色差与圆环鬼影另有独立主题。

- [本地十字定位 FindCross](../../04-api-reference/algorithms/detectors/find-cross.md) — `algorithms.find-cross`
  本地十字定位的图像菜单、Flow 节点、生产参数、全图坐标、原生返回值与失败诊断。

- [发光区定位：AA 模板与本地 V2](../../04-api-reference/algorithms/templates/find-light-area.md) — `algorithms.find-light-area`
  AA 模板与本地发光区定位(V2)的入口、图像来源、POI保存模板和结果边界。

- [本地 FOV V2](../../04-api-reference/algorithms/detectors/fov-v2-local.md) — `algorithms.fov-local`
  本地 FOV V2 的默认四角与独立轮廓模式、相机角度参数、中心截线及包络口径、叠图和 FOV 2.0 结果兼容契约。

- [本地点阵畸变 V2](../../04-api-reference/algorithms/detectors/grid-distortion-v2.md) — `algorithms.grid-distortion`
  本地点阵畸变 V2 单次定位、TV/九点多口径及相对光学估计，覆盖 ImageView、Flow 和 ARVR 2.0 适配；光学估计不等同于标定结果。

- [灯珠定位与完整网格判定](../../04-api-reference/algorithms/detectors/light-beads.md) — `algorithms.light-beads`
  灯珠亮点定位、完整规则网格与不亮偏暗判定，覆盖运行内存 POI、可选 CSV 及旧 native 暗区候选的限制。

- [本地 P2 分析](../../04-api-reference/algorithms/local-native-analysis.md) — `algorithms.local-native-analysis`
  本地 Ghost、旋转模板匹配和双目标定融合的直接 native 操作、结果显示与生命周期限制；灯珠定位由独立主题维护。

- [Matching 模板匹配](../../04-api-reference/algorithms/templates/matching-template.md) — `algorithms.matching`
  说明本地模板匹配的节点内置配置、cvtm 导入导出与无数据库执行，以及旧服务 Matching 的请求与 AOI 结果。

- [统一图像算法平台 V1](../../02-developer-guide/core-concepts/image-algorithm-platform-v1.md) — `algorithms.platform`
  图像编辑器本地算法扩展：Catalog 描述、provider 注册、Invocation 和 Runner 执行；像素预览与应用/取消、几何结果和叠加显示分流，保留所有权与发布门禁；ONNX仅设计。

- [POI](../../04-api-reference/algorithms/primitives/poi.md) — `algorithms.poi-routes`
  说明 POI 点位、伴生模板及 Flow 和 JSON 算法的消费关系。

- [十字 RGB 分离](../../04-api-reference/algorithms/detectors/rgb-cross.md) — `algorithms.rgb-cross`
  本地十字 RGB 三通道边缘测量、G 参考偏移、原图坐标与独立有效状态；像素结果不等同于已标定角度色差。

- [圆环鬼影](../../04-api-reference/algorithms/detectors/ring-ghost.md) — `algorithms.ring-ghost`
  完整圆环与偏心弱环的区域平均信号比、GMR 阶次及 Flow 正常未检出零值约定；不自动证明光路阶次或现场精度。

- [本地条纹 MTF](../../04-api-reference/algorithms/detectors/stripe-mtf.md) — `algorithms.stripe-mtf`
  ImageView 与 Flow 共用的本地条纹亮暗对比度：取样、四部定位、比例与百分数、输入限制及 MTF 2.0 结果兼容。

- [模板编辑与创建宿主](../../04-api-reference/algorithms/templates/template-management.md) — `algorithms.template-management`
  TemplateEditorWindow与TemplateCreateView的共享参数、创建来源、预览、索引和关闭语义；关闭不是通用回滚，筛选后的操作目标需单独核对。

- [模板编辑入口与菜单契约](../../04-api-reference/algorithms/templates/template-menu-entries.md) — `algorithms.template-menus`
  从模板菜单、算法面板或应用搜索打开模板；说明选择索引、流程设计器直达和菜单发现的边界。

- [算法与模板接入概览](../../04-api-reference/algorithms/overview.md) — `algorithms.template-overview`
  说明 Engine 模板发现、手动算法宿主、MQTT 请求和 Flow 接入链。

- [白框横向色差](../../04-api-reference/algorithms/detectors/white-frame-chromatic-aberration.md) — `algorithms.white-frame-chromatic-aberration`
  白框横向色差的曲边搜索、红蓝同侧线心分离、光心与角度标定、质量提示和流程结果。

- [ARVR 算法与模板](../../04-api-reference/algorithms/templates/arvr-template.md) — `algorithms.arvr`
  ARVR 服务模板与结果版本、AI算法2 的 MTF 和十字计算本地调用条件、SFR 曲线与 CSV 范围。

- [Blob / 连通域 V1](../../02-developer-guide/core-concepts/blob-analysis-v1.md) — `algorithms.blob-analysis`
  BlobAnalysis 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [圆拟合 V1](../../02-developer-guide/core-concepts/circle-fit-v1.md) — `algorithms.circle-fit`
  CircleFit 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [轮廓提取 V1](../../02-developer-guide/core-concepts/contour-analysis-v1.md) — `algorithms.contour-analysis`
  ContourAnalysis 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [FFT / 频域分析 V1](../../02-developer-guide/core-concepts/frequency-spectrum-v1.md) — `algorithms.frequency-spectrum`
  FrequencySpectrum 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [几何变换 V1](../../02-developer-guide/core-concepts/geometric-transform-v1.md) — `algorithms.geometric-transform`
  GeometricTransform 的输入、参数、结果、宿主接入与定向验证契约。

- [图像比较：差分、SSIM 与对齐预检](../../02-developer-guide/core-concepts/image-comparison-v1.md) — `algorithms.image-comparison`
  图像比较的操作、参数范围、ROI、差分、SSIM、对齐预检和 PNG/JSON/CSV 导出。全幅图像输出按需分配，无固定总字节上限。

- [灰度与颜色剖面：采样、曲线与数据导出](../../02-developer-guide/core-concepts/image-profile-v1.md) — `algorithms.image-profile`
  灰度/RGB、CVCIE 及带校正参数 CVRAW 的多通道叠加剖面、主题适配、统计和完整 JSON/CSV 导出；包含精度、单位、失效规则及采样数量设置。

- [图像配准 V1](../../02-developer-guide/core-concepts/image-registration-v1.md) — `algorithms.image-registration`
  ImageRegistration 的输入、参数、结果、宿主接入与定向验证契约。

- [成像校正：参考图、执行与结果保存](../../02-developer-guide/core-concepts/imaging-correction-v1.md) — `algorithms.imaging-correction`
  成像校正的参考图、固定阶段、参数/preset、执行并提交、mask与PNG/CSV/JSON保存；明确Alpha裁剪、无效样本、精确复制和批量只保存主图的边界。

- [JSON 模板](../../04-api-reference/algorithms/templates/json-templates.md) — `algorithms.json-templates`
  JSON模板的分组参数与文本编辑、语法检查、输入草稿、保存保护和默认参数；Schema提供字段提示而不补默认值或执行完整校验。

- [LED 检测模板](../../04-api-reference/algorithms/templates/led-detection.md) — `algorithms.led`
  区分灯条、灯珠强类型与 JSON V2 模板、事件、POI 输入和结果限制。

- [镜头畸变校正 V1](../../02-developer-guide/core-concepts/lens-distortion-correction-v1.md) — `algorithms.lens-distortion-correction`
  LensDistortionCorrection 的输入、参数、结果、宿主接入与定向验证契约。

- [直线拟合 V1](../../02-developer-guide/core-concepts/line-fit-v1.md) — `algorithms.line-fit`
  LineFit 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [摩尔纹分析 V1](../../02-developer-guide/core-concepts/moire-analysis-v1.md) — `algorithms.moire-analysis`
  MoireAnalysis 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [POI 模板](../../04-api-reference/algorithms/templates/poi-template.md) — `algorithms.poi-template`
  说明 POI 模板在 SQLite 与 MySQL 的保存和坐标精度，以及伴生模板、复制导入、运行事件与结果类型映射。

- [ROI 统计：区域、直方图与坏点候选](../../02-developer-guide/core-concepts/roi-statistics-v1.md) — `algorithms.roi-statistics`
  ROI统计的区域选择、Float32大图精确百分位和直方图、坏点候选以及CSV导出。

- [亚像素边缘 V1](../../02-developer-guide/core-concepts/subpixel-edge-v1.md) — `algorithms.subpixel-edge`
  SubpixelEdge 保留实现的参数、结果与验证契约；默认运行时由 Experimental 门禁拒绝执行。

- [SysDictionary 系统字典兼容层](../../04-api-reference/algorithms/templates/sys-dictionary-template.md) — `algorithms.template-dictionary`
  说明保留的系统字典 DAO 与模板默认值、传感器和旧流程兼容依赖。

- [ONNX / AI 推理接入设计（Deferred） \[规划\]](../../02-developer-guide/core-concepts/onnx-inference-future-design.md) — `algorithms.onnx`
  尚未实现的 ONNX 接入设计：保持基础产品无 ONNX 运行时，新增 adapter 前须明确模型与验收门禁。
