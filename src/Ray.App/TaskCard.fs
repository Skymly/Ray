module Ray.App.TaskCard

open System
open System.IO
open Avalonia
open Avalonia.Controls
open Avalonia.FuncUI.DSL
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

let private linkCursor = lazy (new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand))

let private actions model dispatch (info: TaskInfo) (scan: ScanOutcome option) =
    let action label tip msg = button "small" label tip msg dispatch
    row 2. [
        if model.PendingRemove = Some info.Id then
            caption "删除任务？"
            action "仅列表" "移除任务并保留文件" (ConfirmRemove(info.Id, false))
            button "danger" "含文件" "移除任务并删除下载文件" (ConfirmRemove(info.Id, true)) dispatch
            action "取消" "取消删除（Esc）" CancelRemove
        else
            if model.SelectedQueue.IsSome then
                action "上移" "在此队列中上移" (MoveQueueTask(info.Id, -1))
                action "下移" "在此队列中下移" (MoveQueueTask(info.Id, 1))
            match info.State with
            | Running -> action "暂停" "暂停此下载" (Pause info.Id)
            | Queued | Paused | Failed -> action "继续" "继续此下载" (Resume info.Id)
            | _ -> ()
            let safeToOpen = scan |> Option.forall (fun result -> result.Status <> "threat")
            if safeToOpen && (info.State = Completed || File.Exists info.SavePath || Directory.Exists info.SavePath) then
                action "打开" "打开下载的文件" (OpenItem info.SavePath)
            action "文件夹" "在文件资源管理器中显示" (RevealItem info.SavePath)
            action "复制链接" "复制完整来源链接" (CopyUrl info.Url)
            action "删除" "选择如何删除此任务" (AskRemove info.Id)
    ]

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

let view model dispatch (info: TaskInfo) =
    let pct = Progress.percent info.Progress
    let ink, fill = stateColors info.State
    let category = model.TaskCategories.TryFind info.Id
    let scan = model.ScanResults.TryFind info.Id
    let source =
        match RequestContext.tryHttpUri info.Url with
        | Some uri when uri.Query <> "" || uri.Fragment <> "" -> uri.GetLeftPart UriPartial.Path + "…"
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
                if scan |> Option.exists (fun result -> result.Status = "passed") then pill "扫描通过" Theme.green Theme.greenTint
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
                TextBlock.create [
                    TextBlock.text source
                    TextBlock.tip info.Url
                    TextBlock.fontSize 11.
                    TextBlock.foreground Theme.muted
                    TextBlock.textTrimming TextTrimming.CharacterEllipsis
                    TextBlock.cursor linkCursor.Value
                    TextBlock.onTapped (fun _ -> dispatch (CopyUrl info.Url))
                ]
            ]
            actions model dispatch info scan
        ]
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
