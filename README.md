# Ray

Windows 优先的高性能下载器。F# + Avalonia，引擎支持：

- HTTP(S) 分块续传
- HLS VOD（m3u8）有界并发与分片续传
- BitTorrent / Magnet
- Chrome / Edge 下载接管、右键发送和网页视频发现
- 持久化下载队列、定时启停和周期下载
- 源版本校验、动态重分段、可选 SHA-256
- 文件分类、逐任务/批量保存选项、FTP
- 站点抓取与离线保存、剪贴板监测、流量配额、ZIP 预览和下载后扫描

UI 使用 FuncUI + Elmish。

```
src/Ray.Core      领域模型
src/Ray.Engine    调度 / 磁盘 / SQLite / 限速 / 设置
src/Ray.Http      Range 分块
src/Ray.Ftp       被动 FTP / 安全续传
src/Ray.Hls       m3u8（VOD）
src/Ray.Torrent   MonoTorrent 适配
src/Ray.App       主窗口
src/Ray.Browser   浏览器桥接协议和本机 IPC
src/Ray.Browser.Host  Chrome / Edge Native Messaging 主机
browser           Chrome / Edge Manifest V3 扩展
```

## 运行

需要 .NET 8 SDK（或能目标 `net8.0` 的更新 SDK）。

```bash
dotnet test
dotnet run --project src/Ray.App
```

扩展测试需要 Node.js 20 或更新版本。在仓库根目录运行 `node --test browser/tests/*.test.mjs`。

## 使用

- 粘贴 HTTP / m3u8 / magnet 链接，或点「种子」选择 `.torrent`
- 支持多行粘贴、拖放种子文件或链接
- 任务可暂停、继续、打开文件、在资源管理器中显示
- 删除时可选择只移除记录，或连同已下载文件一起删除
- 展开「详情」查看 HTTP 实时分块、所属队列和文件摘要，暂停或失败的任务可在此更换链接后继续
- 列表可按名称、进度、速度或大小排序，组合使用搜索、队列、协议和分类筛选
- 「队列管理」可重命名、迁移成员，并配置整批完成后的提示音、打开目录、命令或可取消的退出倒计时
- 「设置」可选深色、浅色或跟随系统，开启关窗驻留托盘；再次启动会唤醒原窗口
- 设置里可调同时下载数、每任务连接数、速度上限；底栏显示最近 30 秒总速度
- Chrome / Edge 的安装、接管规则、视频清晰度和人工验收，见 [浏览器集成](docs/browser-and-queues.md#浏览器集成)
- 「仅添加」、自定义队列、计划和任务代理，见 [队列与请求参数](docs/browser-and-queues.md#请求参数)
- 功能入口与配置见 [下载功能与本地验收](docs/download-features.md)，各阶段的性能与验证数据见 [开发与验收记录](docs/goal-v2-progress.md)

任务状态存在 `%LOCALAPPDATA%\Ray\ray.db`，设置存在 `%LOCALAPPDATA%\Ray\settings.json`。默认下载目录是 `~/Downloads/Ray`。崩溃日志写在 `%LOCALAPPDATA%\Ray\crash.log`。

## 发布

```bash
dotnet publish src/Ray.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o artifacts/Ray
dotnet publish src/Ray.Browser.Host -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o artifacts/Ray.Browser.Host
```

桌面端产物为 `artifacts/Ray/Ray.App.exe`。启用浏览器集成还需 `artifacts/Ray.Browser.Host/Ray.Browser.Host.exe` 和 `browser/` 扩展目录。
