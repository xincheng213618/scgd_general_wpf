# 用 FlowPoi 客户端接入 ColorVision

先读同目录的 [README.md](README.md) 和 [API.md](API.md)。客户端通过 TCP 调用主程序的 `FlowRunPoi`，返回本次流程及后处理完成后的 POI。先用[合成响应](Samples/flow-poi-response.json)开发解析、展示和导出，无需连接现场。

## 离线验证

完整 ZIP 解压后先进入 `Binaries`。如果只有运行包，就在 `FlowPoiClientDemo.exe` 所在目录执行。

```powershell
.\FlowPoiClientDemo.exe --parse .\Samples\flow-poi-response.json
```

只有源码或改过客户端时，在包含 `Demo` 的源码目录执行（完整 ZIP 中为 `Source`）。需支持 net48 的 .NET SDK、.NET Framework 4.8 Developer Pack 和可用的 NuGet 包源或缓存。

```powershell
dotnet build .\Demo\FlowPoiClientDemo.csproj -c Release -p:Platform=x64
.\Demo\bin\x64\Release\net48\FlowPoiClientDemo.exe --parse .\Samples\flow-poi-response.json
```

预期退出码为 `0`，输出含批次 `137`、执行编号 `example-execution-137`、中心点 `Y=20`、`x=0.3`、`y=0.4`。在代码中用 `FlowPoiResponse.Parse(json)` 复用相同校验。离线解析和现场联调分别报告。

## 集成到调用方

- 使用 Windows x64、.NET Framework 4.8。引用 `ColorVision.FlowPoi.Client.Net48.dll` 和配套的 `Newtonsoft.Json.dll`，或引用源码项目（C# 7.3、Newtonsoft.Json 13.0.4）。命名空间为 `ColorVision.FlowPoi.Client`，无需引入宿主程序集。分发时保留 [LICENSE.txt](LICENSE.txt) 和 Newtonsoft.Json 声明。
- 参照 API 的 C# 示例，使用 `await` 调用 `FlowPoiClient.RunByNameAsync` 或 `RunByIdAsync`。名称与 ID 二选一，ID 是非零的实际模板 ID，支持负数。自写协议时 `Params` 是 JSON 字符串，以 `EventName` 和 `MsgID` 匹配响应。
- 先检查 `response.IsSuccess`。失败时记录 `Code`、`Msg` 和可用批次信息，`Data` 可能为空。成功后遍历 `Data.Poi`，保留 `BatchId`、`ExecutionSerialNumber` 和点位所属算法。请求 `SerialNumber` 只用于关联。
- 三刺激值 `X/Y/Z` 和色度 `x/y` 大小写有别，后者分别映射为 `ChromaticityX`、`ChromaticityY`。缺失数据或解析异常不能当成零值。

## 联机执行

只有明确获准执行现场流程后才调用联机方法或使用 `--name`、`--id`。确认 ColorVision 的 Socket JSON 模式、实际地址和端口（默认 `6666`）、MySQL、目标流程及设备已就绪，流程须输出 `POI_XYZ`。一次调用可能触发采集、设备动作和数据库写入。

默认总超时 600 秒。处理超时、取消、网络及协议异常。取消等待或断开连接后主程序可能仍在运行，不要自动重发。先在主程序确认该次执行状态，再决定后续操作。
