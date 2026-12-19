---
knowledge_id: "ui.database-query"
knowledge_type: "topic"
status: "current"
summary: "高级查询按常用字段和日期范围筛选，结果回到原列表，窗口显示条数、耗时和 SQL。支持最近查询、后台读取和只读模式，表维护作用于整表。"
aliases: ["通用查询", "高级查询", "查询窗口", "查询条件保存", "筛选结果", "SQL预览", "清空条件", "清空表", "截断表", "查询取消", "GenericQueryWindow", "GenericQuery", "QueryCondition", "QueryOperator", "GenericQueryConditionSupport", "GenericQuerySessionStore", "GenericQueryBaseConfig", "GenericQueryViewOptions", "最近查询", "查询结果摘要", "整天查询"]
code_paths: ["UI/ColorVision.Database/GenericQueryWindow.xaml", "UI/ColorVision.Database/GenericQueryWindow.xaml.cs", "UI/ColorVision.Database/GenericQuery.cs", "UI/ColorVision.Database/GenericQueryConditionEditor.xaml", "UI/ColorVision.Database/GenericQueryConditionEditor.xaml.cs", "UI/ColorVision.Database/GenericQueryViewOptions.cs", "UI/ColorVision.Database/GenericQueryConditionSupport.cs", "UI/ColorVision.Database/GenericQuerySessionStore.cs", "UI/ColorVision.Database/IEntity.cs", "Engine/ColorVision.Engine/Messages/MessagesListManager.cs", "UI/ColorVision.SocketProtocol/SocketMessageManager.cs"]
related: ["ui.database", "ui.sqlite-storage", "operations.data", "ui.socket-protocol"]
---

# 通用查询、条件会话与整表操作

高级查询（`GenericQueryWindow`）会在查询成功时直接替换原业务列表。窗口保留筛选条件和本次查询摘要，点击“返回列表”查看结果。关闭窗口不会撤销已执行的查询。

1. 直接填写常用字段，例如项目记录的 SN、批次 ID，相机记录的批次 ID、设备编码，或算法记录的批次 ID、模板名称。消息列表用发送时间，Socket 用消息时间。窗口打开和切换筛选时不执行 SQL，调用方仍可能提前初始化数据库。
2. 选择今天、昨天、近 7 天或自定义日期。近 7 天包含今天，自定义范围包含结束当天。时间按本机日期解释，不做时区换算。若需限定其他字段或重复比较同一字段，用“添加条件”。
3. 在值框按 Enter 或点击“查询”。结果标明返回条数、耗时和是否达到数量上限，不提供总数或分页。修改条件后，已有摘要会标记为上次结果。Ctrl+Enter 在查到记录后直接返回原列表，零条时保留窗口。
4. “最近查询”只回填成功执行过的条件、排序和数量，确认后再查询。清除条件、清空查询记录和整表操作的影响范围各不相同。

## 字段、条件与 SQL

`GenericQuery<T>` 复用 `GenericQuery<T,TResult>` 的查询与结果提交逻辑，实体 `T` 实现 `IEntity`。`GenericQueryWindow.ShowFor(query, options)` 统一设置父窗口并模态显示。`GenericQueryViewOptions` 可指定标题、日期字段 `DateField`和最多两个常用字段 `QuickFields`，字段用实体属性名（建议 `nameof`）。未提供时按已有字段选择默认项。旧入口仍可使用 `new GenericQueryWindow(query)`。

`GenericQueryConditionSupport.GetQueryableProperties` 选取公共实例可读、非索引属性，排除 `SugarColumn.IsIgnore` 和 `Browsable(false)`；支持字符串、布尔、日期、Guid、枚举、数值及 nullable 形式。字段存在于实体不保证部署数据库具有相同列或类型。

显示名依次取 `Display`、`DisplayName`、内置字段名映射、属性名；排序先按预设字段优先级，再按当前文化的显示名。SQL 列名取 `SugarColumn.ColumnName`，否则使用属性名。条件值参数化，但列名直接来自实体元数据，本层没有额外的标识符校验；实体元数据应由受信代码维护。

