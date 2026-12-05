module Ray.App.UiComponents

open Avalonia
open Avalonia.Automation
open Avalonia.Controls
open Avalonia.FuncUI
open Avalonia.FuncUI.Builder
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Layout
open Avalonia.Media

let columns (widths: string) gap (children: IView list) =
    Grid.create [
        Grid.columnDefinitions widths
        Grid.columnSpacing gap
        Grid.children [
            for index, child in List.indexed children do
                Border.create [ Grid.column index; Border.child child ]
        ]
    ]

let row spacing (children: IView list) =
    StackPanel.create [
        StackPanel.orientation Orientation.Horizontal
        StackPanel.verticalAlignment VerticalAlignment.Center
        StackPanel.spacing spacing
        StackPanel.children children
    ]

let stack spacing (children: IView list) =
    StackPanel.create [ StackPanel.spacing spacing; StackPanel.children children ]

let caption (value: string) =
    TextBlock.create [
        TextBlock.text value
        TextBlock.fontSize 12.
        TextBlock.foreground Theme.muted
        TextBlock.verticalAlignment VerticalAlignment.Center
    ]

let title (value: string) =
    TextBlock.create [
        TextBlock.text value
        TextBlock.fontWeight FontWeight.SemiBold
        TextBlock.verticalAlignment VerticalAlignment.Center
    ]

let field label (editor: IView) = stack 3. [ caption label; editor ]

let button style (label: string) (tip: string) msg dispatch =
    Button.create [
        Button.classes [style]
        Button.content label
        Button.tip tip
        Button.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
    ]

let card padding (child: IView) =
    Border.create [
        Border.background Theme.surface
        Border.borderBrush Theme.line
        Border.borderThickness 1.
        Border.cornerRadius 9.
        Border.padding (padding: Thickness)
        Border.child child
    ]

let pill (value: string) (ink: IBrush) (fill: IBrush) =
    Border.create [
        Border.background fill
        Border.cornerRadius 5.
        Border.padding (Thickness(7., 2.))
        Border.verticalAlignment VerticalAlignment.Center
        Border.child (TextBlock.create [
            TextBlock.text value
            TextBlock.fontSize 11.
            TextBlock.fontWeight FontWeight.SemiBold
            TextBlock.foreground ink
            TextBlock.maxWidth 122.
            TextBlock.textTrimming TextTrimming.CharacterEllipsis
            TextBlock.tip value
        ])
    ]

let edit name placeholder (value: string) changed =
    TextBox.create [
        if name <> "" then TextBox.name name
        TextBox.placeHolderText placeholder
        TextBox.tip placeholder
        TextBox.text value
        TextBox.onTextChanged changed
    ]

let accessible<'t when 't :> StyledElement> (name: string) : IAttr<'t> =
    AttrBuilder<'t>.CreateProperty<string>(
        "AutomationProperties.Name", name,
        ValueSome(fun control -> AutomationProperties.GetName control),
        ValueSome(fun (control, value) -> AutomationProperties.SetName(control, value)), ValueNone)

let iconButton name (label: string) (tip: string) geometry msg dispatch =
    Button.create [
        Button.name name
        Button.classes ["icon"]
        accessible label
        Button.tip tip
        Button.content (Icons.view 15. geometry)
        Button.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
    ]

let dot (ink: IBrush) =
    Border.create [
        Border.width 7.
        Border.height 7.
        Border.cornerRadius 4.
        Border.background ink
        Border.verticalAlignment VerticalAlignment.Center
    ]

let scroll name (body: IView) =
    ScrollViewer.create [
        if name <> "" then ScrollViewer.name name
        ScrollViewer.horizontalScrollBarVisibility Primitives.ScrollBarVisibility.Disabled
        ScrollViewer.content body
    ]

let pageTitle text =
    TextBlock.create [
        TextBlock.text text
        TextBlock.fontSize 23.
        TextBlock.fontWeight FontWeight.SemiBold
        TextBlock.textTrimming TextTrimming.CharacterEllipsis
        TextBlock.tip text
    ]
