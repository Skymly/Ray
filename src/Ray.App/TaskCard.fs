module Ray.App.TaskCard

open System
open System.IO
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Primitives
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Layout
open Avalonia.Media
open Ray.Core
open Ray.Engine
open Ray.App.UiComponents
open Ray.App.Workspace

let private stateColors = function
    | Running -> Theme.blue, Theme.blueTint
    | Completed -> Theme.green, Theme.greenTint
    | Failed -> Theme.red, Theme.redTint
    | Paused -> Theme.amber, Theme.amberTint
    | Queued | Canceled -> Theme.muted, Theme.hover

let private actions model dispatch (info: TaskInfo) (scan: ScanOutcome option) =
    let icon name label tip geometry msg = iconButton name label tip geometry msg dispatch |> View.withKey name
    let entry (label: string) msg =
        MenuItem.create [
            MenuItem.header label
            MenuItem.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
        ] |> View.withKey label
    if model.PendingRemove = Some info.Id then
        row 3. [
            caption "删除任务？"
            button "small" "仅列表" "移除任务并保留文件" (ConfirmRemove(info.Id, false)) dispatch
            button "danger" "含文件" "移除任务并删除下载文件" (ConfirmRemove(info.Id, true)) dispatch
            button "small" "取消" "取消删除（Esc）" CancelRemove dispatch
        ] |> View.withKey "confirm-remove"
    else
        row 2. [
            match info.State with
            | Running -> icon "TaskRun" "暂停" "暂停此下载" Icons.pause (Pause info.Id)
            | Queued | Paused | Failed -> icon "TaskRun" "继续" "继续此下载" Icons.play (Resume info.Id)
            | _ -> ()
            let safeToOpen = scan |> Option.forall (fun result -> result.Status <> "threat")
            if safeToOpen && (info.State = Completed || File.Exists info.SavePath || Directory.Exists info.SavePath) then
                icon "TaskOpen" "打开" "打开下载的文件" Icons.openFile (OpenItem info.SavePath)
            icon "TaskDetails" (if model.DetailTask = Some info.Id then "收起" else "详情") "任务详情与文件校验" Icons.info (ToggleDetail info.Id)
            icon "TaskFolder" "文件夹" "打开所在文件夹" Icons.folder (RevealItem info.SavePath)
            icon "TaskDelete" "删除" "选择如何删除此任务" Icons.trash (AskRemove info.Id)
            Button.create [
                Button.name "TaskMore"
                accessible "更多任务操作"
                Button.tip "更多任务操作"
                Button.classes [ "icon" ]
                Button.content (Icons.view 15. Icons.more)
                Button.flyout (MenuFlyout.create [
                    PopupFlyoutBase.placement PlacementMode.BottomEdgeAlignedRight
                    MenuFlyout.viewItems [
                        entry "复制链接" (CopyUrl info.Url)
                        if model.SelectedQueue.IsSome then
                            entry "上移" (MoveQueueTask(info.Id, -1))
                            entry "下移" (MoveQueueTask(info.Id, 1))
                    ]
                ])
            ] |> View.withKey "TaskMore"
        ] |> View.withKey "task-actions"

let private notices (info: TaskInfo) (scan: ScanOutcome option) =
    let scanner =
        scan |> Option.bind (fun result ->
            match result.Status with
            | "passed" -> None
            | "pending" when info.State <> Running -> Some "扫描未完成"
            | _ -> Some result.Message)
    let error = info.Error |> Option.filter (String.IsNullOrWhiteSpace >> not)
    match error, scanner with
    | Some a, Some b when a.Contains(b, StringComparison.OrdinalIgnoreCase) -> [a]
    | Some a, Some b when b.Contains(a, StringComparison.OrdinalIgnoreCase) -> [b]
    | _ -> List.choose id [error; scanner]