条件数据与 WPF 编辑控件分开，`QueryCondition` 只保存字段、比较方式和输入，`GenericQueryConditionEditor` 负责交互。字段选择器同时展示友好名称和属性名，输入可按显示名、属性名或数据库列名进行包含搜索；每一行独立筛选候选。Enter 确认唯一候选或当前选项后转到值，不同时触发查询。换字段会清除旧值和错误、恢复该类型的默认比较方式，并换成对应的文本、日期、布尔或枚举控件。输入了字段文字但尚未选中候选时，查询会报错，不沿用旧字段或静默忽略该行；完全空白的待填写行不参与过滤。

| 输入 | 当前行为 |
| --- | --- |
| 多条条件 | “添加条件”追加待填写行，顺次追加 AND；可以重复选择同一字段形成范围。更多菜单中的“全部添加”仅补尚未出现的字段，没有 OR 或分组编辑 |
| 字符串 | 默认 LIKE，另有等于/不等于；输入会 Trim；LIKE 包成 `%value%`，用户输入的 `%`、`_` 不转义为字面量 |
| 布尔、枚举 | 下拉选择，提供等于/不等于；枚举传参转换成 Int32，不承诺任意宽整数枚举都可查询 |
| 日期、数值、Guid | 提供比较操作；文本按当前文化转换。手动新增日期条件默认“当天”，快捷日期与“当天”都按大于等于首日零点、小于结束日次日零点查询。其余日期比较按零点执行，SQLite 同时识别带或不带小数零的时间。代码调用 `AddPropertyInfo` 的日期仍默认精确等于 |
| 空值或非法值 | 无值行直接跳过，不表示 `IS NULL` 或空串查询；首个非法非空条件显示错误并抛 `FormatException`，没有静默变成零值 |

`CaptureConditions` 固定条件，`ApplyCapturedConditions` 用 `@queryValueN` 参数传值。应用排序和数量上限后，查询通过 `ToSqlString()` 生成日志。结果旁的 SQL 按钮展示上一次成功查询的语句，包含该次查询的数量上限。分享 SQL 或日志前检查其中的值。底层连接见[数据库基础](./ColorVision.Database.md)。

## 执行、数量限制与结果替换

每次从 `Db.Queryable<T>()` 重建查询，按实体 `Id` 排序。调用方通过 `CreateBaseQuery` 在用户条件、排序和数量限制前固定查询范围。原先未参与执行的 `Query` 属性已移除，结果集合属性由 `ViewResluts` 改为 `Results`。仅使用现有构造函数并显示窗口的调用方无需更改。

`GenericQueryBaseConfig` 默认 `Count = 100`、降序。窗口点击查询时要求数量在 `1..10000`；直接调用 `QueryDB` 没有这一 UI 范围校验，`Count <= 0` 会不加 `Take`。这是一次有上限的查询，不是带总条数的分页协议。

同步查询依次触发 `PreQuery`、构造条件和 SQL、执行 `ToList`、清空并填充调用方 `Results`、触发 `QueryCompleted`。默认按行转换，`BatchConverter` 可一次转换已排序、限额的全部行。计时截止到查询对象填充结果集合，包含业务转换。完成事件中刷新视图、随后按需读取明细的时间另计。

默认条件转换或数据库查询在清空集合之前失败，通常留下原集合；但 `PreQuery` 订阅者可以先修改状态。转换器、集合事件或完成事件异常可能发生在结果已经清空/部分替换之后。窗口只显示异常，不回滚结果或订阅者副作用，不能概括成“查询失败一定保留旧结果”。

检测结果历史页的批次搜索是调用方自己的异步路径。查询失败时它保留上一次成功加载的行，同时在 Copilot `measurement-results` 上下文中明确标记 `Last query: Failed`、`Stale (last query failed; loaded rows may predate it)`、本次请求筛选是否仍与已加载筛选一致，以及上次成功加载的 UTC 时间。这样保留的旧行不会被当成本次筛选结果；这些新鲜度字段也用于高级查询失败后的不可信列表，不改变通用 `GenericQueryWindow` 的部分替换边界。

