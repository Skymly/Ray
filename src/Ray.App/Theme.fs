namespace Ray.App

open System
open Avalonia
open Avalonia.Controls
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

    let chromeHeight = 42.
    let canvas = token "#10151F" "#F2F5FA"
    let sidebar = token "#151D2A" "#E9EFF7"
    let surface = token "#1A2332" "#FFFFFF"
    let input = token "#141C29" "#F7F9FC"
    let hover = token "#263347" "#E3EBF6"
    let line = token "#18FFFFFF" "#14000000"
    let inputLine = token "#24FFFFFF" "#22000000"
    let text = token "#F0F5FC" "#16243A"
    let muted = token "#ADBDCF" "#455973"
    let accent = token "#3B82F6" "#3B82F6"
    let onAccent = token "#FFFFFF" "#FFFFFF"
    let blue = token "#93C3FF" "#164B9A"
    let blueTint = token "#233A5A" "#DCEAFF"
    let dropTint = token "#DE172942" "#E7DCEBFF"
    let green = token "#61DEB3" "#11674F"
    let greenTint = token "#17392F" "#D9F4E9"
    let amber = token "#F3C66F" "#795008"
    let amberTint = token "#3C3020" "#FFF0CB"
    let red = token "#FF9393" "#A42E3C"
    let redTint = token "#43292F" "#FCE4E7"
    let mono = FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI")
    let font = FontFamily("Microsoft YaHei UI, Segoe UI, sans-serif")
    let brandFont = FontFamily("Bahnschrift, Segoe UI")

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
            ColorPaletteResources(Accent = accent.Color, RegionColor = Color.Parse "#F2F5FA")
        let refresh () =
            let light = app.ActualThemeVariant = ThemeVariant.Light
            for ink, darkColor, lightColor in colors do ink.Color <- if light then lightColor else darkColor
        app.ActualThemeVariantChanged.Add(fun _ -> refresh ())
        apply app "dark"
        refresh ()
        app.Styles.Add fluent
        for key, value in
            [ "RayCanvas", canvas; "RaySidebar", sidebar; "RaySurface", surface; "RayInput", input
              "RayHover", hover; "RayLine", line; "RayInputLine", inputLine; "RayText", text; "RayMuted", muted
              "RayOnAccent", onAccent; "RayAccent", accent; "RayBlue", blue; "RayBlueTint", blueTint
              "RayRed", red; "RayRedTint", redTint
              "TextControlBackgroundFocused", input; "TextControlBorderBrushFocused", accent
              "ComboBoxBackgroundPointerOver", hover; "ComboBoxBorderBrushPointerOver", blue ] do
            app.Resources[key] <- value
        app.Resources["ControlCornerRadius"] <- CornerRadius 6.
        app.Resources["TextControlPlaceholderOpacity"] <- 0.9
        app.Resources["ContentControlThemeFontFamily"] <- font
        let lightControls = ResourceDictionary()
        let offKnob = ImmutableSolidColorBrush(Color.Parse "#64748B")
        for key in ["ToggleSwitchKnobFillOff"; "ToggleSwitchKnobFillOffPointerOver"; "ToggleSwitchKnobFillOffPressed"] do
            lightControls[key] <- offKnob
        app.Resources.ThemeDictionaries[ThemeVariant.Light] <- lightControls
        let source = Uri("avares://Ray.App/Controls.axaml")
        app.Styles.Add(StyleInclude(source, Source = source))