let private details model dispatch (info: TaskInfo) source =
    let line value =
        TextBlock.create [
            TextBlock.text value
            TextBlock.fontSize 12.
            TextBlock.textWrapping TextWrapping.Wrap
        ]
    let queue = model.Queues |> List.tryFind (fun q -> q.Id = model.DetailQueue) |> Option.map _.Name |> Option.defaultValue ""
    let category = model.TaskCategories.TryFind info.Id |> Option.defaultValue "未分类"
    let created = info.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
    let average = int64 (float info.Progress.Downloaded / max 1. (DateTimeOffset.UtcNow - info.CreatedAt).TotalSeconds)
    stack 5. [
        line $"来源  {source}"
        line $"位置  {info.SavePath}"
        line $"{Format.protocol info.Protocol} · {category} · {queue} · 创建于 {created}"
        line $"当前 {Format.speed info.Progress.BytesPerSecond} · 自创建平均 {Format.speed average}"
        columns "Auto,*" 6. [
            caption "移至队列"
            ComboBox.create [
                ComboBox.name "TaskQueue"
                ComboBox.dataItems (model.Queues |> List.map _.Name)
                ComboBox.selectedIndex (model.Queues |> List.tryFindIndex (fun q -> q.Id = model.DetailQueue) |> Option.defaultValue -1)
                ComboBox.onSelectedIndexChanged (fun index -> dispatch (MoveToQueue(info.Id, index)))
            ]
        ]
        if info.Protocol = Http then
            caption "HTTP 分块 · 已完成 / 下载中 / 待下载"
            let chunks = model.DetailChunks
            if chunks.Length = 0 then caption "此任务尚无分块记录"
            else
                let groups = chunks |> Array.chunkBySize ((chunks.Length + 47) / 48)
                Grid.create [
                    Grid.name "ChunkMap"
                    Grid.columnDefinitions (String.concat "," (List.replicate groups.Length "*"))
                    Grid.columnSpacing 2.
                    Grid.children [
                        for i, group in Array.indexed groups do
                            let live = group |> Array.exists (fun c -> c.Activity = Chunks.Transferring)
                            let written = group |> Array.sumBy _.WrittenBytes
                            let total = group |> Array.sumBy _.Size
                            let color = if live then Theme.blue elif written = total then Theme.green else Theme.line
                            Border.create [ Grid.column i; Border.height 9.; Border.cornerRadius 2.; Border.background color
                                            Border.tip $"{Format.bytes group[0].Offset} · {Format.bytes written} / {Format.bytes total}" ]
                    ]
                ]
        if info.State = Paused || info.State = Failed || info.State = Completed || info.State = Canceled then
            columns "*,Auto" 8. [
                edit "DetailExpected" "预期 SHA-256（可选）" model.DetailExpected (SetDetailExpected >> dispatch)
                row 4. [
                    if model.DetailBusy then caption "处理中…"
                    else
                        if File.Exists info.SavePath then button "small" "计算 SHA-256" "读取本地文件并计算 SHA-256" (HashFile info.Id) dispatch
                        if model.ScannerEnabled then button "small" "重新扫描" "运行已配置的本地扫描器" (Rescan info.Id) dispatch
                    if (info.State = Failed || info.State = Paused) && info.Protocol <> Torrent then
                        button "small" "更换链接" "保留任务并更新来源" (EditSource info.Id) dispatch
                ]
            ]
            if model.DetailDigest <> "" then
                line model.DetailDigest
                if model.DetailExpected <> "" then
                    line (if String.Equals(model.DetailExpected, model.DetailDigest, StringComparison.OrdinalIgnoreCase) then "SHA-256 校验通过" else "SHA-256 不匹配")
    ]

