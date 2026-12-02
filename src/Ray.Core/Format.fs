namespace Ray.Core

open System

module Format =
    let bytes (n: int64) =
        let abs = Math.Abs(float n)

        if abs < 1024.0 then
            $"{n} B"
        elif abs < 1024.0 * 1024.0 then
            $"%.1f{float n / 1024.0} KB"
        elif abs < 1024.0 * 1024.0 * 1024.0 then
            $"%.1f{float n / 1024.0 / 1024.0} MB"
        else
            $"%.2f{float n / 1024.0 / 1024.0 / 1024.0} GB"

    let speed (n: int64) = bytes n + "/s"

    let eta (progress: Progress) =
        match progress.Total, progress.BytesPerSecond with
        | Some total, bps when bps > 0L && total > progress.Downloaded ->
            let seconds = float (total - progress.Downloaded) / float bps

            if seconds < 60.0 then
                $"%.0f{seconds}s"
            elif seconds < 3600.0 then
                $"%.0f{seconds / 60.0}m"
            else
                $"%.1f{seconds / 3600.0}h"
        | _ -> ""

    let state =
        function
        | Queued -> "排队"
        | Running -> "下载中"
        | Paused -> "已暂停"
        | Completed -> "完成"
        | Failed -> "失败"
        | Canceled -> "已取消"

    let protocol =
        function
        | Http -> "HTTP"
        | Ftp -> "FTP"
        | Hls -> "HLS"
        | Torrent -> "BT"
