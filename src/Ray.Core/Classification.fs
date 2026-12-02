namespace Ray.Core

open System
open System.IO

[<CLIMutable>]
type FileCategory =
    { Name: string
      Extensions: string
      Directory: string }

module Classification =
    let defaults =
        [ { Name = "压缩包"; Extensions = ".zip,.7z,.rar,.tar,.gz"; Directory = "" }
          { Name = "视频"; Extensions = ".mp4,.mkv,.webm,.ts,.m3u8"; Directory = "" }
          { Name = "文档"; Extensions = ".pdf,.txt,.docx,.xlsx"; Directory = "" } ]

    let extensions (value: string) =
        value.Split([| ','; ';'; ' ' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Array.map (fun extension -> "." + extension.TrimStart('.').ToLowerInvariant())

    let validate (rules: FileCategory list) =
        if rules |> List.exists (fun rule ->
            String.IsNullOrWhiteSpace rule.Name || rule.Name.Contains('|') || (extensions rule.Extensions).Length = 0) then
            invalidArg "rules" "分类需要名称和扩展名，名称不能包含 |"
        if (rules |> List.map (fun rule -> rule.Name.ToUpperInvariant()) |> List.distinct).Length <> rules.Length then
            invalidArg "rules" "分类名称不能重复"
        rules |> List.map (fun rule ->
            { rule with Name = rule.Name.Trim()
                        Extensions = String.Join(",", extensions rule.Extensions)
                        Directory = if String.IsNullOrWhiteSpace rule.Directory then "" else Path.GetFullPath(rule.Directory.Trim()) })

    let choose (rules: FileCategory list) selected (fileName: string) =
        match selected with
        | Some "" -> None
        | Some name ->
            rules |> List.tryFind (fun rule -> rule.Name = name)
            |> Option.orElseWith (fun () -> invalidArg "category" "文件分类不存在")
        | None ->
            let extension = Path.GetExtension(fileName).ToLowerInvariant()
            rules |> List.tryFind (fun rule -> extensions rule.Extensions |> Array.contains extension)

    let format rules =
        rules |> List.map (fun rule -> $"{rule.Name}|{rule.Extensions}|{rule.Directory}") |> String.concat "\n"

    let parse (text: string) =
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Array.map (fun line ->
            match line.Split('|') with
            | [| name; extensions; directory |] -> { Name = name; Extensions = extensions; Directory = directory }
            | _ -> invalidArg "rules" "每行格式：名称|扩展名（逗号分隔）|目录（可留空）")
        |> Array.toList
        |> validate
