module Docs.MenuCoverage

open System.IO
open Nacara.Theme

/// Source paths of every page referenced by a sidebar menu entry, nested sections and groups included.
let rec private entryPages (item: MenuItem) : string list =
    match item.Entry with
    | MenuEntry.MenuPage path -> [ path ]
    | MenuEntry.MenuSection (_, items) -> List.collect entryPages items
    | MenuEntry.MenuGroup (page, items) -> page :: List.collect entryPages items
    | MenuEntry.MenuLink _ -> []

/// All Markdown and literate F# source pages under contentRoot as forward-slash relative paths.
let private contentPages (contentRoot: string) : Set<string> =
    [ "*.md"; "*.fsx" ]
    |> List.collect (fun pattern ->
        Directory.GetFiles (contentRoot, pattern, SearchOption.AllDirectories)
        |> List.ofArray)
    |> List.map (fun file -> Path.GetRelativePath(contentRoot, file).Replace('\\', '/'))
    |> Set.ofList

/// Reports every page under contentRoot omitted from all menus (unless exempt) and every menu entry missing on disk.
let check (contentRoot: string) (exempt: Set<string>) (menus: Map<string, MenuItem list>) : string list =
    let pages = contentPages contentRoot

    let listed =
        menus
        |> Map.values
        |> Seq.collect (List.collect entryPages)
        |> Set.ofSeq

    [ for page in Set.difference (Set.difference pages listed) exempt do
          $"docs/content/%s{page} is in no Theme.menu in docs/Site.fs. Add it to its section menu or to unlistedPages."
      for entry in Set.difference listed pages do
          $"docs/Site.fs lists %s{entry} in a Theme.menu, but docs/content/%s{entry} does not exist." ]
