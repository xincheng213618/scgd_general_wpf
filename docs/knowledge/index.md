---
generated_knowledge_index: true
search: false
editLink: false
prev: false
next: false
---

# 项目知识地图

> 由 Markdown 元数据生成。不要手工编辑；在仓库根目录运行 `node docs/.vitepress/scripts/knowledge.mjs generate`。

`docs/` 是 `AGENTS.md` 的按需知识扩展。用地图或检索定位专题，再读相关章节和源码。

归属不清时运行 `node docs/.vitepress/scripts/knowledge.mjs search "问题或代码符号" --limit 5`。已知文件时用 `node docs/.vitepress/scripts/knowledge.mjs impact "仓库相对文件路径"` 反查。

共 209 个主题；默认 CLI 搜索只返回 current，使用 `--all` 明确包含规划与历史。

## 按源码根与模块定位

分组由主题的 `code_paths` 和真实目录派生；同一主题可关联多个模块，各组数量不能相加。关联不等于完整调用图；仅引用源码根的概览不会扩散到每个子模块。

| 源码根 | 目录分组 | 关联主题 |
| --- | ---: | ---: |
| [ColorVision](./code/source-ColorVision.md) | 16 | 55 |
| [UI](./code/source-UI.md) | 14 | 122 |
| [Engine](./code/source-Engine.md) | 6 | 100 |
| [Native](./code/source-Native.md) | 5 | 16 |
| [Plugins](./code/source-Plugins.md) | 6 | 16 |
| [Projects](./code/source-Projects.md) | 5 | 17 |
| [Web](./code/source-Web.md) | 3 | 20 |
| [Scripts](./code/source-Scripts.md) | 2 | 19 |
| [AndroidWebViewApp](./code/source-AndroidWebViewApp.md) | 2 | 1 |
| [Drivers](./code/source-Drivers.md) | 1 | 1 |
| [LICENSES](./code/source-LICENSES.md) | 1 | 1 |
| [packages](./code/source-packages.md) | 1 | 1 |
| [SDK](./code/source-SDK.md) | 3 | 2 |
| [src](./code/source-src.md) | 3 | 7 |
| [仓库与知识基础设施](./code/repository.md) | 4 | 21 |

## 按能力领域补充检索

跨源码模块的问题仍可从能力领域进入；这不是另一套按读者身份编排的手册。

- [AI 共治与知识维护](./domains/governance.md) — 4 个主题；工作边界、知识维护、文档与源码冲突、检索验收。
- [平台与架构](./domains/platform.md) — 13 个主题；宿主架构、模块责任、扩展分流与权限边界。
- [UI 与图像交互](./domains/ui.md) — 38 个主题；属性编辑器、窗口组件、图像交互和绘制扩展。
- [设备、服务与结果](./domains/engine.md) — 21 个主题；设备服务、MQTT、模板宿主和结果展示。
- [流程编排与执行](./domains/flow.md) — 11 个主题；流程编辑、节点运行、参数传递与完成语义。
- [算法与模板](./domains/algorithms.md) — 40 个主题；算法平台、传统模板、计算适配和规划中的能力。
- [Copilot](./domains/copilot.md) — 11 个主题；Agent会话、工具契约、上下文、恢复和MCP边界。
- [客户项目](./domains/projects.md) — 11 个主题；客户包、业务流程、协议对接与结果留存。
- [插件与扩展](./domains/plugins.md) — 12 个主题；插件发现、生命周期、已有插件和集成边界。
- [构建与交付](./domains/delivery.md) — 30 个主题；构建环境、交付契约、发布脚本和更新。
- [运行与现场排查](./domains/operations.md) — 18 个主题；安装使用、设备配置、现场故障、日志和数据管理。
