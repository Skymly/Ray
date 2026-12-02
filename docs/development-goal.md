# Ray 开发 Goal：下载完整性与功能扩展

目标：在现有 F# / Avalonia、下载管理器、队列、SQLite 和浏览器桥接上完成用户指定的两个阶段，交付可运行代码、使用说明与可重复验收记录。

## 起点与工作约束

- 2026-12-02：本地 `master`，HEAD `dabc4f5`，领先 `origin/master` 一个提交。
- 已有未跟踪文件 `docs/IDM-feature-gap.md` 属于用户工作，保留原状。
- 未发现仓库或父级的 `AGENTS.md`、`CLAUDE.md`、`CONTEXT.md` 或 ADR；沿用现有 F# 编译顺序、xUnit、Avalonia Headless 和 Node 测试。
- 不使用真实用户下载数据；本地服务和临时工作区用于测试，桌面验收设置独立 `RAY_DATA_DIRECTORY`。
- 每项完成实现、持久化、用户入口和验收后再推进下一项。第一阶段通过后直接进入第二阶段。
- 当前会话没有原生 `/goal` 操作工具；此文档与会话任务列表作为持久化 Goal 及执行状态，不能视为已启用原生 Goal。

## 测试边界

沿用户指定的真实入口验证：桌面控件／浏览器桥接 → DownloadManager → 协议会话 → 本地 HTTP/FTP 服务与文件。重启后通过新的管理器实例恢复；通过公开任务快照和最终文件断言结果。重点回归使用现有 `HttpTests.fs`、`EngineTests.fs`、`QueueUiTests.fs` 等测试文件。

## 顺序与完成标准

- [x] 1. HTTP 一致性：先复现 A/B 各 64,000 字节混合；持久化源版本、If-Range、严格响应校验、丢失/截短文件恢复、预期 SHA-256 与可见错误。
- [x] 2. 动态重分段：空闲连接领取慢连接未写入范围；并发、暂停、重启安全，内容与计数一致。
- [x] 3. 分类：可编辑扩展名规则与目录，桌面/批量/浏览器共用，独立于队列。
- [x] 4. 保存选项：逐项文件名和目录、仅本次与默认、显式选择 > 分类 > 全局，恢复及周期任务保留选择。
- [x] 5. 抓取：同站、深度/数量/类型限制、相对链接、去重、取消、选择加入队列、离线页面资源。
- [x] 6. FTP：识别、匿名/凭据、敏感信息保护、进度/暂停/安全恢复、本地服务验收。
- [x] 7. 自动剪贴板：可开关 Windows 监听、多行链接、重复通知和自身复制抑制。
- [x] 8. 配额：周期/字节配置、持久化用量、到额暂停、仅恢复配额暂停任务，独立限速。
- [x] 9. ZIP：HTTP Range 目录读取、本地预览、损坏与不支持结果。
- [x] 10. 杀毒：本地扫描器配置、安全参数传递、通过/威胁/执行失败，模拟扫描器验收。
- [x] 最终：旧 SQLite 迁移、重启、浏览器/HLS/BT/Magnet/计划队列自动化回归；`dotnet test`、`node --test browser/tests/*.test.mjs`、Windows Release 构建和新增入口实际桌面验收。

## 执行记录

