module Docs.Site

open System.IO
open System.Text.RegularExpressions
open Feliz.ViewEngine
open Nacara.Core
open Nacara.Plugins
open Nacara.Theme

let versions = [ SiteVersion.root "0.2" ]

/// Public F# API reference read from the compiled assemblies built beside docs.dll.
let apiOptions =
    let beside =
        System.Reflection.Assembly.GetExecutingAssembly().Location
        |> Path.GetDirectoryName

    { FSharpApi.defaults with
        Root = "reference"
        Title = "API reference"
        Sources =
            [ for name in [ "Ranvier.Build"; "Ranvier.Build.Recipes"; "Ranvier.Build.Tui" ] ->
                  FSharpApiSource.create (Path.Combine (beside, $"%s{name}.dll")) ] }

module Ecosystem =
    let core = "https://ranvier-org.github.io/Ranvier.NET/"
    let dag = "https://github.com/ranvier-org/Ranvier.Dag.NET"
    let persistence = "https://ranvier-org.github.io/Ranvier.Persistence.NET/"
    let terminal = "https://github.com/ranvier-org/Ranvier.Terminal.NET"
    let views = "https://ranvier-org.github.io/Ranvier.View.NET/"
    let css = "https://ranvier-org.github.io/Ranvier.Css.NET/"

let theme =
    Theme.defaults
    |> Theme.brandIcon (BrandIcon.Image "ranvier-icon.png")
    |> Theme.favIcon "ranvier-icon.png"
    |> Theme.navbar
        [ NavbarSection ("Guide", "guide", "/guide/introduction/")
          NavbarSection ("Recipes", "recipes", "/recipes/dotnet/")
          NavbarSection ("Architecture", "architecture", "/architecture/lifetimes-and-concurrency/")
          NavbarSection ("API reference", "reference", "/reference/")
          NavbarDropdown (
              "Ecosystem",
              [ NavbarDescribed ("Ranvier", "Fine-grained reactive core, signals, memos and Ranvier.Wire", Ecosystem.core)
                NavbarDescribed ("Ranvier.Dag", "Multi-core content-addressed Merkle computation graphs", Ecosystem.dag)
                NavbarDescribed ("Ranvier.Persistence", "Keyed persisted state stores and FileStateStore", Ecosystem.persistence)
                NavbarDescribed ("Ranvier.Terminal", "ConPTY / POSIX PTY subprocesses and retained terminal views", Ecosystem.terminal)
                NavbarDescribed ("Ranvier.View", "Template components, SSR, hydration and motion", Ecosystem.views)
                NavbarDescribed ("Ranvier.Css", "Typed CSS, composite utilities and static extraction", Ecosystem.css) ]
          ) ]
    |> Theme.navbarEnd
        [ NavbarDynamicWidget Search.trigger
          NavbarDynamicWidget (Versions.switcher (Versions.versions versions Versions.defaults))
          NavbarIcon ("GitHub", "https://github.com/ranvier-org/Ranvier.Build.NET", Icons.github) ]
    |> Theme.menu
        "guide"
        [ Menu.section
              "Getting started"
              [ Menu.page "guide/introduction.md"; Menu.page "guide/cli-and-commands.md"; Menu.page "guide/inputs-and-options.md" ]
          Menu.section
              "Processes and stages"
              [ Menu.page "guide/commands-and-processes.md"
                Menu.page "guide/stages-and-pipelines.md"
                Menu.page "guide/producers-and-caching.md" ]
          Menu.section
              "Inspection, TUI and wire"
              [ Menu.page "guide/inspection-and-wire.md"; Menu.page "guide/interactive-tui.md"; Menu.page "guide/walkthrough.fsx" ] ]
    |> Theme.menu
        "recipes"
        [ Menu.section "Cohort recipes" [ Menu.page "recipes/dotnet.md"; Menu.page "recipes/cohort.md"; Menu.page "recipes/shipit.md" ] ]
    |> Theme.menu
        "architecture"
        [ Menu.section
              "Internals"
              [ Menu.page "architecture/lifetimes-and-concurrency.md"
                Menu.page "architecture/tui-and-ai-bridge.md"
                Menu.page "architecture/native-aot-and-design.md" ] ]
    |> Theme.headExtra [ Html.link [ prop.rel "stylesheet"; prop.href "/Ranvier.Build/splash.css" ] ]
    |> Theme.editUrl "https://github.com/ranvier-org/Ranvier.Build.NET/edit/main/docs/content"
    |> Theme.footer (Html.p [ Html.text "Built with Nacara" ])

let reference =
    FSharpApi.collection "reference" DocFrontMatter.decoder apiOptions
    |> Collection.title _.Title
    |> Collection.layout (Theme.layout theme)

let site =
    let origin = "https://ranvier-org.github.io"
    let baseUrl = "/Ranvier.Build/"

    Site.create "Ranvier.Build"
    |> Site.baseUrl baseUrl
    |> Site.origin origin
    |> Site.output "output"
    |> Site.staticFiles "static"
    |> Markdown.register
    |> Literate.registerWith (fun options -> { options with Extensions = [ ".fsx" ] })
    |> TreeSitter.register
    |> Search.register
    |> Sitemap.register
    |> FSharpApi.register apiOptions
    // Canonical tags name the GitHub Pages origin; validate all site navigation against the local build.
    |> LinkValidator.registerWith (LinkValidator.ignoring [ "^" + Regex.Escape (origin + baseUrl) ])
    |> LightningCss.register
    |> Esbuild.register
    |> Nuglify.minifyHtml
    |> Versions.register versions
    |> GitHubPages.register
    |> Theme.register theme
    |> Site.collection (Theme.docs theme "content")
    |> Site.collection reference

/// Landing page linked directly from the navbar brand title rather than a section sidebar.
let private unlistedPages = set [ "index.md" ]

[<EntryPoint>]
let main argv =
    Directory.SetCurrentDirectory __SOURCE_DIRECTORY__

    let problems = MenuCoverage.check (Path.Combine (__SOURCE_DIRECTORY__, "content")) unlistedPages theme.Docs.Menus

    for problem in problems do
        eprintfn "menu coverage: %s" problem

    let failed = not problems.IsEmpty

    match argv with
    | [| "check-menus" |] -> if failed then 1 else 0
    | _ when failed && Array.contains "build" argv ->
        eprintfn "menu coverage: %d problem(s); stopping before site generation." problems.Length
        1
    | _ -> Nacara.run site argv