`Query_Click` 默认先让界面显示查询状态，再在界面线程同步执行查询。关闭窗口会取消尚未开始的查询。

光谱与校准的高级查询通过 `GenericQuery<T,TResult>.BackgroundQueryClientFactory` 启用后台查询。点击查询时界面固定筛选值、排序、数量和转换器。后台使用工厂创建本次查询的客户端，读取并转换结果后释放客户端。光谱仪先查询列表字段，选中、滚动或导出时按需读取光谱。转换成功且查询仍有效时，界面替换集合并发出 `QueryCompleted`。调用方可通过 `CanApplyBackgroundResults` 在提交前复核设备与结果来源。读取期间关闭窗口会向异步数据库查询传递取消请求并阻止结果提交。若驱动不能立即取消，或已进入同步文件读取，后台等待本次操作返回后清理。

传给查询对象的 `Db` 由调用方释放，窗口只在执行期间订阅查询完成事件。

## 条件会话保存到哪里

`GenericQuerySessionStore` 只在当前进程按实体类型和读写模式保留最多 8 组成功查询，重复组合移至最前。相机与只读校准历史分开。相同实体和读写模式的不同连接仍共享记录，不能作为用户或租户隔离边界。记录包括筛选值、数量和排序，不含连接、SQL 或结果行，不写文件。

- 打开窗口时优先采用调用方已给出的条件，否则恢复上次成功查询。未执行、失败或取消的编辑不会覆盖它。相对日期在每次查询时重新计算。
- “清除条件”清空可编辑筛选并取消下次自动恢复，保留数量、排序、最近记录和已有结果。调用方固定范围始终有效。
- “最近查询”内的“清空查询记录”移除当前类型和读写模式的记录及自动恢复状态，保留当前编辑内容与列表。程序退出后会话消失。

## 清空条件不等于清空表

调用方可用 `IsReadOnly` 启用只读模式。校准设备的高级查询使用此模式，隐藏整表操作，并在泛型查询对象的方法和命令入口禁用清空及截断。

| 动作 | 数据影响与边界 |
| --- | --- |
| 清空条件 | 只重置上述条件状态；不重新查询、不删除记录 |
| 默认 `DeleteAll` | 无条件的 `Db.Deleteable<T>().ExecuteCommand()`；不使用当前条件或数量限制 |
| 默认 `TruncateTable` | 直接发出 `TRUNCATE TABLE {tableName}`；不带当前过滤；本层不做统一方言适配或表名转义 |

整表操作前应明确目标表、影响范围、业务停写与恢复方案。窗口的两个整表入口位于“更多 → 表维护”，各有 Yes/No 确认；公开方法与 `RelayCommand` 不内置该确认或统一权限检查。操作正常返回后窗口只显示成功，不核对影响行数、不自动重新查询或清空旧结果集合，也不提供备份、统一事务和恢复。不要将所有数据库的截断/自增重置/回滚行为视为相同。

Socket 查询在自己的维护锁内执行整表 `DELETE`，并保留消息 ID 的自增序列。该入口只显示删除菜单，旧的程序调用也沿用安全删除行为。锁、备份和压缩正文迁移的边界见 [SQLite 存储与维护](./sqlite-storage.md)。

## 实际调用方与验证

- `Engine/ColorVision.Engine/Messages/MessagesListManager.cs`：查询 `MsgRecord` 并替换 `MsgRecords`，在 finally 释放连接；这与 Socket 的库和集合不同。
- `UI/ColorVision.SocketProtocol/SocketMessageManager.cs`：定制查询、SQLite 整表操作及维护锁接入；列表与压缩正文按 ID 读取的责任分开。

核对字段搜索隔离、日期边界、Enter 选字段与提交、最近查询恢复以及深浅主题下的结果摘要、空结果和 SQL 展开。

在获授权环境核对真实 MySQL 连接、整表操作及失败后的状态。
