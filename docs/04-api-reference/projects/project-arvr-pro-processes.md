---
knowledge_id: "projects.arvr-pro-processes"
knowledge_type: "guide"
status: "current"
summary: "配置 ARVRPro 流程组、流程解析映射、实例 Recipe、外部相机参数与雷鸟切图，说明运行时覆盖、结果快照、配置保存和有效迁移规则。"
aliases: ["ARVR 流程组", "流程解析映射", "流程下拉仅显示当前组", "ARVR Recipe", "实例 Recipe", "外部相机参数", "相机参数覆盖", "覆盖相机参数", "FlowCameraParameterOverrideConfig", "ReadCanvasSnapshot", "雷鸟切图", "PictureSwitchConfig", "ProcessWithRecipeBase", "ResultParserMetas", "ResultProcessResolver", "ProjectARVRProProcessGroups.json", "ProcessGroups.json", "MTFH07", "MTFV07", "MTFHV048", "MTFHV058ProcessConfig", "图像文字颜色", "VR MTF 分区", "VRMtfPartitionProcess", "VRMTFH", "VRMTFV", "W25", "鬼影解析", "RingGhostProcess", "RingGhostTestResults", "GMR1", "GMR2"]
code_paths: ["Projects/ProjectARVRPro/Process/", "Projects/ProjectARVRPro/Recipe/", "Projects/ProjectARVRPro/Services/PictureSwitchService.cs", "Projects/ProjectARVRPro/ARVRWindow.xaml.cs", "Engine/ST.Library.UI/NodeEditor/STNodeCanvasSnapshot.cs"]
related: ["projects.arvr-pro", "projects.arvr-pro-demura", "flow.templates", "ui.property-grid"]
---

# 配置 ARVRPro 流程、解析映射与 Recipe

流程组定义测试顺序，处理类型解析 Engine 输出，Recipe 定义限值和修正。项目装载、Socket 和结果查询见 [ProjectARVRPro](./project-arvr-pro.md)。

## 区分流程与解析映射

打开 `ProcessManagerWindow` 后，先选择要维护的内容：

| 对象 / 页面 | 用途 | 执行关系 |
| --- | --- | --- |
| 流程组 / `ProcessGroup` | 保存某个产品或场景的有序步骤 | `ActiveGroup` 决定当前组；`ProcessMetas` 指向该组步骤 |
| 流程步骤 / `ProcessMeta` | 绑定 Flow 模板、处理类型、私有配置和可选切图 | RunAll 按顺序执行启用项 |
| 其他配置 | 设置 VID 相机、测量方式、输出单位、限值和 K/B，以及 LUX 设备号 | JSON `MeasureVID` 与 LUX `T0001` 共用 VID 参数。切换单位后需核对限值，修改会自动保存 |
| 流程解析映射 / `ResultParserMetas` | 为流程模板指定跨组使用的处理类型、Process 参数与 Recipe | 当前组未配置对应处理类型时按映射解析，不会增加 RunAll 步骤 |
| 外部对接 | 查看插件版本、输出模式和 Demo 版本，复制命令示例 | 自动检查 Demo 版本，失败时可点 **刷新版本** 重试。详见[对接示例](./project-arvr-pro-integration-demo.md) |

`FindProcessMetaForTemplate` 依次查活动组与解析映射，按不区分大小写的模板名取首个已配置处理类型的项，不按 `IsEnabled` 过滤。类型暂不可用时仍可能命中，启动会提示恢复或重配。

**从当前组复制** 按步骤顺序补齐映射，含停用步骤。每个模板只取首个可用方案，跳过空模板名、空流程和无法加载的类型。Process 和 Recipe 独立复制，切图、相机覆盖和 `SocketCode` 不复制。保存后选中首条新增映射。

**模组检测设置 → 界面显示 → 流程下拉仅显示当前组** 默认关闭。开启后仅限制检测窗口右上角的模板列表，组内停用项仍可单测。流程组配置、一键执行和外部指令不受影响。

主程序左侧的“工作流程”独立提供当前组和跨组搜索。ARVRPro 已加载流程组时使用内存中的步骤，否则只读项目已保存的专用流程组文件。主画布切换只选择流程模板，不执行项目步骤，也不套用其切图、相机覆盖或 Recipe。

选中步骤或解析映射，点右侧 **处理类型 → 导出解析**，可复制或另存当前输出 Key 的 C# 示例和结果类型。用 Newtonsoft.Json 解析完整的标准 `ProjectARVRResult` 回包，按 `Data` 下的字段取值。此功能不执行流程，空流程无业务字段，Legacy 扁平格式不适用。

