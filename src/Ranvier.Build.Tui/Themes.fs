namespace Ranvier.Build.Tui

open System
open System.Globalization
open Ranvier.Terminal
open Ranvier.Wire
open Ranvier.Wire.Thoth.Json.Core

/// Color and highlight palette driving all <c>Ranvier.Build.Tui</c> views, controls, and status bars.
type TuiTheme =
    {
        /// Stable kebab-case identifier persisted in <c>tui-prefs.json</c> (for example <c>"inherited"</c> or <c>"nord"</c>).
        Id: string
        /// Human-readable display label shown in the live theme switcher.
        Name: string
        /// <c>true</c> when focused and selected rows invert terminal foreground/background via <c>Attributes.Reverse</c>.
        UseReverseHighlight: bool
        /// Root workspace background color.
        CanvasBg: Color
        /// Default workspace foreground text color.
        CanvasFg: Color
        /// Interactive PTY terminal pane background color.
        TerminalBg: Color
        /// Primary panel and card surface background color.
        SurfaceBg: Color
        /// Secondary header strip and alternating surface background color.
        SurfaceAltBg: Color
        /// Editable text field and dropdown control background color.
        InputBg: Color
        /// Focused row or control background color when <c>UseReverseHighlight</c> is <c>false</c>.
        FocusBg: Color
        /// Modal dialog and anchored dropdown popup background color.
        PopupBg: Color
        /// Primary accent color for active tabs, focused borders, and interactive highlights.
        Accent: Color
        /// Warning diagnostic and skipped/cancelled status color.
        Warning: Color
        /// Succeeded run and warm-cache badge color.
        Success: Color
        /// Failed run, validation error, and destructive action color.
        Danger: Color
        /// Secondary label and description text color.
        Muted: Color
        /// Subtle border, rule, and inactive chrome color.
        Dim: Color
        /// High-emphasis heading and active value text color.
        Bright: Color
        /// Foreground ink color rendered atop filled accent/status badges.
        BadgeInk: Color
    }

