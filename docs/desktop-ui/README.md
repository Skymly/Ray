# Ray 桌面界面重构

- 左侧按状态或队列浏览任务；快速添加栏中的目标队列只决定新任务的去向。队列启停、等待任务、计划和完成动作留在队列页。
- 分类规则、设置、批量确认及下载工具改在同一工作区打开。分类仍使用现有持久化格式，设置统一校验并保存，状态栏剪贴板胶囊仍可立即切换。
- 标题栏沿用 Avalonia 12 的 `WindowDecorations.Full` 与客户端区域扩展。明暗主题统一使用低对比度描边、32 DIP 常规控件和 28 DIP 矢量图标按钮。

## Windows 实机截图

使用隔离数据和本地下载样本。前六张为 1080×740，下载工具为 840×520；均为 144 DPI 下的实际渲染。最小尺寸下，较长的设置与请求选项可滚动，保存按钮与快速添加栏仍可使用。

| 页面 | 截图 |
| --- | --- |
| 任务列表 · 空态 | [01-empty.png](01-empty.png) |
| 任务列表 · 有任务 | [02-tasks.png](02-tasks.png) |
| 快速添加 · 高级选项与请求参数 | [03-advanced.png](03-advanced.png) |
| 队列与定时计划 | [04-queue.png](04-queue.png) |
| 分类规则编辑器 | [05-categories.png](05-categories.png) |
| 设置与统一保存 | [06-settings.png](06-settings.png) |
| 下载工具 · 站点抓取 | [07-tools.png](07-tools.png) |

完整明暗主题及窗口尺寸矩阵可用 `python scripts/Verify-Desktop-Layout.py` 复现，输出位于 `artifacts/acceptance/`。`dotnet build`、`dotnet test` 与仓库内其他 `Verify-Desktop*.py` 覆盖构建、自动化交互和下载流程。
