namespace Ray.App

open System
open Avalonia
open Avalonia.Markup.Xaml.Styling
open Avalonia.Media
open Avalonia.Media.Immutable
open Avalonia.Styling
open Avalonia.Themes.Fluent

module Theme =
    let private brush (hex: string) = ImmutableSolidColorBrush(Color.Parse hex)
    let canvas = brush "#111318"
    let surface = brush "#191D26"
    let input = brush "#141820"
    let hover = brush "#242B38"
    let line = brush "#303746"
    let text = brush "#ECF1F9"
    let muted = brush "#A4B1C5"
    let accent = brush "#3B82F6"
    let blue = brush "#83B6FF"
    let blueTint = brush "#1D3352"
    let dropTint = brush "#DE172942"
    let green = brush "#61DEB3"
    let greenTint = brush "#17392F"
    let amber = brush "#F3C66F"
    let amberTint = brush "#3C3020"
    let red = brush "#FF9393"
    let redTint = brush "#43292F"
    let mono = FontFamily("Cascadia Mono, Consolas, Microsoft YaHei UI")
    let font = FontFamily("fonts:Inter#Inter, Microsoft YaHei UI, Segoe UI")

    let install (app: Application) =
        let fluent = FluentTheme()
        fluent.Palettes[ThemeVariant.Dark] <-
            ColorPaletteResources(Accent = accent.Color, RegionColor = canvas.Color)
        app.RequestedThemeVariant <- ThemeVariant.Dark
        app.Styles.Add fluent
        for key, value in
            [ "RayCanvas", canvas; "RaySurface", surface; "RayInput", input
              "RayHover", hover; "RayLine", line; "RayText", text; "RayMuted", muted
              "RayAccent", accent; "RayBlue", blue; "RayBlueTint", blueTint
              "RayRed", red; "RayRedTint", redTint
              "TextControlBackgroundFocused", input; "TextControlBorderBrushFocused", accent
              "ComboBoxBackgroundPointerOver", hover; "ComboBoxBorderBrushPointerOver", blue ] do
            app.Resources[key] <- value
        app.Resources["ControlCornerRadius"] <- CornerRadius 6.
        app.Resources["TextControlPlaceholderOpacity"] <- 0.9
        app.Resources["ContentControlThemeFontFamily"] <- font
        let source = Uri("avares://Ray.App/Controls.axaml")
        app.Styles.Add(StyleInclude(source, Source = source))
