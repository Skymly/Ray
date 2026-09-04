namespace Ray.App

open System
open Avalonia
open Avalonia.Controls
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open global.Elmish
open Ray.Core
open Ray.Engine

module Main =
    type Model =
        { Url: string
          SaveDir: string
          Tasks: TaskInfo list
          Status: string option }

    type Msg =
        | SetUrl of string
        | SetSaveDir of string
        | Add
        | Pause of TaskId
        | Resume of TaskId
        | Remove of TaskId
        | EngineEvent of EngineEvent
        | ClearStatus

    let init (manager: DownloadManager) () : Model * Cmd<Msg> =
        { Model.Url = ""
          SaveDir = manager.Settings.SaveDirectory
          Tasks = manager.Snapshot()
          Status = None },
        Cmd.none

    let update (manager: DownloadManager) (msg: Msg) (model: Model) : Model * Cmd<Msg> =
        match msg with
        | SetUrl s -> { model with Url = s }, Cmd.none
        | SetSaveDir s -> { model with SaveDir = s }, Cmd.none
        | Add ->
            let url = model.Url.Trim()

            if url = "" then
                { model with Status = Some "请粘贴下载链接" }, Cmd.none
            else
                try
                    IO.Directory.CreateDirectory model.SaveDir |> ignore
                    manager.Add(url, model.SaveDir) |> ignore
                    { model with Url = ""; Status = None }, Cmd.none
                with ex ->
                    { model with Status = Some ex.Message }, Cmd.none
        | Pause id ->
            manager.Pause id
            model, Cmd.none
        | Resume id ->
            manager.Resume id
            model, Cmd.none
        | Remove id ->
            manager.Remove(id, false)
            { model with Tasks = model.Tasks |> List.filter (fun t -> t.Id <> id) }, Cmd.none
        | EngineEvent evt ->
            let tasks =
                match evt with
                | TaskAdded info ->
                    if model.Tasks |> List.exists (fun t -> t.Id = info.Id) then
                        model.Tasks |> List.map (fun t -> if t.Id = info.Id then info else t)
                    else
                        model.Tasks @ [ info ]
                | TaskUpdated info ->
                    model.Tasks
                    |> List.map (fun t -> if t.Id = info.Id then info else t)
                | TaskRemoved id -> model.Tasks |> List.filter (fun t -> t.Id <> id)

            { model with Tasks = tasks }, Cmd.none
        | ClearStatus -> { model with Status = None }, Cmd.none

    let subscribe (manager: DownloadManager) (_model: Model) : Sub<Msg> =
        let start (dispatch: Dispatch<Msg>) =
            manager.Events.Subscribe(fun evt ->
                Dispatcher.UIThread.Post(fun () -> dispatch (EngineEvent evt)))

        [ [ "engine" ], start ]

    let private muted = Color.Parse "#8b8d97"
    let private accent = Color.Parse "#4c8bf5"
    let private surface = Color.Parse "#25262b"
    let private bg = Color.Parse "#1a1b1e"

    let private actionButton (label: string) msg dispatch =
        Button.create [
            Button.content label
            Button.padding (Thickness(10.0, 4.0))
            Button.onClick (fun _ -> dispatch msg)
        ]

    let private taskRow dispatch (info: TaskInfo) =
        let pct = Progress.percent info.Progress
        let sizeText =
            match info.Progress.Total with
            | Some total -> $"{Format.bytes info.Progress.Downloaded} / {Format.bytes total}"
            | None -> Format.bytes info.Progress.Downloaded

        let speedText =
            if info.State = Running then Format.speed info.Progress.BytesPerSecond else Format.state info.State

        let eta = if info.State = Running then Format.eta info.Progress else ""

        let error =
            match info.Error with
            | Some e -> e
            | None -> ""

        Border.create [
            Border.background (SolidColorBrush surface)
            Border.cornerRadius 8.0
            Border.padding 12.0
            Border.margin (Thickness(0.0, 0.0, 0.0, 8.0))
            Border.child (
                DockPanel.create [
                    DockPanel.lastChildFill true
                    DockPanel.children [
                        StackPanel.create [
                            DockPanel.dock Dock.Right
                            StackPanel.orientation Orientation.Horizontal
                            StackPanel.spacing 6.0
                            StackPanel.verticalAlignment VerticalAlignment.Center
                            StackPanel.children [
                                match info.State with
                                | Running -> actionButton "暂停" (Pause info.Id) dispatch
                                | Paused
                                | Failed -> actionButton "继续" (Resume info.Id) dispatch
                                | _ -> ()
                                actionButton "删除" (Remove info.Id) dispatch
                            ]
                        ]
                        StackPanel.create [
                            StackPanel.spacing 4.0
                            StackPanel.children [
                                DockPanel.create [
                                    DockPanel.children [
                                        TextBlock.create [
                                            DockPanel.dock Dock.Right
                                            TextBlock.text $"%.0f{pct}%%"
                                            TextBlock.foreground (SolidColorBrush accent)
                                        ]
                                        TextBlock.create [
                                            TextBlock.text info.FileName
                                            TextBlock.fontWeight FontWeight.SemiBold
                                            TextBlock.textTrimming TextTrimming.CharacterEllipsis
                                        ]
                                    ]
                                ]
                                ProgressBar.create [
                                    ProgressBar.minimum 0.0
                                    ProgressBar.maximum 100.0
                                    ProgressBar.value pct
                                    ProgressBar.height 6.0
                                ]
                                TextBlock.create [
                                    TextBlock.text
                                        $"{sizeText}    {speedText}    {info.Progress.Connections} 连接    {eta}"
                                    TextBlock.foreground (SolidColorBrush muted)
                                    TextBlock.fontSize 12.0
                                ]
                                if error <> "" then
                                    TextBlock.create [
                                        TextBlock.text error
                                        TextBlock.foreground Brushes.IndianRed
                                        TextBlock.fontSize 12.0
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                TextBlock.create [
                                    TextBlock.text info.Url
                                    TextBlock.foreground (SolidColorBrush muted)
                                    TextBlock.fontSize 11.0
                                    TextBlock.textTrimming TextTrimming.CharacterEllipsis
                                ]
                            ]
                        ]
                    ]
                ]
            )
        ]

    let view model dispatch =
        let active = model.Tasks |> List.filter (fun t -> t.State = Running)
        let globalSpeed = active |> List.sumBy (fun t -> t.Progress.BytesPerSecond)

        DockPanel.create [
            DockPanel.background (SolidColorBrush bg)
            DockPanel.lastChildFill true
            DockPanel.children [
                Border.create [
                    DockPanel.dock Dock.Top
                    Border.padding (Thickness(16.0, 16.0, 16.0, 8.0))
                    Border.child (
                        StackPanel.create [
                            StackPanel.spacing 8.0
                            StackPanel.children [
                                TextBlock.create [
                                    TextBlock.text "Ray"
                                    TextBlock.fontSize 22.0
                                    TextBlock.fontWeight FontWeight.Bold
                                ]
                                DockPanel.create [
                                    DockPanel.children [
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "添加"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(16.0, 8.0))
                                            Button.onClick (fun _ -> dispatch Add)
                                        ]
                                        TextBox.create [
                                            TextBox.text model.Url
                                            TextBox.placeHolderText "粘贴 HTTP / m3u8 / magnet 链接"
                                            TextBox.onTextChanged (SetUrl >> dispatch)
                                            TextBox.onKeyDown (fun e ->
                                                if e.Key = Input.Key.Enter then
                                                    dispatch Add)
                                        ]
                                    ]
                                ]
                                DockPanel.create [
                                    DockPanel.children [
                                        TextBlock.create [
                                            DockPanel.dock Dock.Left
                                            TextBlock.text "保存到"
                                            TextBlock.verticalAlignment VerticalAlignment.Center
                                            TextBlock.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                                            TextBlock.foreground (SolidColorBrush muted)
                                        ]
                                        TextBox.create [
                                            TextBox.text model.SaveDir
                                            TextBox.onTextChanged (SetSaveDir >> dispatch)
                                        ]
                                    ]
                                ]
                                match model.Status with
                                | Some s ->
                                    TextBlock.create [
                                        TextBlock.text s
                                        TextBlock.foreground Brushes.IndianRed
                                    ]
                                | None -> ()
                            ]
                        ]
                    )
                ]
                Border.create [
                    DockPanel.dock Dock.Bottom
                    Border.padding (Thickness(16.0, 8.0))
                    Border.child (
                        TextBlock.create [
                            TextBlock.text
                                $"活动 {active.Length} / {model.Tasks.Length}      总速度 {Format.speed globalSpeed}"
                            TextBlock.foreground (SolidColorBrush muted)
                            TextBlock.fontSize 12.0
                        ]
                    )
                ]
                ScrollViewer.create [
                    ScrollViewer.padding (Thickness(16.0, 8.0))
                    ScrollViewer.content (
                        StackPanel.create [
                            StackPanel.children [
                                if model.Tasks.IsEmpty then
                                    TextBlock.create [
                                        TextBlock.text "还没有任务。把链接粘到上面即可。"
                                        TextBlock.foreground (SolidColorBrush muted)
                                        TextBlock.margin (Thickness(0.0, 24.0, 0.0, 0.0))
                                    ]
                                else
                                    for t in List.rev model.Tasks do
                                        taskRow dispatch t
                            ]
                        ]
                    )
                ]
            ]
        ]