/// Built-in terminal-inherited and true-color <see cref="T:Ranvier.Build.Tui.TuiTheme"/> presets and lookup helpers.
module TuiTheme =
    /// Inherits foreground/background (<c>Color.Default</c>) and ANSI 16 colors (<c>Color.Indexed</c>)
    /// from the terminal emulator in which the TUI was launched.
    let inherited: TuiTheme =
        { Id = "inherited"
          Name = "Terminal Inherited"
          UseReverseHighlight = true
          CanvasBg = Color.Default
          CanvasFg = Color.Default
          TerminalBg = Color.Default
          SurfaceBg = Color.Default
          SurfaceAltBg = Color.Default
          InputBg = Color.Default
          FocusBg = Color.Default
          PopupBg = Color.Default
          Accent = Color.Indexed 6uy
          Warning = Color.Indexed 3uy
          Success = Color.Indexed 2uy
          Danger = Color.Indexed 1uy
          Muted = Color.Indexed 8uy
          Dim = Color.Indexed 7uy
          Bright = Color.Indexed 15uy
          BadgeInk = Color.Default }

    /// Deep slate dark palette accented with Ranvier sky cyan.
    let ranvierDark: TuiTheme =
        { Id = "ranvier-dark"
          Name = "Ranvier Dark"
          UseReverseHighlight = false
          CanvasBg = Color.Rgb 0x0B1120
          CanvasFg = Color.Rgb 0xE2E8F0
          TerminalBg = Color.Rgb 0x070B14
          SurfaceBg = Color.Rgb 0x0F172A
          SurfaceAltBg = Color.Rgb 0x1E293B
          InputBg = Color.Rgb 0x162033
          FocusBg = Color.Rgb 0x1D3557
          PopupBg = Color.Rgb 0x1E293B
          Accent = Color.Rgb 0x38BDF8
          Warning = Color.Rgb 0xEAB308
          Success = Color.Rgb 0x22C55E
          Danger = Color.Rgb 0xEF4444
          Muted = Color.Rgb 0x94A3B8
          Dim = Color.Rgb 0x475569
          Bright = Color.Rgb 0xF8FAFC
          BadgeInk = Color.Rgb 0x0B1120 }

    /// High-contrast daylight slate palette for light terminal environments.
    let ranvierLight: TuiTheme =
        { Id = "ranvier-light"
          Name = "Ranvier Light"
          UseReverseHighlight = false
          CanvasBg = Color.Rgb 0xF8FAFC
          CanvasFg = Color.Rgb 0x0F172A
          TerminalBg = Color.Rgb 0xFFFFFF
          SurfaceBg = Color.Rgb 0xFFFFFF
          SurfaceAltBg = Color.Rgb 0xF1F5F9
          InputBg = Color.Rgb 0xE2E8F0
          FocusBg = Color.Rgb 0xBAE6FD
          PopupBg = Color.Rgb 0xFFFFFF
          Accent = Color.Rgb 0x0284C7
          Warning = Color.Rgb 0xB45309
          Success = Color.Rgb 0x15803D
          Danger = Color.Rgb 0xDC2626
          Muted = Color.Rgb 0x475569
          Dim = Color.Rgb 0x94A3B8
          Bright = Color.Rgb 0x020617
          BadgeInk = Color.Rgb 0xFFFFFF }

    /// Warm pastel dark palette based on Catppuccin Mocha.
    let catppuccinMocha: TuiTheme =
        { Id = "catppuccin-mocha"
          Name = "Catppuccin Mocha"
          UseReverseHighlight = false
          CanvasBg = Color.Rgb 0x1E1E2E
          CanvasFg = Color.Rgb 0xCDD6F4
          TerminalBg = Color.Rgb 0x11111B
          SurfaceBg = Color.Rgb 0x181825
          SurfaceAltBg = Color.Rgb 0x313244
          InputBg = Color.Rgb 0x313244
          FocusBg = Color.Rgb 0x45475A
          PopupBg = Color.Rgb 0x313244
          Accent = Color.Rgb 0x89B4FA
          Warning = Color.Rgb 0xF9E2AF
          Success = Color.Rgb 0xA6E3A1
          Danger = Color.Rgb 0xF38BA8
          Muted = Color.Rgb 0xA6ADC8
          Dim = Color.Rgb 0x6C7086
          Bright = Color.Rgb 0xF5E0DC
          BadgeInk = Color.Rgb 0x11111B }

    /// Arctic bluish-gray dark palette based on Nord.
    let nord: TuiTheme =
        { Id = "nord"
          Name = "Nord"
          UseReverseHighlight = false
          CanvasBg = Color.Rgb 0x2E3440
          CanvasFg = Color.Rgb 0xD8DEE9
          TerminalBg = Color.Rgb 0x242933
          SurfaceBg = Color.Rgb 0x3B4252
          SurfaceAltBg = Color.Rgb 0x434C5E
          InputBg = Color.Rgb 0x434C5E
          FocusBg = Color.Rgb 0x4C566A
          PopupBg = Color.Rgb 0x3B4252
          Accent = Color.Rgb 0x88C0D0
          Warning = Color.Rgb 0xEBCB8B
          Success = Color.Rgb 0xA3BE8C
          Danger = Color.Rgb 0xBF616A
          Muted = Color.Rgb 0x9AA5B8
          Dim = Color.Rgb 0x616E88
          Bright = Color.Rgb 0xECEFF4
          BadgeInk = Color.Rgb 0x2E3440 }

    /// Classic precision dark palette based on Ethan Schoonover's Solarized Dark.
    let solarizedDark: TuiTheme =
        { Id = "solarized-dark"
          Name = "Solarized Dark"
          UseReverseHighlight = false
          CanvasBg = Color.Rgb 0x002B36
          CanvasFg = Color.Rgb 0x839496
          TerminalBg = Color.Rgb 0x001F27
          SurfaceBg = Color.Rgb 0x073642
          SurfaceAltBg = Color.Rgb 0x0D4250
          InputBg = Color.Rgb 0x073642
          FocusBg = Color.Rgb 0x134E5E
          PopupBg = Color.Rgb 0x073642
          Accent = Color.Rgb 0x268BD2
          Warning = Color.Rgb 0xB58900
          Success = Color.Rgb 0x859900
          Danger = Color.Rgb 0xDC322F
          Muted = Color.Rgb 0x93A1A1
          Dim = Color.Rgb 0x586E75
          Bright = Color.Rgb 0xEEE8D5
          BadgeInk = Color.Rgb 0x002B36 }

    /// Ordered catalog of all built-in themes starting with <c>inherited</c>.
    let builtIn: TuiTheme list = [ inherited; ranvierDark; ranvierLight; catppuccinMocha; nord; solarizedDark ]

    /// Looks up a theme in <c>themes</c> by case-insensitive <c>Id</c> match.
    let tryFindById (id: string) (themes: TuiTheme list) : TuiTheme option =
        if String.IsNullOrWhiteSpace id then
            None
        else
            let trimmed = id.Trim ()
            let mutable rest = themes
            let mutable found = None

            while found.IsNone && not rest.IsEmpty do
                let candidate = rest.Head
                rest <- rest.Tail

                if String.Equals (candidate.Id, trimmed, StringComparison.OrdinalIgnoreCase) then
                    found <- Some candidate

            found

