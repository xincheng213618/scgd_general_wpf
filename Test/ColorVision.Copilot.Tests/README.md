# ColorVision.Copilot.Tests

本项目使用 xUnit，验证 Copilot 的会话和配置持久化、工具输入输出、权限审批与数据隔离。

测试在 Windows x64 上运行。首次构建前请检查[环境与 native 依赖](../../docs/00-getting-started/prerequisites.md)。在仓库根目录执行以下命令。

```powershell
dotnet test .\Test\ColorVision.Copilot.Tests\ColorVision.Copilot.Tests.csproj -p:Platform=x64
```

普通 WPF 和 UI 基础设施测试归入 `ColorVision.UI.Tests`。

跨项目验证选择见[测试与验证](../../docs/02-developer-guide/testing.md)，配置和指令来源见[Copilot 配置契约](../../docs/02-developer-guide/core-concepts/copilot-configuration.md)。

## 测试维护边界

- 每个核心场景最多保留一条确定性路径。用实际持久化结果、工具返回值、写入结果或拒绝执行的行为判断是否符合契约。
- 直接使用正常构造入口和临时数据。不要伪造未初始化单例、反射读写私有状态，或在公共夹具中封装这些操作。
- 退役低价值测试时不要补建替代文件、轮询逻辑或复杂桩。不要为测试添加生产开关或恢复已淘汰的行为。
- 避免逐字段核对内部日志、提示词文案和状态机排列。模型、供应商、工具与审批配置由 ColorVision 管理。
