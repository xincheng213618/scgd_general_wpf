---
knowledge_id: "delivery.testing"
knowledge_type: "reference"
status: "current"
summary: "从实际代码选择验证范围，区分离线检查、硬件联调与交付验收。"
aliases: ["怎么测试","验证命令","dotnet test","测试入口","PerformanceProbe","测试维护","测试瘦身"]
code_paths: ["package.json",".github/workflows/dotnet.yml"]
related: ["delivery.index","delivery.prerequisites","delivery.native-testing","governance.retrieval","copilot.configuration"]
---

# 测试与验证

从改动的实现和调用方定位测试。项目文件、脚本和 CI 定义实际构建配置、筛选和运行入口。 [构建前提](../00-getting-started/prerequisites.md)

## 按变更选择验证

UI 变更核对 Windows、WPF 和宿主配置。性能数据附带实际硬件、配置、输入和运行条件。设备、网络、安装及交付使用目标环境的独立证据。文档改动按维护规范检查。 [知识维护规范](../knowledge/maintenance.md#按变更选择验证)

具备上述构建环境后，在仓库根目录用 PowerShell 选跑对应的托管测试。以下命令会还原依赖、构建并运行所选项目的测试。只验证某一行为时，可加 `--filter "FullyQualifiedName~测试类名"`。

```powershell
dotnet test .\Test\ColorVision.Copilot.Tests\ColorVision.Copilot.Tests.csproj -p:Platform=x64
dotnet test .\Test\ColorVision.UI.Tests\ColorVision.UI.Tests.csproj -p:Platform=x64
```

WPF 测试项目继承仓库的 `net10.0-windows` 目标，由 NuGet 导入 xUnit 适配器。命令行默认使用 SDK 的 `dotnet` 启动测试宿主。修改测试项目后，可用 `dotnet test <项目路径> --list-tests` 核对发现的用例，避免只看退出码。

临时测试可用于复现、探索和迭代。长期回归测试用于保护现有覆盖遗漏的稳定共享行为、兼容性要求或故障与生命周期边界，并在任务报告中注明保留理由。优先复用所属行为测试或参数化真正不同的边界，验证可观察结果而非私有状态或调用次数。避免按每个界面、属性、语言、主题组合和任意次数重复覆盖。

测试失败或与改动冲突时，对照需求、真实调用方、外部契约或复现故障核实可观察结果；同一次决策产生的代码、测试和文档只算单一来源。重构遇到测试失败先按已核实的缺陷修复生产代码，仅实现细节变化时再把测试改到可观察契约。只有已确认的产品契约才适合作为时间、像素、迭代次数或调度容差；业务行为调整后，失效的旧断言、临时阈值或 Dispatcher 时序测试应更新、删除或改成确定性检查，不得为迁就测试在生产代码中增加专用分支、状态、注入点或协议字段。

## native 和后端

原生调试核对工具集、架构和实际加载的 DLL。后端验证核对依赖、配置、数据库与外部服务隔离。 [原生调试](./engine-development/native-testing.md) · [后端验证边界](./backend/README.md#测试与边界)

## 验证记录

随任务记录命令、环境、结果、受阻原因和待验收范围。