/// Persistent user preference document (<c>tui-prefs.json</c>, <c>FormatVersion = 1</c>) storing the selected theme identifier.
type TuiPrefsDoc =
    {
        /// Wire format version (<c>1</c>).
        FormatVersion: int
        /// Selected <see cref="P:Ranvier.Build.Tui.TuiTheme.Id"/>.
        ThemeId: string
    }

/// Constructors and reflection-free <c>Ranvier.Wire</c> codec for <see cref="T:Ranvier.Build.Tui.TuiPrefsDoc"/>.
[<RequireQualifiedAccess>]
module TuiPrefsDoc =
    /// Current wire format version (<c>1</c>) for <c>tui-prefs.json</c>.
    [<Literal>]
    let CurrentFormatVersion = 1

    /// Creates a version-1 <see cref="T:Ranvier.Build.Tui.TuiPrefsDoc"/> for the specified theme identifier.
    let create (themeId: string) : TuiPrefsDoc =
        if isNull themeId then
            raise (ArgumentNullException (nameof themeId))

        if String.IsNullOrWhiteSpace themeId then
            raise (ArgumentException ("ThemeId must not be empty or whitespace.", nameof themeId))

        { FormatVersion = CurrentFormatVersion; ThemeId = themeId }

    let private innerCodec: Codec<TuiPrefsDoc> =
        let encode (doc: TuiPrefsDoc) =
            Encode.object [ "formatVersion", Encode.int doc.FormatVersion; "themeId", Encode.string doc.ThemeId ]

        let decode =
            Decode.object (fun get ->
                { FormatVersion = get.Required.Field "formatVersion" Decode.int; ThemeId = get.Required.Field "themeId" Decode.string })
            |> Decode.andThen (fun doc ->
                if doc.FormatVersion <> CurrentFormatVersion then
                    Decode.fail (
                        "Unsupported TuiPrefsDoc formatVersion "
                        + doc.FormatVersion.ToString (CultureInfo.InvariantCulture)
                        + " (expected "
                        + CurrentFormatVersion.ToString (CultureInfo.InvariantCulture)
                        + ")."
                    )
                elif String.IsNullOrWhiteSpace doc.ThemeId then
                    Decode.fail "TuiPrefsDoc themeId must not be empty."
                else
                    Decode.succeed doc)

        Codec.create encode decode

    /// Bidirectional reflection-free <see cref="T:Ranvier.Wire.WireCodec`1"/> for <see cref="T:Ranvier.Build.Tui.TuiPrefsDoc"/>.
    let codec: WireCodec<TuiPrefsDoc> = WireCodec.ofCodec innerCodec