let view model dispatch (info: TaskInfo) =
    let pct = Progress.percent info.Progress
    let ink, fill = stateColors info.State
    let category = model.TaskCategories.TryFind info.Id
    let scan = model.ScanResults.TryFind info.Id
    let scanBadge =
        scan |> Option.bind (fun result ->
            match result.Status with
            | "passed" -> Some("扫描通过", Theme.green, Theme.greenTint)
            | "pending" when info.State = Running -> Some("扫描中", Theme.blue, Theme.blueTint)
            | "pending" -> Some("扫描未完成", Theme.amber, Theme.amberTint)
            | "threat" -> Some("发现威胁", Theme.red, Theme.redTint)
            | "failed" -> Some("扫描失败", Theme.red, Theme.redTint)
            | _ -> None)
    let source =
        match Uri.TryCreate(info.Url, UriKind.Absolute) with
        | true, uri when uri.Scheme = "magnet" ->
            uri.Query.TrimStart('?').Split('&')
            |> Array.tryFind (fun part -> part.StartsWith("xt=", StringComparison.OrdinalIgnoreCase))
            |> Option.map (fun identity -> "magnet:?" + identity + "…")
            |> Option.defaultValue "magnet:…"
        | true, uri when uri.Query <> "" || uri.Fragment <> "" || uri.UserInfo <> "" ->
            UriBuilder(uri, UserName = "", Password = "").Uri.GetLeftPart(UriPartial.Path) + "…"
        | _ -> info.Url
    let size =
        match info.Progress.Total with
        | Some total -> $"{Format.bytes info.Progress.Downloaded} / {Format.bytes total}"
        | None -> Format.bytes info.Progress.Downloaded
    let metrics =
        [ size
          if info.State = Running then Format.speed info.Progress.BytesPerSecond
          $"{info.Progress.Connections} 连接"
          let eta = Format.eta info.Progress
          if info.State = Running && eta <> "" then $"剩余 {eta}" ]
    card (Thickness(12., 9.)) (stack 6. [
        columns "Auto,*,Auto" 9. [
            pill (Format.protocol info.Protocol) Theme.blue Theme.blueTint
            TextBlock.create [
                TextBlock.text info.FileName
                TextBlock.tip info.FileName
                TextBlock.fontSize 14.
                TextBlock.fontWeight FontWeight.SemiBold
                TextBlock.verticalAlignment VerticalAlignment.Center
                TextBlock.textTrimming TextTrimming.CharacterEllipsis
            ]
            row 7. [
                match category with Some name -> pill name Theme.muted Theme.hover | None -> ()
                match scanBadge with
                | Some(label, badgeInk, badgeFill) -> pill label badgeInk badgeFill
                | None -> ()
                pill (Format.state info.State) ink fill
                TextBlock.create [
                    TextBlock.text $"%.0f{pct}%%"
                    TextBlock.fontFamily Theme.mono
                    TextBlock.fontSize 12.
                    TextBlock.minWidth 36.
                    TextBlock.textAlignment TextAlignment.Right
                    TextBlock.verticalAlignment VerticalAlignment.Center
                    TextBlock.foreground ink
                ]
            ]
        ]
        ProgressBar.create [
            ProgressBar.minimum 0.
            ProgressBar.maximum 100.
            ProgressBar.value pct
            ProgressBar.foreground (if info.State = Running then Theme.accent else ink)
        ]
        columns "*,Auto" 10. [
            stack 2. [
                TextBlock.create [
                    TextBlock.text (String.concat " · " metrics)
                    TextBlock.fontFamily Theme.mono
                    TextBlock.fontSize 12.
                    TextBlock.foreground Theme.muted
                    TextBlock.textTrimming TextTrimming.CharacterEllipsis
                ]
                HyperlinkButton.create [
                    HyperlinkButton.name "TaskSource"
                    HyperlinkButton.classes [ "source-link" ]
                    accessible "复制来源链接"
                    HyperlinkButton.tip source
                    HyperlinkButton.content (TextBlock.create [
                        TextBlock.text source
                        TextBlock.fontSize 11.
                        TextBlock.textTrimming TextTrimming.CharacterEllipsis
                    ])
                    HyperlinkButton.onClick ((fun _ -> dispatch (CopyUrl info.Url)), SubPatchOptions.OnChangeOf (box info.Url))
                ]
            ]
            actions model dispatch info scan
        ]
        if model.DetailTask = Some info.Id then details model dispatch info source |> View.withKey "task-details"
        for note in notices info scan do
            let warning = info.State = Paused || (scan |> Option.exists (fun s -> s.Status = "pending"))
            Border.create [
                Border.background (if warning then Theme.amberTint else Theme.redTint)
                Border.cornerRadius 4.
                Border.padding (Thickness(8., 4.))
                Border.child (TextBlock.create [
                    TextBlock.text note
                    TextBlock.fontSize 12.
                    TextBlock.foreground (if warning then Theme.amber else Theme.red)
                    TextBlock.textWrapping TextWrapping.Wrap
                ])
            ]
    ])