- 已核对工作树、SDK（.NET 11.0.100，可目标 net8.0）、Node（v24.18.0）和现有测试结构。
- 开始第 1 项：在现有 HTTP 集成测试中添加跨版本暂停/恢复回归。
- 第 1 项先红：原实现完成文件出现 `first=65, second=66`。修复后 HTTP 集成测试 17/17 通过，包含原有浏览器请求头和 HLS 回归。
- 第 1 项桌面实测：`python scripts/Verify-Desktop.py` 通过；真实 Avalonia 窗口填写 SHA-256，验证失败原因和成功完成，并核对文件内容。证据在 `artifacts/acceptance/20c54d5cef844b0ba91ae55d921b07de/`。
- 开始第 2 项：慢速 Range 服务下的空闲连接拆分回归。
- 第 2 项先红后绿：慢速服务确认收到新的子区间请求，拆分暂停/重启后文件和计数一致。真实桌面 8 MiB 固定文件拆分下载通过，证据在 `artifacts/acceptance/32d9f0b2915b4f1d85c850b8d9475602/`。
- 第 3 项：分类/保存优先级与重启测试、真实浏览器 IPC 分类测试和队列 UI 回归通过；桌面编辑规则并下载 PDF 到分类目录通过，证据在 `artifacts/acceptance/291982706484409ca92131f89a7da089/`。
- 第 4 项进行中：逐任务文件名/目录、显式默认操作、批量逐项确认及服务端文件名后的统一路径分配。
- 第 4 项：批量真实控件回归、服务端文件名分类/并发重名/重启路径和周期重下测试通过；桌面实测本次目录与默认设置分别生效，证据在 `artifacts/acceptance/0046cbf8eaac432d8a79082b58b8b234/`。
- 第 5 项进行中：站点发现与离线资源重写，新增“下载工具”窗口。
- 第 5 项：本地小站与取消测试通过；实际桌面预览 3 项、勾选唯一 PDF 加入队列、用本地浏览器打开离线页。证据在 `artifacts/acceptance/fa0559765c6341848b145f7234580147/`。
- 第 6 项：6 项 FTP 回归通过。真实 pyftpdlib 服务发现并修复 SIZE 在 ASCII 模式不可用的问题；现在显式 TYPE I、SIZE/MDTM、REST，重启后只传剩余 7 MiB，最终 8 MiB 内容一致。证据在 `artifacts/acceptance/9db8d869ac524678848c5fd74fc31e29/`。
- 第一阶段回归门禁通过：`dotnet test --no-restore` 76/76；`node --test browser/tests/*.test.mjs` 9/9。继续第二阶段。
- 第 7 项：原生 AddClipboardFormatListener + Avalonia WndProc hook，默认关闭；单行、多行、重复通知、自身复制抑制和关闭后不触发均经真实 Windows 剪贴板验收。证据在 `artifacts/acceptance/extras-80e7a4469a6a4c13ab15d07dc757a109/`。
- 第 8 项进行中：持久化周期用量与 quota_holds 独立暂停原因；HTTP 暂停时提交已写入的区间，避免小配额反复丢弃同一缓冲区；手动暂停与新周期选择性恢复已有回归测试。
- 第 8 项：配额/HTTP/FTP 相关测试 30/30；真实桌面设置配额、暂停原因、重启保留用量、新周期恢复、手动暂停保持均通过。证据在 `artifacts/acceptance/extras-e9457b5adc754541b31c5546f2766647/`。
- 第 9 项：远程只读目录范围（约 66 KiB）/本地/长注释目录分离/损坏/不支持 Range 回归通过；真实 ZIP 三种入口结果通过，证据在 `artifacts/acceptance/extras-6a3ff09eddde49bebd9769075156d609/`。当前明确不支持 ZIP64 和分卷预览。
- 第 10 项：FileScanner 使用 ProcessStartInfo.ArgumentList；“下载工具 → 下载后扫描”配置，任务扫描结果持久化，三态模拟脚本 `scripts/mock-scanner.ps1`；EngineTests 三态/字面量路径/重启回归及实际桌面三态操作通过。
- 最终持久化检查：新任务、队列成员、请求凭据、预期哈希、分类与保存选择在同一事务提交；旧 SQLite 测试直接创建旧表结构再升级，保留旧历史与分块。FTP 路径按大小写区分，未支持的任务代理明确拒绝。
- 最终 `dotnet test`：84/84，0 跳过；`node --test browser/tests/*.test.mjs`：9/9；`git diff --check` 通过。
- Windows x64 自包含 Release 发布通过：`artifacts/Ray.Goal/Ray.App.exe` 和 `artifacts/Ray.Browser.Host.Goal/Ray.Browser.Host.exe`。
- 发布版第一阶段桌面验收全部通过：`artifacts/acceptance/9bc568d7b30848bc93278c1d3c6bfc9d/`。
- 发布版第二阶段桌面验收全部通过：`artifacts/acceptance/extras-7f1ee0495619483486d1109953b7c31e/`；关闭重启后再次确认三态结果可见，截图 `scanner-results-restart.png`。
- 已交付使用说明、十项覆盖与限制、源码/测试路径及复现命令：[download-features.md](download-features.md)。Chrome/Edge 实际扩展重装和公开 BT 群集未重新人工操作；回归覆盖由现有自动化测试提供。
