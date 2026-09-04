# Ray

F# + Avalonia 高性能下载器。引擎优先：HTTP(S) 分块续传、HLS VOD、BitTorrent/Magnet。Windows 优先，UI 用 FuncUI + Elmish。

```
src/Ray.Core      领域模型
src/Ray.Engine    调度 / 磁盘 / SQLite / 限速
src/Ray.Http      Range 分块
src/Ray.Hls       m3u8（VOD）
src/Ray.Torrent   MonoTorrent 适配
src/Ray.App       主窗口
```

## 运行

需要 .NET 8 SDK（或能目标 `net8.0` 的更新 SDK）。

```bash
dotnet test
dotnet run --project src/Ray.App
```

任务状态存在 `%LOCALAPPDATA%\Ray\ray.db`，默认下载目录是 `~/Downloads/Ray`。
