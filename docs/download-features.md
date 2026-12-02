# 下载功能与本地验收

本次开发基于 `master` 的 `dabc4f5`，保留原有未提交的 `docs/IDM-feature-gap.md`。代码复用 `DownloadManager`、SQLite、队列与浏览器桥接。开发记录见 [development-goal.md](development-goal.md)。

## 使用入口

| # | 功能 | 入口与用法 |
|---|---|---|
| 1 | 一致性续传与 SHA-256 | 正常添加 HTTP 链接；在「请求参数」填写可选的 64 位十六进制预期 SHA-256。源版本改变时自动重下，校验不符显示失败原因。 |
| 2 | 动态重分段 | 自动生效；「设置 → 每任务连接」设为大于 1，空闲连接接手未写入的区间。 |
| 3 | 文件分类 | 「分类规则」编辑分类名称、扩展名和目录；添加区的类别与队列分别选择，浏览器建议文件名也使用规则。 |
| 4 | 保存选项 | 添加区填写文件名和目录；默认仅本次使用，「设为默认」才修改默认目录。多链接点击添加后逐项调整。目录优先级：本次指定、分类目录、全局默认。 |
| 5 | 站点抓取 | 「下载工具 → 站点抓取」填写起始页、深度、数量和扩展名，默认同站。可取消、勾选结果「仅添加」到队列；填写离线目录后可「打开离线页面」。 |
| 6 | FTP | 添加 `ftp://host/file`；匿名登录可留空凭据，也可在「请求参数」填写站点/FTP 用户名与密码。URL 中的凭据会抽离到受保护的请求配置。 |
| 7 | 自动剪贴板 | 「设置 → 自动监测 Windows 剪贴板下载链接」，默认关闭。检测后填入待确认表单，已有表单内容时只提示。重复通知和「复制链接」不会反复触发。 |
| 8 | 流量配额 | 「设置」填写周期配额（MiB）与周期（分钟，可填小数），点击「保存配额」；配额留空关闭。显示本周期用量与重置时间，KB/s 限速独立配置。 |
| 9 | ZIP 预览 | 「下载工具 → ZIP 预览」，输入 HTTP(S) 地址或本地 ZIP 完整路径。显示文件路径、原始大小；不解压文件。 |
| 10 | 下载后扫描 | 「下载工具 → 下载后扫描」，启用并填写本地可执行文件、参数、威胁退出码和超时。每行一个参数，`{file}` 替换为完整文件路径，不需要再加引号；没有占位符时会附加路径参数。 |

扫描器退出码 `0` 表示通过，配置的威胁退出码表示发现威胁，其余退出码、启动失败和超时均为执行失败。威胁和执行失败会使任务显示失败原因；威胁任务不提供直接打开文件按钮。文件不会自动删除或隔离。配置和任务结果均持久化。

模拟扫描器可选 `C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`，参数逐行填写：

```text
-NoProfile
-NonInteractive
-File
C:\Code\Skymly\Ray\scripts\mock-scanner.ps1
{file}
clean
```

将末行改为 `threat` 或 `error`，分别返回退出码 1 或 5；威胁退出码配置为 `1`。实际扫描器的参数和退出码应按其文档配置。

## 任务详情、队列与桌面设置

- **换链续传**。暂停或失败的任务在「详情 → 更换链接」输入新地址。勾选替换请求参数可更新 Cookie、Referer、授权、UA 或代理。同一站点默认沿用旧参数；跨站点默认清空。HTTP 使用源校验值和长度判断能否复用分块，FTP 使用 SIZE、MDTM 和 REST。任务 ID 和保存路径沿用原值。
- **HLS**。仅持有一个连接窗口的分片，按播放顺序写入并刷新到磁盘。SQLite 保存播放列表与资源指纹、已写入的连续片数和文件长度。恢复时截去检查点后的尾部，指纹变更时重下。传输期间的总量为分片平均长度估计值，完成时为实际输出长度。
- **文件工具**。详情里的 HTTP 地图按文件偏移从左到右显示绿色已完成、蓝色传输中和灰色待下载，大任务合并为最多 48 组。点击「计算 SHA-256」后可粘贴预期值即时比对。先在下载工具中启用扫描器，即可对已有文件选择「重新扫描」。
- **队列管理**。选择自定义队列，在名称栏输入新名称后点击「重命名」。「删除队列」按原队列顺序将成员追加到默认队列。单个任务从详情中的「移至队列」切换。
- **队列完成后**。在队列面板选择动作并点击「保存动作」。一批任务全部完成后可播放系统提示音、打开最后完成项所在目录、运行程序或退出 Ray。命令填写程序路径，每行一个参数，`{file}` 替换为最后完成的完整路径。退出前显示 10 秒可取消倒计时；暂停、排队或失败的成员会阻止提前触发。
- **桌面**。默认深色，主窗口和下载工具同步切换浅色或跟随系统。默认关窗退出，开启「关闭窗口时最小化到托盘」后可在托盘菜单中显示、暂停、继续或退出。同一 Windows 用户与数据目录共用一个桌面实例。
- **列表和性能**。队列顺序、添加时间、名称、进度、速度和大小可用于排序，状态、搜索和协议或分类可以组合筛选。状态栏显示最近 30 秒的总下载速度。HTTP、FTP 和 HLS 连接共用字节预约限速器，MonoTorrent 的引擎级下载上限随设置同步更新。纯字节进度更新以 1.8 秒节流写入 SQLite，状态和关键元数据变更立即保存。