流程和批次重放通过 `IProcessExecutionContext` 读取[原批次数据库](./project-arvr-pro.md#主链路)。原库中的算法数据缺失或读失败时，按对应解析器的缺测规则处理。独立调用无参上下文或 `DemuraAoiParser.ParseAsync(int, …)` 时使用已配置的连接。

## 配置一个测试方案

操作前应已准备目标 Flow 模板、对应结果类型及设备配置；修改方案后不要立即在未获授权的设备上运行。

1. 在 **一键执行流程组** 顶部选择组名，或点击 **添加组** 并输入新名称。当前组有步骤时默认复制该组，也可在 **复制来源** 选择其他有步骤的组或 **空白组（不复制）**。新组保留源组的步骤顺序、启停状态、参数、相机覆盖、切图和 `SocketCode`。步骤参数各自独立，引用的 Flow 模板仍然共用。
2. 新增流程项时先选择 Flow 模板。名称默认沿用模板名，在当前流程组内遇到重名时依次尝试 `（1）`、`（2）` 等后缀，比较时忽略大小写。可手动改名，切换模板时保留手填名称。确认名称后点击 **下一步** 选择处理类型。
3. 需要让操作员在 Flow 外调整单相机曝光或校正模板时，在流程模板下勾选 **覆盖相机参数**。界面会从当前模板同步节点值，再显示可编辑项。
4. 在 **Process** 中配置解析 Key、输出 Key、结果图显示内容及该处理类型的行为参数，在 **Recipe** 中填写限值和修正系数。
5. 需要执行前切图时，在 **切图** 中启用并配置串口指令、期望返回值、超时和稳定时间。点击顶部的 **连接与切屏** 可配置全局串口参数和手动调试。**保存连接设置** 只保存串口、波特率、超时和切图时自动连接选项，不连接设备、不发送指令。实际连接和手动切图仍需分别操作，并确认设备授权。
6. 用步骤卡片上的开关决定 RunAll 是否包含该步骤。上移、下移和拖动均需确认保存，保存成功后应用新顺序。复制步骤或流程组后重新核对模板、外部相机值、Key 和切图指令。
7. 需要跨组复用解析方案时，在 **流程解析映射** 点击 **从当前组复制**，也可以点 **新增映射** 单独配置。选中映射后，在右侧修改 Recipe 和 Process。
8. 检查保存错误提示和日志，导出配置留存，再在授权环境验证实际顺序、解析值和结果输出。

步骤卡片按执行顺序排列，编号与右侧详情一致。双击卡片、点击铅笔或按 **F2** 可直接编辑名称、流程模板和处理类型。仅在 Socket 解析模式为 `Text`（LUX）时，卡片显示已填写的 `SocketCode`，快速编辑也会显示该输入框。切回 `Json` 后隐藏并保留原编码。

按 **Enter** 保存或 **Esc** 取消。切换模板会清除本步骤的相机参数覆盖，切换处理类型会使用新类型的 Process 和 Recipe 参数。保存失败时，原步骤和编辑内容都会保留。右侧的 **切换** 可打开完整选择窗口。

流程组始终占一行。宽度足够时，点击组卡片直接切换。放不下全部卡片时，点击当前组名展开下拉列表。组名旁显示总步数，含停用项。调整窗口宽度会保留当前组和所选步骤。当前组旁的 **…** 菜单提供重命名、复制组和删除组。**配置文件** 菜单用于导入、导出配置。

删除组或步骤前会提示确认，最后一个组不能删除。添加组、复制组、删除组和删除步骤在配置写入成功后才更新列表。启停和右侧参数的修改会直接保存，关闭窗口不能撤销已保存的修改。排查配置写入时间时，在反馈的应用日志中搜索“已保存 ARVRPro 流程配置”。

流程模板按名称关联，忽略大小写。模板改名或删除后，列表保留旧名并标红警告，右侧提示修复入口。点步骤的 **重新选择流程模板** 或映射的 **编辑映射** 重新选择。编辑器不会默认改用首项，仅更换处理类型也保留旧名。模板增删或改名会刷新提示。运行时缺少模板会终止本次测试，报错指出流程项、模板名和配置位置。

## 步骤字段

| 字段 | 含义 |
| --- | --- |
| `Name` | 步骤显示名称 |
| `FlowTemplate` | Engine Flow 模板名称 |
| `ProcessTypeFullName` | 处理类型完整名称，用于持久化和恢复。当前宿主暂时无法加载类型时，仍保留原类型名和配置，可重新安装处理器后恢复 |
| `IsEnabled` | 是否进入启用步骤序列，默认 `true` |
| `SocketCode` | `Text` 模式下 LUX 命令 `T00XX` 的末两位，默认空；独立于步骤顺序，`00`、`01`、`31` 为专用命令 |
| `ConfigJson` | 当前处理实例的行为配置与内嵌 Recipe |
| `PictureSwitchConfig` | 步骤启动前的切图配置 |
| `FlowCameraParameterOverrideConfig` | 该步骤运行时使用的外部曝光和校正模板覆盖，默认关闭 |

Flow 执行、项目解析和最终判定分别有状态。`IProcess.Execute` 返回的布尔值表示处理是否完成；测量项与聚合结果的 PASS/FAIL 仍由结果数据及 Recipe 决定，不能只看方法是否返回成功。

**输出 Key** 用于结果字典、CSV `Test_Screen`、批次指标和报表分组。光学中心（回包）从本次快照取三轴值，不受 Key 影响。

## 外部相机参数覆盖

**覆盖相机参数** 位于流程模板下方。勾选后从画布快照读取节点曝光和校正模板，供编辑。此操作不连接设备或发送 MQTT。取消勾选会隐藏编辑项，并恢复为关闭、曝光 `100 ms`、空模板。更换模板也会关闭旧覆盖，仅切换步骤则保留已保存的值。

编辑和执行都只查找从默认 Start 可达的唯一 `LVCameraNode` 或 `LocalCameraNode`。运行时开关关闭即跳过，开启后如果入口或节点缺失、匹配到多个节点、曝光无效或本地校正模板不属于目标 `DeviceCode`，则记录原因并按原参数运行。L/BV 将校正模板名交给远端服务校验，留空表示本次不校正。两个参数一起覆盖，仅对本次运行生效。预计时间缓存区分覆盖参数。

从流程下拉框手动执行时，只有该模板唯一对应一个处理项才使用其外部相机参数；同一模板对应多个处理项时保持原流程参数。批量执行始终使用当前处理项的配置。

## Recipe 的范围与修正

内置的有 Recipe 处理类型通过 `ProcessWithRecipeBase<TConfig, TRecipeConfig>` 返回 `Config.RecipeConfig`。每个流程步骤和解析映射持有自己的配置实例；复制时通过配置序列化建立独立副本，同类型实例可使用不同限值。

`RecipeBase` 使用 `Min` / `Max` 表示限值，`Fix` / `B` 表示线性修正，`Apply(value) = value × Fix + B`。具体 Process 决定对哪些值应用修正和怎样聚合判定，不能把所有客户判定都推断为统一公式。

未另行指定时，Recipe 按 `下限 ≤ x ≤ 上限` 判定修正值 `x`，某侧限值为 `0` 表示该侧不限。

MTF 经 K/B 修正后按比例限幅到 0～1。越界记警告，非有限值判失败。分区和固定点位的配方沿用算法单位，原始点和标注保留原尺度，分图 048 除外。

**光机标定** 随组导出 `OpticalCalibrations`。复制保留 `OpticalCalibrationId` 和 `OpticalCalibrationEnabled`。新组默认关，关闭保留选择，旧组有 ID 则启用。修改升版，开测冻结生效参数。默认 048 九行，增删后用 `MtfFields` 标识视场和方位。Excel 按行粘贴 H、V，可转置，平均仅留档。

**MTF 048-H、MTF 048-V** 各取本批 ID 最小的 MTF 2.0 结果，多条记日志，首条失败不换条。旧 `ResultName`、`Reference1`～`Reference9` 失效，升级时核对图卡并录入组标定。旧中心、0.4F、0.8F 下限分配至第 1、2～5、6～9 点。逐点 K/B 修正至 0～1，再除以同视场、方位和方向的基准，缺失处保留模组值。判定为 `下限 < 最终值 ≤ 上限`，上限 0 表示不限。

**W255 与按 Key 亮色度** 保留原项目。九个不同 POI 的平均亮度除以光通量得波导光效，亮度均匀性除以光机均匀性得波导均匀性。两项独立判定，缺标定或不足九点时跳过该项，已设限则解析失败。

通用 `MTFProcess` 的算法原值和配方可独立选择比例或百分数。自动模式读取原值参数，旧服务 `CalcMethod=0` 按 `MTF.schema.json` 在缺省 `PercentageDisplay` 时取 true，本地 StripeMtf 保留自身参数。没有明确单位时只接受 0～1，原值超出所选范围则报错。自动配方以任一限值大于 1 为百分数，否则为比例。先把原值换到配方单位再应用 K/B，最后把修正值和限值换为比例。含非零 B 或小于等于 1% 限值的旧配方请明确选择单位并复核。

通用 MTF 的显示单位为 `%` 时，新结果标记 `DisplayAsPercentage=true`，`TestValue` 使用百分数，标准 CSV 同时换算数值和限值。JSON 的 `Value`、`LowLimit`、`UpLimit` 保持比例。无标记的历史快照沿用原值，不从已限幅的 1 推算历史数据。

W255 与按 Key 亮色度用本批 POI 算均匀性，忽略旧结果名和 `PoiAnalysis`。亮度取最小 Y / 最大 Y，色度取点对最大 Δu′v′。旧模板公式不同须复核限值。默认用原值，启用 **从修正后POI重算均匀性** 时先按 Recipe 修正点值。两项再各用 K/B 和限值判定。POI 执行失败、不足两点、缺有限实测 Y、u′、v′ 或计算时亮度非正则失败。YW 仍按两组 POI 本地计算。

棋盘格取匹配模板的 `PoiAnalysis.result.Value`，无匹配才用 POI。执行码非零判失败，旧记录可缺码。失败 POI 不供点位、原图或计算，有效模板仍可判定。模板值或各点 `Y` 须有限，可为零。启用 `ChessboardContrast` 时实测对比度须为正，统一用 `1/(1/实测−1/光机)` 替代杂散光补偿，再用 K/B 和限值判定。分母为零则失败，负值沿用原开关。

W255 和按 Key 亮色度可在 **显示配置** 中分别设置 **亮度均匀性格式** 和 **色度均匀性格式**。亮度默认百分比，色度默认小数。百分比将显示值乘 100，`Unit` 为 `%`。小数使用原值，单位为空。标准 CSV 同步换算数值和限值。Socket 的 `TestValue` 只含格式化数字，`Value`、配方限值与判定保持原尺度。历史结果不重写，W255 旧值已有百分号时只显示一次。

例如同一 `MTFH07Process` 用于两个画面时，为两个步骤分别设置输出 `Key` 与 Recipe；修改其中一个实例不应更改另一个实例的阈值。历史结果保存的配置快照也包括内嵌 Recipe。

共享 `ProcessBase<TConfig, TRecipeConfig>` 与根 `RecipeConfig` 容器仍是兼容接口；内置流程不使用这个共享基类。

## 结果图显示配置

显示配置随处理实例保存在步骤或解析映射的 `ConfigJson` 中。`ResultProcessResolver.ResolveForRender` 在当前模板仍映射到相同处理类型时使用当前实例的显示配置，否则沿用历史解析实例。历史解析、判定与导出优先读取执行快照。

`BlackProcess`、`PoiDynamicProcess`、`White255Process`、按 Key 亮色度、YW 亮色度和棋盘格在 **Process → 显示配置 → 显示内容** 中复用 CVCIE 字段选择器，各实例可选 XYZ、xy、u′v′、CCT、主波长及小数位。CVCIE 全局显示配置不参与。空模板只隐藏详细数据，点位名称仍由全局开关控制。

旧配置没有 `DisplayTemplate` 时，普通亮色度关注点保留全部 CIE 字段和原小数位，YW 与棋盘格只显示 `Y` 两位小数。MTF、畸变和缺陷图层各自定义显示内容。

在 **ProcessManager → 流程解析映射 → Process → 显示配置 → 图像文字颜色** 选择 MTF 058-HV 的数值颜色。重新打开结果图时生效，已保存的标记图不变。

**Process → 输出配置 → 输出Key** 缺省或留空时，White 51、视场角、黑画面分别用 `W51`、`White`、`Black`。前两者共享视场角字典，配方独立。Key 去首尾空白，同字典忽略大小写覆盖，失败只清对应 Key。

White 51 和视场角至少需要一条 FOV。每条须有唯一明细和有限的 `clolorVisionH_Fov`、`clolorVisionV_Fov`、`D_Fov`，实测零参与判定。非零执行码判失败，旧记录可缺执行码。W51 默认按四个发光区角点和历史角度绘制边界、中轴与对角线，关闭 **绘制FOV** 只留边界。

**FOV + 十字** 需同批同图各一条 FOV 和单十字 `FindCross`（`optCenter`），缺路径仅兼容单图。任一支解析失败清两组输出。默认按 `W51` 和 `Optical_Center` 双写兼容字段，六项角度独立应用 K/B 和限值，超限保留读数并判 NG。切换自 White 51 或视场角时保留 FOV 配置，不启用 LUX 回包。

普通光学中心、光学中心（回包）与 FOV + 十字共用 `optCenter` 的 `result[0].center`。有实测时输出全图 `OptCenterX`、`OptCenterY`（px），按各轴 K × 实测值 + B 计算。标记保留实测位置。每轴 0 表示该侧不限，启用限值后缺测解析失败，超限判 NG。

畸变仅画 `TV_distortion.finalPoints`。无 TV 点时不画，其他指标仍参与判定。本地 V2 按保存的行列数连线，无行列信息时仅对九点按 3×3 连线。点序无效或关闭连线时只标点。

畸变从本地点阵 V2 的 `Analysis.Geometry` 读取 `MaximumTiltDegrees`（最大倾斜角，°）和 `MaximumEdgeLengthDifferencePercent`（最大边长差比例，%）。角度包含整体旋转，边长差使用两对边平均长度，与 P9 输出和梯形项修正无关。**Recipe > 四角几何** 对两项分别应用 K/B，默认上下限均为 `0`。显示使用 `ShowConfig`，单位固定为 ° 和 %。几何原始值非有限、为负或倾斜角大于 90° 时解析失败。Legacy 固定字段维持原格式。

同批有多条畸变 2.0 记录时，每条都须有有效实测项。各项按读取顺序合并。后续记录缺少某个几何项时保留先前实测值，整批都没测到的项不输出。同一项重复实测时，快照和标准 CSV 展示最后读到的值，包括零。判定会累计每条记录的结果，先前的超限仍会使本步失败。

光学中心按非 `2.0` 的 `FindCross` 模板名区分 `optCenter`、`ImageCenter`，也支持旧双目融合。单十字取唯一明细首项的 `tilt_x`、`tilt_y` 和 `rotationAngle`。至少一组三轴须实测且有限，零值有效。非零执行码（含本地 `1.0` 失败记录 `LocalFindCross`）或缺测会清除本步旧输出。旧记录可缺执行码。仅有 `ImageCenter` 时 LUX 只回前缀。

### 十字 RGB 分离

`RgbCrossProcess` 要求当前批次恰有一条 `FindCross=63`、`version=2.0` 主记录，且该记录执行成功。JSON 来自公共明细 `ResultFileName`，原图来自该主记录 `ImgFile`。明细不完整时失败，处理器不会扫描目录或回退旧批次。原单十字解析跳过 2.0 记录。

**输出Key** 默认 `RgbCross`，用于 CSV 分组和 `ObjectiveTestResult.DynamicRgbCrossResults`。不同画面用不同 Key，相同 Key 以本次结果替换，解析失败也会写入 `DATA_ERROR`。历史导出沿用快照中的 Key。

通用 artifact JSON 的算法 ID 为 `colorvision.display.rgb-cross-registration`。存在 `rgb-cross-measurement` 时按其 `schemaVersion` 读取结构化测量并核对执行标识。旧导出使用 `RGB-cross-separation` 与 `rgb-cross-regions`。算法版本用于记录测量来源。现场验证脚本的 `measurements.json` 不支持导入。

当前对接 schema `1.2.0` 见十字 RGB 的导出契约。项目继续接受 3×3 `1.0.0` 和可变布局 `1.1.0`，旧结果从通道几何推导 R-G、B-G。结果快照固定布局，判定按配置点数核对完整性。`capabilityProfile` 仅标识测量能力。 [十字 RGB 导出契约](../algorithms/detectors/rgb-cross.md)

独立实现方也可使用精简 JSON：根字段 `width/height/points`，默认九点 `id=1..9`，其他布局需增加 `grid: {rows, columns}` 并连续编号到全部点数，各点 `R/G/B` 通道含 `horizontal/vertical` 的 `[x,y,width,height]` 矩形，`separation` 为最大对应边缘差。无效通道为 `null`，点位分离为 `null` 且必须给出 `reason`。此格式不要求提供宿主项目、数据库或算法实现元数据；解析后沿用相同几何校验、判定和渲染，保留原格式兼容。

JSON 文件限制为 32 MiB；解析检查点位数量与配置布局、编号、行列、有效性、有限数值、RGB 几何及分离值一致性。v1 还检查原图尺寸、搜索区和汇总计数。有效几何均为原图像素坐标，绘制每通道横臂和竖臂框，可分别关闭 RGB 边缘或点号数值；原图尺寸不匹配或坐标越界时跳过叠图。v1 没有指定原图时可按保存的尺寸用空白底图显示，旧通用 JSON 不含尺寸时数据库记录必须关联原图。原图由同批次数据库记录绑定；若 JSON 有 SHA-256，执行解析时校验原图文件摘要。

**Recipe → 在本项目判定** 默认关闭。读取成功即报告 `Completed`，结果区显示“完成”，快照保留 `MEASURED` 或 `INVALID` 及缺测空值，整组判定不受影响。文件或解析错误始终失败。

开启后对每点的 R-G、B-G 最大绝对边缘偏移分别应用 [Recipe 修正与限值](#recipe-的范围与修正)。K/B 和上下限须有限，两侧都非零时下限不得高于上限。全部点位有效且在限值内为 `PASS`，超限为 `FAIL`，含无效点为 `INVALID`。旧单上限配置需重新设置 `EdgeSeparation`。`Comparisons` 中的 `Value` / `JudgedValue` 分别保留原值和修正值，`MaximumEdgeSeparation` 保留旧三通道极差。标准 CSV 与动态指标均使用 `Pn_R-G`、`Pn_B-G`，并保留各自状态。

标签显示点号和各通道对的 px 数值，缺失用 `—`。开启项目判定后，右侧结果区才显示逐点判定。

历史 `ViewResultJson` 保存主记录 ID、原测量、JSON 摘要、原图绑定及当次 Recipe、修正值和逐点状态。现场验收需核对实际数据库、原图身份与客户许可。

## 选择处理类型

按 **Ctrl+F** 跨分类搜索名称或功能，**Esc** 清空搜索。卡片和右侧预览使用内置示意图，点击预览可放大，取消 **显示测量标记** 可看底图。实际图卡和点位由 Flow 决定。切换卡片会保留本次编辑的草稿，保存时只应用选中的类型。

下列类型仅默认 Key 同步写入旧字段，缺省或留空视为默认。自定义 Key 仅替换专属字典中的对应画面，保留其他动态测量。

| 类型 | 默认 Key | 结果字典 | 旧字段 |
| --- | --- | --- | --- |
| 畸变 | `Distortion` | `DistortionTestResults` | `DistortionTestResult` |
| 光学中心 | `Optical_Center` | `OpticCenterTestResults` | `OpticCenterTestResult` |
| 棋盘格 | `Chessboard` | `ChessboardTestResults` | `ChessboardTestResult` |

加载或导入时，上述旧动态步骤和映射自动转为普通类型，保留配置和 Key，旧 `Name` 转为 Key。历史快照仍可回放和导出。

**空流程 → 空流程** 仅记录 Flow 执行结果，模板正常完成即通过。手动运行无解析映射的模板也用空流程。已保存的类型无法加载时，启动失败并显示原类型名，请恢复处理器或重选类型。

**ARVR → 缺陷检测 → 圆环鬼影** 对应 Flow 的[圆环鬼影节点](../algorithms/detectors/ring-ghost.md)，接受校正的 CVCIE Y 平面、线性 RAW 或 TIFF。每步要求本批次唯一成功的 `Ghost` / `ring-ghost/1.0` 结果及完整明细和文件，出错不回退旧批次或远端 Ghost2.0。

仅输出一、二级鬼影平均亮度相对主像的百分比 `GMR1`、`GMR2`。阶次按节点映射，单环归一阶。正式判定须明确使用校准的 CIE Y 平面。只有 RAW 灰度或来源不明时，保留候选环、参考比例和原图位置供复核，记 `DATA_ERROR`。

排除孤立热噪点后主环仍饱和或疑似饱和时，保留参考比例并显示告警。饱和、定位、分级或数据异常均记 `DATA_ERROR`，清除同 Key 旧值，测量项与 CSV 留空。输出 Key 默认 `RingGhost`，不同画面可分设，项目 JSON 写入 `ObjectiveTestResult.RingGhostTestResults[Key]`。标准 CSV、批次指标和自定义值均取这两项。

实例 Recipe 默认上限各为 1%、0.5%，等于上限通过，限值 0 表示该侧不限。非零值应用 K/B，正常未检出记 0。超限时解析完成，总结果失败。历史与导出沿用原测量、源主记录、当时限值与修正值。默认重放保存的几何叠图，尺寸不符跳过。现场验收需核对 MySQL、测量硬件与瑞淀对照输出。

同轮同 Key 的圆环鬼影批次宽表取后一步，两项均缺测且状态为 `DATA_ERROR` 时留空。缺处理类型、Key 或状态的旧快照取首次结果。标准步骤 CSV 保留每一步。

**ARVR → 缺陷检测 → 方块拖尾宽度** 读取 Flow 在本批次保存的唯一成功记录 `TrailingWidth` / `TrailingV2`。点位和阈值由 [Flow 拖尾节点](../algorithms/detectors/display-metrology.md#方块拖尾宽度) 确定。使用 POI 时，节点将模板映射到搜索矩形，P1 起按实际点序编号。默认 Key 为 `TrailingWidth`，显示每点四边最大值，可展开左、右、上、下（`P1_L`、`P1_R`、`P1_T`、`P1_B` 等）。标准回包使用 `TrailingWidthTestResults[Key]`，按点读取 `Points`。每边和 `MaxTrailingWidth` 共用上限（px），0 仅测量，达到正上限即失败。缺测、重复或无效时清除同 Key 旧值并报错。历史 CSV 保留原 Key、限值和方向。

旧版**拖影亮度比** `DragGhostProcess` 已移除，历史可查看、导出 CSV。旧配置保留但执行会报类型不可用，请停用旧步骤、删除旧步骤与映射或重选处理类型。

类型由 `ProcessManager.LoadProcesses` 从已加载程序集发现，界面分类由 `ProcessTypeCatalog` 提供。下表用于定位处理实现，实际能否测量还取决于绑定的 Flow 输出、设备和 Recipe。

| 能力 | 类型 / 位置 | 选择要点 |
| --- | --- | --- |
| 固定白场 | `White255Process`，`W255/` | 白场亮色度、均匀性等结果 |
| White 51 | `White51Process`，`W51/` | 写入 `FieldOfViewTestResults[Key]`，`W51` 或 `White` 同步更新 `W51TestResult` |
| 黑场与 FOFO | `BlackProcess`，`Black/` | 写入 `BlackTestResults[Key]`，`Black` 同步更新 `BlackTestResult`。黑场需有可读的 POI 实测点位，任一黑场 POI 主记录执行失败或缺测时清除本步旧输出。普通 FOFO 使用 `W255TestResult` 和黑场的中心亮度，黑场中心由 `Key_Center` 指定。`IsUsingNing` 要求各黑场点有有限的实测 `Y`，按两场全点亮度之和计算一次。单独黑场保留点位，省略 FOFO |
| 黑态亮度 | `BlackLuminanceProcess`，`BlackLuminance/` | 独立采集纯黑图，输出 `BlackLuminance` 分组的最大、最小和 `Ldark` 平均亮度 |
| 按 Key 亮色度 | `LuminanceChromaticityProcess`，`KeyedResults/LuminanceChromaticity/` | 独立输出 Key、中心点 Key；`Key=White` 同时写入 W255 兼容结果 |
| YW 亮色度 | `LuminanceChromaticityYWProcess`，同上 | 12×7 与 8×7 两组 POI、均匀性及独立 Recipe；同批次同点数候选重复时取结果主表 Id 最大的后生成结果 |
| FOV + 十字 | `FieldOfViewCrossProcess`，`KeyedResults/FieldOfView/` | 同图六项角度，可选中心 X、Y，分组导出 |
| 按 Key 视场角 | `FieldOfViewProcess`，`KeyedResults/FieldOfView/` | 水平、垂直、对角 FOV；`Key=White` 同时写入 W51 兼容结果 |
| 棋盘格 | `ChessboardProcess` | 按 Key 保存棋盘格对比度 |
| 畸变 | `DistortionProcess` | 批次内每条畸变 2.0 记录均需唯一可读的结果明细和至少一个有限实测指标。非零执行码直接使步骤失败。旧记录未填执行码时仍校验明细。TV 比值按水平和垂直成对读取。缺省的可选指标省略，实测零值保留 |
| 光学中心 | `OpticCenterProcess` | 按 Key 保存光学中心和图像中心的三轴角度 |
| 光学中心（回包） | `OpticCenterLuxProcess`，`OpticCenter/` | 继承普通光学中心；选择此类型即通过回包接口返回本次三轴值，不限定设备号或流程命令，切换类型后核对 Recipe |
| 十字 RGB 分离 | `RgbCrossProcess`，`OpticCenter/` | 在“光学与几何”选择，见[输入、显示与判定](#十字-rgb-分离) |
| 圆环鬼影 | `RingGhostProcess`，`Ghost/` | 在“缺陷检测”分类读取本地圆环结果，对外输出 GMR1/GMR2，正常未检出为 0 |
| 方块拖尾宽度 | `TrailingWidthProcess`，`Ghost/` | 默认 3×3，整体 Max 及 36 个方向值，原左右明细之后追加上下明细 |
| 动态 POI | `PoiDynamicProcess`，`POI/` | 解析当前批次的 `POI_XYZ`。填写“算法名称过滤”后，仅汇总 `TName` 包含该文本的记录，忽略大小写。没有匹配点位时，默认判失败并清除本步旧输出。关闭“无关注点判失败”后可保留空结果 |
| 杂散光 | `StrayLightProcess`，`POI/` | 按主像和杂散光 POI 亮度计算比值，背景光可选 |
| MTF 通用 | `MTFProcess` | 要求 `result[].mtfValue` 有限，零值有效。缺测、无效或平铺结果执行码非零时失败并清除该 Key。失败记录先看明细，无明细依据时只认本地 `StripeMtf` 显式图案，仅分组的跳过，归属不明记警告 |
| VR MTF 分区 | `VRMtfPartitionProcess`，`MTF/VRPartition/` | H/V 实例分别配置网格、圆环及输出 Key，各区 Min/Max/Average 使用独立 Recipe |
| MTF 048-HV / H / V | `MTFHV048Process` / `MTFH048Process` / `MTFV048Process` | 分图输出 MTFH1～9、MTFV1～9 |
| MTF 058-HV / H / V | `MTFHV058Process` / `MTFHProcess` / `MTFVProcess` | 0、0.5、0.8F |
| MTF 0368-HV | `MTFHVProcess` | 同图双向，13 组 |
| MTF 07-H / V | `MTFH07Process` / `MTFV07Process` | 中心和 0.7F 四角 |
| MTF 0478_5-HV | `MTFHV0478_5Process` | 狮子项目 11 点双向 |
| MTF 自定义组合 | `CustomMTFProcess` | [点位、方向、限值和多画面导出](./project-arvr-pro-protocol.md#自定义-mtf) |
| 屏幕缺陷 | `DetectScreenDefectsProcess` | 选择批次中最新匹配的检测主记录。非零 `ResultCode` 表示执行失败，清除当前输出。未写入执行码的旧记录继续校验最新明细。内联或文件结果须含非负整数 `DefectCount`。实测为零且无缺陷框时通过，正计数判失败且缺陷框可省略。明细缺失、损坏或零计数与缺陷框矛盾时，解析失败并清除当前输出 |
| AOI | `AOIProcess` | OLED AOI 结果。同一 SN 的原图和算法附件保存在同一目录。已有同名文件时，新附件使用 `_2`、`_3` 等后缀，已有证据保留 |
| Demura | `DemuraProcess` / `DemuraAoiProcess` | 补偿准备与[烧录](./project-arvr-pro-demura.md)，或补偿后的 AOI 判定。选中的 W255 图像关联记录执行码非零时，跳过该图像的均匀性计算。W255 必需时报告数据错误，选配时记录警告。执行码缺省的旧记录继续校验图像 |
| 空处理 | `BlankProcess` | 无业务解析的回退处理，不作为普通处理类型选项展示 |

### 杂散光 POI

在流程步骤或解析映射选择 **杂散光**。同一流程使用现有 POI 节点测量 ROI 并保存 `POI_XYZ` 到数据库。

- 主像和杂散光必填，各组至少填写模板名或点位名。背景光的模板和点位都留空时，背景光按 `0` 计算，CSV 省略背景光点位行。在 **Process** 点击 **编辑点位列表** 逐项增删，或粘贴用逗号、中文逗号或换行分隔的点位全名。只填模板时取其全部点位。匹配忽略大小写和首尾空格。使用「关注点布点(Re) → 校正+实时 POI」时，模板名留空，按结果点名分组。
- 各组取 Y 亮度算术平均。`Lstray light =（杂散光均值 − 背景光均值）÷ 主像均值 × 100%`，保留带符号的结果。**Recipe → 杂散光上限 (%)** 默认 `0.1`，等于上限时通过。主像均值须大于零。缺少点位、亮度无效或分组重叠时，步骤报告原因并清除该前缀的旧点位结果。
- 标准 CSV 和 SZ CSV 写入 `Lstray light`（`%`），并保留现有分组 POI 明细。SZ 遇到无效测量时比值留空并标记 `fail`。默认上报画面名为 `StrayLight`，分组点位在 `StrayLight_MainImage`、`StrayLight_BackgroundLight`、`StrayLight_Signal` 下。历史结果使用测量时保存的分组、比值和上限。

### VR MTF 分区

在 MTF 分类选择 **VR MTF 分区**（`VRMtfPartitionProcess`），读取 MTF 2.0 结果并按自然点名顺序逐行铺成正方形网格，再按到中心的距离划分互斥的 A/B/C/D 圆环。每区输出 Min、Max、Average，保留原测量点；边界点归入半径较小的一圈，最外圈之外的点不参与区域汇总。结果图按 A灰/B绿/C蓝/D黄/圈外红着色；区域归属随结果保存，后来修改半径不会重新划分历史图。

H/V 使用两个独立实例和不同输出 Key，如 `VRMTFH`、`VRMTFV`。以 30×30 网格为例，中心为 14.5，H 的四个半径可设为 1/4/9/15，V 可设为 1/2/4/7.5。批次有多份 MTF 结果时，按实际结果名筛选为唯一候选。区域统计保持 MTF 输出尺度。K/B 和上下限在实例的各项 Recipe 中配置。

区域测量使用实例 Recipe 判定，并计入当前流程总结果。选中 MTF 主记录的执行码非零时直接判失败，旧记录允许省略执行码。流程失败、网格点数不符、非有限数值、无效分区参数或空区域都会清除该输出 Key 的旧测量。结果进入标准 CSV、结果详情和历史快照导出。点名保留来源中的下划线。

配置完成后用现场 Flow 和测量批次核对点名排序及网格方向。

### MTF 0478_5-HV

在流程步骤或解析映射中选择 **ARVR → MTF → MTF 0478_5-HV**。从 MTF 2.0 的 `resultChild` 读取 `horizontalAverage`、`verticalAverage`。有多份结果时可按主记录名称筛选。上游分组按下表使用点位全名。

| 视场 | 分组点名（报表顺序） | Recipe 默认下限 |
| --- | --- | --- |
| 0F | `Center_0F` | 0.6 |
| 0.4F | `Left_0.4F`、`Up_0.4F`、`Right_0.4F`、`Down_0.4F` | 0.5 |
| 0.7F | `Left_0.7F`、`Right_0.7F` | 0.4 |
| 0.85F | `LeftUp_0.85F`、`RightUp_0.85F`、`RightDown_0.85F`、`LeftDown_0.85F` | 0.3 |

配方按视场配置四个下限，H/V 共用一个上限，默认 `1`。每个测量值必须严格大于所在视场的下限，且严格小于上限，等于任一边界时判失败。11 个点的 22 个方向全部通过，步骤才通过。缺测或无效的方向数值留空并判失败。现场需核对各视场的实际采样位置及直径 4° 的采样区域，解析按上游返回的点名和实测值判定。

### 解析 Key 与输出 Key

解析 Key 用于匹配 Engine 已产生的结果名称；输出 Key 用于区分项目聚合结果中的不同画面，不能互相替代。

- 按 Key 亮色度默认 `Key=White`、`CenterKey=P_5`。固定 W255 默认 `Key_Center=P_5`。若 W25 模板使用 `P_9`，按实际点名配置。中心点必须包含有限的 `Y`、`x`、`y`、`u`、`v`、`CCT` 实测值。实测零值沿用既有非正值处理和配方判断。中心色温 K/B 修正后参与步骤判定，默认范围为 6000–7000 K，边界值通过，限值为 0 的一侧不限。
- 固定 W255 和按 Key 亮色度均使用当前 POI 修正后的实测亮度，分别取算术平均值 `AverageLuminance`、最大值 `MaximumLuminance` 和最小值 `MinimumLuminance`，单位为 nit。各项分别应用 Recipe 的 K/B 和上下限，参与步骤和批次判定。边界值通过，默认 `0/0` 表示两侧不限。结果详情、标准 CSV 和嵌套 Socket 输出值、限值和判定，旧快照缺项时省略。
- 黑态亮度使用本步骤 `POI_XYZ` / `POI_Y` 的实测 Y（含 0）。`Ldark` 平均全部点位，狮子 1.0 使用 `Leo10_test_dark.bmp` 和九点模板。各项独立应用 Recipe K/B 和限值，写入详情、标准与 SZ CSV。旧快照缺项省略。POI 执行失败、明细为空或缺少实测 Y 时，本步骤失败并清除旧输出。
- 固定 W255 未测 FOV 时只判亮色度，步骤 CSV 省略视场角。有 FOV 时按 White 51 的规则逐条校验，任一无效则判解析失败并清除本步旧输出。
- 固定 W255、按 Key 亮色度和 YW 的均匀性在快照中保留比例。标准步骤 CSV 与旧聚合的标准导出按快照单位写值和上下限，单位为 `%` 时将比例乘以 100，小数模式直接写比例。历史重放以保存的单位为准。LUX 客户 CSV 和批次指标继续沿用各自的取值格式。
- Demura AOI 的 `W255LuminanceUniformity` 在标准步骤 CSV 中也按百分数输出测量值和上下限。光谱仪原生百分数直接使用实测值。
- 048、058 各行依次为 HV（同图双向）、H、V。048 测 0/0.4/0.8F，竖线测 H、横线测 V。058 测 0/0.5/0.8F，保留横线 H、竖线 V。0368-HV 测 0/0.3/0.6/0.8F。每组须有有限的 `horizontalAverage`、`verticalAverage`，058-HV 另需 `Average`。分图各需九个有限的 `mtfValue`。
- 实测零值按配方判定。缺点、缺值或匹配主记录执行码非零时失败并清除旧结果。0368-HV 输出单项，048-HV 和无 Key 的 058-HV 沿用列表，仅清除本实例的条目。
- 07 五点各有解析 Key 与 Recipe。五个有限值齐全后按画面 Key 写入 `MTFH07TestResults` 或 `MTFV07TestResults`。缺测、解析失败或匹配当前点位的执行码非零时，该画面判失败并清除同 Key 旧值。无法匹配点位的失败记录记入日志。
- 同一结果字典应配置不同输出 Key。通用 MTF 多个启用步骤同名时，最后一步保留原 Key，之前的步骤追加 `_StepN`（N 为组内从 1 起的步骤位置，若与已有通用 MTF Key 冲突则追加下划线）。生效名称写入步骤快照，原流程配置不变。其他解析器同名仍写到同一项。

## 雷鸟切图

| 配置项 | 默认值 | 含义 |
| --- | --- | --- |
| `IsEnabled` | `false` | 是否在步骤启动前切图 |
| `Mode` | `Thunderbird` | 当前支持雷鸟串口 |
| `SendCommand` | `PIC1` | 发送指令，可按画面选择预设 |
| `ExpectedResponse` | `succeed` | 期望返回值 |
| `TimeoutMs` | `1000` | 指令等待毫秒数，属性至少为 1 |
| `SuccessDelayMs` | `500` | 成功后的稳定等待毫秒数，属性至少为 0 |

`PictureSwitchService` 在执行 Flow 前运行。串口未连接时，仅在全局 `ThunderbirdAutoConnect` 开启且串口号已配置时尝试连接。切图失败会记录 `PictureSwitchFailed`，不会启动该步 Flow；RunAll 根据 `AllowTestFailures` 决定继续下一步或结束。

## 保存、导入与恢复

[工位备份包](../engine-components/workstation-backup.md)按清单恢复 SQL、项目设置和整套 v3 流程组，整项替换公共前后处理及设备运行设置。

“添加组”和“重命名”共用 `ProcessGroupNameWindow`，重命名时全选原名。确认时去掉首尾空白，拒绝空名、控制字符和重名（忽略大小写）。新组自动激活，改名保留实例及参数。取消或关闭不写入。保存失败会提示并保留输入供重试，内存、活动组和配置文件不变。

`ViewResultManager.DirectoryPath` 下的 `ProjectARVRProProcessGroups.json` 默认位于 `%APPDATA%\ColorVision\Config`。v3 保存活动组序号、流程组、独立解析映射和兼容 Recipe 容器。每项的 `ConfigJson` 含配置和 Recipe。同级的相机覆盖字段缺失时默认关闭。

同目录临时文件刷新后替换正式文件，前一版保留为 `.bak`。保存失败会记录 `保存ProjectARVRProProcessGroups.json失败`，Recipe 编辑另有提示。此时内存可能与磁盘不同，请检查路径、权限及空间后重试。

| 入口 / 来源 | 当前行为 |
| --- | --- |
| 导出配置 | 生成 `.arvrprocess.json`，包含流程组和解析配置，供对应项目导入 |
| 导入配置 | 读取并校验配置后应用；持久化失败时保留原内存和磁盘配置 |
| 启动加载 | 优先读取 `ProjectARVRProProcessGroups.json`；文件不存在时，只从能明确识别为 ARVRPro 的旧共享 `ProcessGroups.json` 或 `ProcessMetas.json` 复制迁移 |
| 低于版本 3 的组配置 | 从各组按模板名补建解析映射，跳过空处理及已有映射，并保存迁移结果 |

旧共享文件保持原样，归属无法确认时跳过迁移。新格式文件损坏时不会自动回退旧 `ProcessMetas.json` 或 `.bak`。没有有效流程组时可能出现 Default 空组。看到空组时，先检查加载日志和原文件，再决定如何恢复。

历史解析由 `ResultProcessResolver` 优先使用记录中的类型完整名和 `ProcessConfigJson`。找不到完整名时仅接受唯一的同类名类型。历史查看可以按模板兼容解析，恢复配置出错时记录警告并使用默认配置。标准步骤 CSV 和批次指标要求能够恢复保存的类型与配置。恢复失败时日志列出跳过的步骤。单条和批次历史导出有步骤无法回放时，以同一记录的聚合快照补齐缺失的测试组和指标。已回放的值（含空值）优先。批次以首条有指标的记录确定列，并保留所有记录的 SN 和时间。

## 验证入口


串口切图、Flow 实际输出和客户阈值应在授权环境验证。
