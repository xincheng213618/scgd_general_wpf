---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# 运行与现场排查

> 自动生成的领域目录。修改主题 Markdown 元数据后运行 `node docs/.vitepress/scripts/knowledge.mjs generate`；不要手工编辑。

安装使用、设备配置、现场故障、日志和数据管理。 返回[知识总入口](../index.md)。

只读与当前问题相关的主题，再核对源码和测试。`规划`、`历史`不代表当前能力。

- [数据所有者与存储定位](../../01-user-guide/data-management/README.md) — `operations.data`
  按设置JSON、Engine MySQL、模块SQLite和结果文件定位数据所有者；有记录、有图片、已导出和已备份不是同一状态。

- [校准服务、本地文件校正与结果持久化](../../01-user-guide/devices/calibration.md) — `operations.calibration`
  校准服务绑定物理相机并执行本地文件或MQTT校正；模板按Native执行链选用存在的校正文件，输出、显示、落库与缓存删除是不同完成边界。

- [相机服务、采集与结果视图](../../01-user-guide/devices/camera.md) — `operations.camera`
  本地与服务相机控制、电机连接与位置回读、绝对位置收藏、曝光与对焦、预览和采集结果。说明会话占用、超时及帧寿命。

- [相机参数来源、同步与保存](../../01-user-guide/devices/camera-configuration.md) — `operations.camera-configuration`
  相机参数的编辑入口、同步覆盖与保存；CameraID统一以物理配置为准，搜索保存身份并同步逻辑镜像，路径移动失败或被拒绝不等于取消路径变更。

- [设备资源配置、保存与重启](../../01-user-guide/devices/configuration.md) — `operations.device-configuration`
  终端与设备配置引用、创建、保存、重启和删除清理；保存不保证远端已应用配置，未保存的活对象改动可影响运行，删除不保证显示项和通信对象一并释放。

- [旧 FileServer 资源与文件保存配置](../../01-user-guide/devices/file-server.md) — `operations.file-server`
  旧 FileServer 资源的类型值、装配过滤和 RC 协议兼容，以及相机、算法等设备当前文件保存配置的职责。

- [旧 Flow 与第三方算法资源兼容](../../01-user-guide/devices/flow-device.md) — `operations.flow-device`
  旧 Flow 与第三方算法资源的协议值、装配过滤和流程节点读取兼容；资源记录与远端服务状态分别核对。

- [对焦评价分析](../../01-user-guide/devices/focus-analysis.md) — `operations.focus-analysis`
  核对电机配置行程和扫描上下限，用同一批扫焦帧比较四种评价方法，判断峰位和推荐依据并复核生产参数。

- [跨模块运行问题定位](../../01-user-guide/README.md) — `operations.index`
  从启动、配置、日志、设备、流程和结果现象定位代码责任，区分已完成阶段与待验证阶段，避免用重启或改数据代替诊断。

- [日志来源、历史读取与筛选](../../01-user-guide/interface/log-viewer.md) — `operations.logs`
  区分log4net输出、历史文件读取与UI筛选，说明刷新、截断和原生日志采集边界；没有显示不等于动作未发生。

- [主窗口与入口装配](../../01-user-guide/interface/main-window.md) — `operations.main-window`
  主窗口菜单、搜索、状态栏与工作区装配；Windows 11 使用紧凑主窗口，Windows 10 保持原生窗口。

- [电机命令与位置读回](../../01-user-guide/devices/motor.md) — `operations.motor`
  电机设备配置、MQTT运动命令与位置读回契约；移动回包不会刷新位置，客户端参数不能代替现场限位与急停。

- [物理相机发现、许可证与资源管理](../../01-user-guide/devices/camera-management.md) — `operations.physical-camera`
  物理相机的扫描、创建、许可证及校正 ZIP 导入导出。首次创建唯一物理相机时，程序补齐空设备绑定并静默重启本机注册中心。

- [SMU 参数、结果与输出关闭](../../01-user-guide/devices/smu.md) — `operations.smu`
  SMU本地窗口、直流电阻/功率、扫描/脉冲、触发与关闭状态，以及服务兼容、结果单位和Flow输出释放边界。

- [终端进程、会话与脚本运行](../../01-user-guide/interface/terminal.md) — `operations.terminal`
  定义内嵌ConPTY会话、编辑器Python运行与外部CMD入口，区分命令提交、脚本结束、shell退出和强制释放。

- [现场操作验收清单](../../01-user-guide/field-operation-acceptance.md) — `operations.acceptance`
  按交付范围验收启动、设备、流程、数据和外部协议；明确通过、失败、未测和不适用，记录同一轮证据及回退材料与演练状态。

- [设置、流程与结果的导入导出边界](../../01-user-guide/data-management/export-import.md) — `operations.exports`
  按软件设置备份、流程、图像和项目结果定位导入导出入口，说明备份恢复范围、文件验收与迁移边界。

- [主程序启动与最小图像验证](../../00-getting-started/first-steps.md) — `operations.first-run`
  主程序启动的配置、实例和服务副作用，远程白屏的软件渲染兼容入口，以及隔离测试环境中的最小本地图像验证。