## 验收结果

自动化测试和真实桌面验证分别记录，桌面验证使用 Windows UI Automation 操作实际 Avalonia 进程、真实 Windows 剪贴板、本地 HTTP/FTP 服务和独立数据目录。

| # | 自动化覆盖 | 真实桌面覆盖 | 主要源码 / 测试 |
|---|---|---|---|
| 1 | 先复现 A/B 同长度混合文件，再验证 ETag、Last-Modified、200/206/416、错误区间、缺文件/截短、旧标识、校验失败 | 输入错误和正确 SHA-256，任务结果与文件内容核对 | `Ray.Http/HttpProbe.fs`、`HttpDownloader.fs`、`Ray.Engine/Store.fs`；`HttpTests.fs` |
| 2 | 慢 Range 服务确认接手请求、内容与进度，拆分后暂停和进程重启 | 桌面添加慢任务，记录拆分请求并核对最终文件 | `Ray.Http/HttpDownloader.fs`；`HttpTests.fs` |
| 3 | 分类与队列独立、目录优先级、浏览器建议文件名、重启保存 | 编辑 PDF 分类规则并下载至分类目录 | `Ray.Core/Classification.fs`、`Ray.App/BrowserInbox.fs`；`EngineTests.fs`、`BrowserBridgeTests.fs` |
| 4 | 显式文件名/目录、碰撞分配、重启与周期重下 | 单任务与批量逐项改名、选目录、设默认 | `Ray.App/Main.fs`、`Ray.Engine/DownloadManager.fs`；`EngineTests.fs`、`HttpTests.fs`、`QueueUiTests.fs` |
| 5 | 环路、相对链接/资源、跨站、重复文件、过滤、深度/数量和取消 | 预览 3 项、唯一 PDF 入队、离线资源保存、本地浏览器打开 | `Ray.Http/SiteCrawler.fs`、`Ray.App/DownloadTools.fs`；`HttpTests.fs` |
| 6 | 匿名与认证、认证错误、REST、拒绝 REST、源变化和文件丢失 | pyftpdlib 服务：暂停 1 MiB 后重启，仅传剩余 7 MiB，最终 8 MiB 内容一致 | `Ray.Ftp/FtpDownloader.fs`；`FtpTests.fs` |
| 7 | 归一化链接、重复通知、自身复制抑制 | 原生单行/多行通知、重复复制、自身复制、关闭开关 | `Ray.App/ClipboardWatcher.fs`、`Main.fs`；`QueueUiTests.fs` |
| 8 | 用量与暂停原因跨重启保存，时钟推进后只恢复配额任务，手动暂停覆盖配额原因 | 设置配额、到额提示、关闭重启、新周期自动恢复，手动暂停保持 | `Ray.Engine/TrafficQuota.fs`、`BandwidthLimiter.fs`、`DownloadManager.fs`；`EngineTests.fs` |
| 9 | 长注释使中央目录需单独 Range 读取；远程/本地相同、损坏和无 Range 结果明确 | 远程仅传约 66 KiB、本地预览、损坏提示 | `Ray.Http/ZipPreview.fs`、`Ray.App/DownloadTools.fs`；`HttpTests.fs` |
| 10 | 真实模拟进程三态、含空格/`&`/中文/方括号路径作为单参数传递，配置和结果重启保存 | 桌面配置扫描器，观察通过、威胁和执行失败 | `Ray.Engine/FileScanner.fs`、`DownloadManager.fs`；`EngineTests.fs`、`scripts/mock-scanner.ps1` |

上述源码路径相对 `src/`，F# 测试文件位于 `tests/Ray.Tests/`。两套桌面脚本位于 `scripts/Verify-Desktop.py` 和 `scripts/Verify-Desktop-Extras.py`。

