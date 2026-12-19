# ColorVision.UI.Tests

`ColorVision.UI.Tests` 是普通 UI 与主程序基础设施的 .NET/xUnit 测试项目。项目在 Windows 上使用 .NET 10 和 WPF，覆盖计算结果、配置持久化、设备消息归属、权限边界和失败回滚等行为。Copilot 的独立测试入口见下文。

测试需在 Windows 上运行，仓库默认使用 x64；项目仍引用宿主与共享模块，首次构建前提见[环境与 native 依赖](../../docs/00-getting-started/prerequisites.md)。请从仓库根目录执行以下 PowerShell 命令。

## 运行测试

```powershell
dotnet test .\Test\ColorVision.UI.Tests\ColorVision.UI.Tests.csproj -p:Platform=x64
```

此命令会运行整个项目。测试在本地执行，筛选方法见[测试与验证](../../docs/02-developer-guide/testing.md)。实际设备、现场交互和性能目标需单独验证。

Copilot 回归：

```powershell
dotnet test .\Test\ColorVision.Copilot.Tests\ColorVision.Copilot.Tests.csproj -p:Platform=x64
```

只验证当前通用排序回归时运行：

```powershell
dotnet test .\Test\ColorVision.UI.Tests\ColorVision.UI.Tests.csproj -p:Platform=x64 --filter "FullyQualifiedName~UniversalSortTests"
```

## 当前排序覆盖

[UniversalSortTests.cs](./UniversalSortTests.cs) 验证排序后对象引用的对应关系和重复引用的稳定性。仓库级测试选择与其他验证链见 [测试与验证](../../docs/02-developer-guide/testing.md)。

## 维护边界

- 优先保留输入输出、用户操作、失败状态、兼容数据和并发/生命周期边界；不要读取产品源码或 XAML 后断言具体写法、控件树形状和装饰像素。
- 允许临时新增测试来复现问题、探索行为和迭代业务。确需长期保留的回归必须说明持续保护的契约与现有覆盖缺口。
- 业务变化使临时阈值失效时，重写为确定性行为或删除重复覆盖；不要单纯放宽时间、像素和循环次数来保住通过状态。
