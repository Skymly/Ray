namespace Ray.App

open System
open Avalonia
open Avalonia.Markup.Xaml.Styling
open Avalonia.Media
open Avalonia.Media.Immutable
open Avalonia.Styling
open Avalonia.Themes.Fluent

module Theme =
    let private colors = ResizeArray<SolidColorBrush * Color * Color>()
    let private token (dark: string) (light: string) =
        let ink = SolidColorBrush(Color.Parse dark)
        colors.Add(ink, ink.Color, Color.Parse light)
        ink

    let canvas = token "#111318" "#EFF3F8"
    let surface = token "#191D26" "#FFFFFF"
    let input = token "#141820" "#FAFCFE"
    let hover = token "#242B38" "#DFE8F3"
    let line = token "#303746" "#B9C6D6"
    let text = token "#ECF1F9" "#152337"
    let muted = token "#A4B1C5" "#465872"
    let accent = token "#3B82F6" "#215DB3"
    let onAccent = token "#081423" "#FFFFFF"
    let blue = token "#83B6FF" "#174F9E"
    let blueTint = token "#1D3352" "#DCEBFF"
    let dropTint = token "#DE172942" "#E7DCEBFF"
    let green = token "#61DEB3" "#11674F"
    let greenTint = token "#17392F" "#D9F4E9"
    let amber = token "#F3C66F" "#795008"
    let amberTint = token "#3C3020" "#FFF0CB"
    let red = token "#FF9393" "#A42E3C"
    let redTint = token "#43292F" "#FCE4E7"
    let mono = FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI")
    let font = FontFamily("fonts:Inter#Inter, Microsoft YaHei UI, Segoe UI")

    let mode value =
        match value with
        | Some "light" -> "light"
        | Some "system" -> "system"
        | _ -> "dark"

    let apply (app: Application) setting =
        app.RequestedThemeVariant <-
            match setting with
            | "light" -> ThemeVariant.Light
            | "system" -> ThemeVariant.Default
            | _ -> ThemeVariant.Dark

    let install (app: Application) =
        let fluent = FluentTheme()
        fluent.Palettes[ThemeVariant.Dark] <-
            ColorPaletteResources(Accent = accent.Color, RegionColor = canvas.Color)
        fluent.Palettes[ThemeVariant.Light] <-
            ColorPaletteResources(Accent = Color.Parse "#215DB3", RegionColor = Color.Parse "#EFF3F8")
        let refresh () =
            let light = app.ActualThemeVariant = ThemeVariant.Light
            for ink, darkColor, lightColor in colors do ink.Color <- if light then lightColor else darkColor
        app.ActualThemeVariantChanged.Add(fun _ -> refresh ())
        apply app "dark"
        refresh ()
        app.Styles.Add fluent
        for key, value in
            [ "RayCanvas", canvas; "RaySurface", surface; "RayInput", input
              "RayHover", hover; "RayLine", line; "RayText", text; "RayMuted", muted
              "RayOnAccent", onAccent; "RayAccent", accent; "RayBlue", blue; "RayBlueTint", blueTint
              "RayRed", red; "RayRedTint", redTint
              "TextControlBackgroundFocused", input; "TextControlBorderBrushFocused", accent
              "ComboBoxBackgroundPointerOver", hover; "ComboBoxBorderBrushPointerOver", blue ] do
            app.Resources[key] <- value
        app.Resources["ControlCornerRadius"] <- CornerRadius 6.
        app.Resources["TextControlPlaceholderOpacity"] <- 0.9
        app.Resources["ContentControlThemeFontFamily"] <- font
        let source = Uri("avares://Ray.App/Controls.axaml")
        app.Styles.Add(StyleInclude(source, Source = source))