已有功能回归覆盖：旧 SQLite 表结构迁移、旧任务历史和分块保留、浏览器命名管道认证与受保护凭据、跨源请求头隔离、HLS 清晰度选择和 AES 密钥作用域、Magnet 元数据取消/解析、tracker 列表，以及队列次序、启停、周期重下和错过计划边界。Chrome/Edge 的真实扩展安装、互联网网站和公开 BT 群集没有在本轮桌面脚本中重新操作；对应覆盖来自现有自动化测试。

最终门禁（2026-12-02）：

- `dotnet test`：84 通过，0 失败，0 跳过。
- `node --test browser/tests/*.test.mjs`：9 通过，0 失败。
- Windows x64 自包含 Release 桌面端和浏览器主机发布成功，分别为 `artifacts/Ray.Goal/Ray.App.exe`、`artifacts/Ray.Browser.Host.Goal/Ray.Browser.Host.exe`。
- 两套桌面脚本使用上述 Release 桌面端全部通过。第一阶段截图和文件在 `artifacts/acceptance/9bc568d7b30848bc93278c1d3c6bfc9d/`，第二阶段在 `artifacts/acceptance/extras-7f1ee0495619483486d1109953b7c31e/`。
- 重启后的扫描通过/威胁/失败同屏截图：第二阶段目录中的 `scanner-results-restart.png`。
- 环境：Windows，.NET SDK 11.0.100（目标 net8.0），Node v24.18.0；桌面脚本使用 pywinauto 0.6.9、pywin32 312、pyftpdlib 2.2.0。

## 限制

- HTTP 无可靠源标识或不支持范围时采用完整重下；SHA-256 需要用户提供。版本判断依赖服务器提供的 ETag/Last-Modified。
- 动态拆分只用于可验证的 HTTP 范围任务；很小的剩余区间不再拆分。
- 分类当前按扩展名匹配，不识别文件内容；目录规则不会自动搬移已有任务。
- 批量请求参数仍限单链接；浏览器来源的显式建议名称优先于服务端名称。
- 抓取处理静态 HTML、CSS 和引用资源，不运行网页 JavaScript；不保证动态站点、登录流程或跨域资源完整离线。取消后已写入的离线文件保留。
- FTP 为二进制被动模式，支持 EPSV/PASV，不支持 FTPS/SFTP 或任务代理。续传依赖 SIZE、MDTM 和 REST，不能识别服务器刻意保留长度和修改时间的内容替换；可提供 SHA-256 做最终校验。
- 剪贴板仅 Windows；只进入待确认表单，不自动开始下载。
- 配额统计下载任务的数据负载，含重试，不是系统网卡计费；元数据、抓取/ZIP 工具请求和 BT 上传不计入。达到阈值时允许已收到的缓冲区提交，存在并发缓冲区余量；BT 约每 500 ms 采样。HLS 恢复到已写入的分片边界；不支持 Range 的 HTTP 恢复时需要重下完整文件。限速与配额互相独立。
- ZIP 当前不支持 ZIP64、分卷或超过 32 MiB 的中央目录；预览不验证文件数据 CRC，也不解压内容。远程不支持 Range 时需先下载后本地预览。
- 扫描结果按配置的进程退出码解释；未绑定某个杀毒厂商，也不自动隔离。配置默认关闭；下载完成后启用不会追溯扫描旧的已完成任务。

## 重复运行

```powershell
dotnet build src/Ray.App
dotnet test
node --test browser/tests/*.test.mjs
git diff --check
dotnet publish src/Ray.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/Ray.Goal
dotnet publish src/Ray.Browser.Host -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/Ray.Browser.Host.Goal
```

桌面脚本需 Windows 图形会话、Python、`pywinauto`、`pywin32`、`pyftpdlib`。它们启动本地服务，自行设置唯一的 `RAY_DATA_DIRECTORY`，截图和测试文件位于 `artifacts/acceptance/`。默认验证 Debug 可执行文件，也可指定发布产物：

```powershell
$env:RAY_VERIFY_EXECUTABLE = "$PWD\artifacts\Ray.Goal\Ray.App.exe"
python scripts/Verify-Desktop.py
python scripts/Verify-Desktop-Extras.py
python scripts/Verify-Desktop-Polish.py
Remove-Item Env:RAY_VERIFY_EXECUTABLE
```

普通使用无需设置环境变量；需要隔离数据时，在启动 Ray 前设置 `RAY_DATA_DIRECTORY`。默认数据路径仍为 `%LOCALAPPDATA%\Ray`。
