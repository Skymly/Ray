# Ray 下一阶段开发记录

| 子项 | 状态 | 验证 |
| --- | --- | --- |
| 1.1 HLS 有界下载和分片续传 | 通过 | HTTP / Playlist 共 31 项通过。192 片、4 连接，第 5 片阻塞时最多 4 片在途或待写；相同源重启只请求剩余 188 片，变更源重取 192 片，输出逐字节一致。 |
| 1.2 全局与 BT 限速 | 通过 | EngineTests 21 项通过。4 / 8 路并发各传输合计 100,000 字节，上限 100,000 B/s，用时落在 0.97–1.30 秒验收区间。验证等待取消、调速及真实 ClientEngine 上限 50,000 → 120,000 → 0。 |
| 1.3 并发写入和进度持久化 | 通过 | Engine / HTTP / FTP 共 55 项通过。256 块共 2 MiB 并发乱序扩容后逐字节一致。1,472 次字节更新产生至少 21 次 UI 通知，暂停前 SQLite 字节进度更新 1–2 次，重启恢复 Paused 和 1,472 字节。 |
| 2.1 更新任务来源 | 通过 | HTTP、FTP、队列界面共 36 项通过。同一源复用 64,000 字节，不同 ETag 重下；两种场景均核对内容、任务 ID、路径和 Windows 签名地址密文存储。 |
| 2.2 任务详情与校验 | 通过 | 引擎、HTTP、Headless 共 52 项通过。界面实际展开 / 收起地图、读取文件摘要并比对匹配与不匹配输入；重新调用本地扫描器覆盖 clean / threat / error。 |
| 2.3 队列管理和完成动作 | 通过 | Engine / Headless 共 26 项通过。事务迁移后重启核对顺序，多任务完成仅触发一次动作，界面取消了 10 秒退出倒计时。 |
| 3.1 托盘和单实例 | 通过 | 3 项 Headless / 互斥测试通过。真实桌面通过隐藏、二次启动唤醒、取消驻留后关窗退出。验收目录 `artifacts/acceptance/49f189cc083f43a882ab5dc7ca607a3d`。 |
| 3.2 主题 | 通过 | 3 项 Headless / 桌面逻辑测试通过。对已打开工具窗口核对 ActualThemeVariant 和浅色背景，切换跟随系统与深色并验证持久化。 |
| 3.3 过滤排序和速度趋势 | 通过 | Engine / Headless 共 27 项通过。144 DPI 实机核对 840×520 主窗和工具窗，首块写入后阻塞的 20 MiB 任务显示 20%、两路连接和三色地图。截图见 `artifacts/acceptance/741a473d4541461093a709ed55acd232`。 |
| 4 全量回归、桌面验收、发布构建 | 通过 | .NET 98 项与浏览器 9 项全部通过，0 跳过。两个原有桌面脚本、补充实机验收和 win-x64 自包含发布均通过。 |

## 发布级验收证据

构建、测试和测量日志位于 [本地验收目录](../artifacts/goal-v2/2026-12-03/)。桌面脚本各自创建独立的数据目录和下载夹。

| 验证项 | 结果与证据 |
| --- | --- |
| 桌面应用构建 | 0 警告、0 错误。[构建日志](../artifacts/goal-v2/2026-12-03/build.txt) |
| .NET 全量测试 | 98 项通过，0 失败、0 跳过。[TRX 明细](../artifacts/goal-v2/2026-12-03/ray.trx) · [测试日志](../artifacts/goal-v2/2026-12-03/test.txt) |
| 差异格式 | 工作区和从阶段基线 `7b23a46` 起的全部改动均通过 `git diff --check`。 |
| 浏览器扩展 | 9 项通过，0 跳过。[Node 测试日志](../artifacts/goal-v2/2026-12-03/browser.txt) |
| Windows 原有验收 | 主流程 7 张截图，覆盖 HTTP、FTP 恢复、分类与抓取。扩展流程 8 张截图，覆盖配额、剪贴板、ZIP 和三种扫描结果。[主流程](../artifacts/acceptance/5b431bb16f3f40679c7e29d0057e5bb1/) · [扩展流程](../artifacts/acceptance/extras-00b25ce0831946b1ac34f648cc66be7e/) |
| Windows x64 Release | 自包含单文件程序 107,020,347 字节，SHA-256 为 `4D723D86FAD319261711F74BE50F35C87A50DC7355CD58F7DC8A4E5BF5AFEF4C`。[程序](../artifacts/goal-v2/2026-12-03/win-x64/Ray.App.exe) · [发布日志](../artifacts/goal-v2/2026-12-03/publish.txt) |
| 发布产物实机验收 | 用上述 EXE 测试托盘隐藏、二次启动唤醒、浅色模式、任务详情与地图、主窗口和工具窗口的 840×520 布局。物理显示缩放为 144 DPI（150%）。[运行日志](../artifacts/goal-v2/2026-12-03/release-desktop.txt) · [浅色地图](../artifacts/acceptance/13ee619023c04d21a3b3b27e2b9d8961/light-chunk-map.png) · [最小主窗口](../artifacts/acceptance/13ee619023c04d21a3b3b27e2b9d8961/minimum-main.png) · [最小工具窗口](../artifacts/acceptance/13ee619023c04d21a3b3b27e2b9d8961/minimum-tools.png) |

### 性能测量

字节预约测试使用 128,000 B/s 上限，每组累计请求 256,000 字节，每个连接连续读取 16 次。4 路并发耗时 2.020 秒，合计 126,739 B/s，偏差 −0.99%。8 路并发耗时 2.016 秒，合计 126,968 B/s，偏差 −0.81%。BT 热更新在真实 MonoTorrent 引擎上核对配置值。[测量日志](../artifacts/goal-v2/2026-12-03/rate.txt) · [可重复运行的 F# 脚本](../artifacts/goal-v2/2026-12-03/measure-rate.fsx)

SQLite 测量通过实际数据库触发器计数，范围为任务表的已下载字节变更；HLS 检查点、HTTP 分块和已启用的流量配额单独持久化。HLS 有界性通过阻塞早期分片并统计请求数验证，驻留字节数取决于窗口内分片的大小。

Phase 4 额外覆盖 FTP 换路径后继续 REST、HTTP 新请求参数实际发出，以及 HLS 播放列表换路径后按解析出的资源地址比对指纹并恢复。
