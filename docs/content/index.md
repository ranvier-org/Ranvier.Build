---
title: Ranvier.Build
description: >-
  Typed reflection-free CLI authoring, incremental build DAGs, interactive terminal UI, and warm AI
  socket bridging on .NET 10 and NativeAOT
layout: bare
toc: false
---

<div class="rb-splash">

<section class="rb-hero">
<div class="rb-hero__copy">
<span class="rb-hero__eyebrow"><span class="rb-hero__badge">0.2</span> .NET 10 &middot; Reflection-Free &middot; NativeAOT</span>
<h1 class="rb-hero__title">Ranvier.Build</h1>
<p class="rb-hero__lead">Typed CLI applications, content-addressed incremental build DAGs, and a responsive terminal UI with a warm AI coding-agent socket bridge.</p>
<p class="rb-hero__sub">Author plain CLI tools, cached multi-stage pipelines, and an interactive four-tab terminal workspace from one monomorphic F# computation expression &mdash; with zero reflection and NativeAOT verification.</p>
<div class="rb-hero__actions">
<a class="rb-btn rb-btn--primary" href="/Ranvier.Build/guide/introduction/">Get started &rarr;</a>
<a class="rb-btn rb-btn--secondary" href="/Ranvier.Build/guide/interactive-tui/">Interactive TUI</a>
<a class="rb-btn rb-btn--ghost" href="/Ranvier.Build/reference/">API reference</a>
</div>
</div>
<figure class="rb-terminal-frame" aria-label="Ranvier.Build.Tui interactive terminal workspace showing command tree, typed test options, and live RUNS panel">
<div class="rb-terminal-frame__bar">
<span class="rb-terminal-frame__dots" aria-hidden="true">
<span class="rb-terminal-frame__dot rb-terminal-frame__dot--red"></span>
<span class="rb-terminal-frame__dot rb-terminal-frame__dot--amber"></span>
<span class="rb-terminal-frame__dot rb-terminal-frame__dot--green"></span>
</span>
<span>dotnet run --project Build/Build.fsproj -- tui</span>
<span>Ranvier Dark</span>
</div>
<img src="/Ranvier.Build/previews/tui-overview.svg" width="1008" height="588" alt="Cell-accurate capture of Ranvier.Build.Tui displaying the build command tree, test configuration controls, an active test run, and a settled AI-bridged build run" />
<figcaption class="rb-terminal-frame__caption">Captured directly from a <code>124 &times; 32</code> headless <code>TuiSession</code> frame of <code>Ranvier.Build</code>'s own CLI (measured here: <code>TuiSession.CreateHeadless</code> SVG snapshot).</figcaption>
</figure>
</section>

<section class="rb-section" aria-labelledby="rb-capabilities">
<div class="rb-section__head">
<h2 id="rb-capabilities">Four capabilities, one coherent runtime</h2>
<p>Every CLI option, DAG producer, persistent stamp, and interactive TUI control derives from the same static command tree.</p>
</div>
<div class="rb-grid-4">
<article class="rb-card">
<span class="rb-card__tag">CLI &amp; Stages</span>
<h3>Unified CLI &amp; Build DSL</h3>
<p>Write standalone <code>ActionCommand</code> tools with custom integer exit codes alongside structured <code>StageCommand</code> pipelines, parallel stages, ConPTY / POSIX PTY streaming, and secret-redacted writers in one <code>command</code> computation expression.</p>
</article>
<article class="rb-card">
<span class="rb-card__tag">Memoization</span>
<h3>Incremental Ranvier.Dag &amp; Disk Cache</h3>
<p>Cut off downstream work early with <code>produceFirewall</code> output hashing on <code>Ranvier.Dag</code>, persist content-addressed <code>XxHash128</code> file stamps via <code>Ranvier.Persistence</code>, and inspect dry-run readiness with <code>--explain</code>.</p>
</article>
<article class="rb-card">
<span class="rb-card__tag">Ranvier.Build.Tui</span>
<h3>Interactive TUI &amp; AI Socket Bridge</h3>
<p>Add <code>tui</code> to mount schema-driven forms, live <code>--explain</code> plans, stage-filtered logs, a full-height PTY shell, <code>6</code> built-in themes (from documentation: <code>src/Ranvier.Build.Tui/Themes.fs</code>), and a Unix domain socket bridge sharing your warm <code>BuildHost</code> with AI agents.</p>
</article>
<article class="rb-card">
<span class="rb-card__tag">Zero Reflection</span>
<h3>Reflection-Free NativeAOT &amp; .Traced</h3>
<p>Compiled under <code>fsc --reflectionfree</code> with zero <code>Printf*</code> metadata references (measured here: <code>PEReader</code> test gate across all <code>3</code> library assemblies), bidirectional <code>Ranvier.Wire</code> JSON codecs, and lockstep <code>.Traced</code> twins.</p>
</article>
</div>
</section>

<section class="rb-section" aria-labelledby="rb-dsl-example">
<div class="rb-section__head">
<h2 id="rb-dsl-example">One declaration powers CLI, CI, AI JSON, and TUI</h2>
<p>Yield <code>tui</code> next to your action commands and cached stage pipelines &mdash; no duplicate UI bindings or wrapper scripts.</p>
</div>
<div class="rb-code-split">
<div>

```fsharp
open Ranvier.Build
open Ranvier.Build.Recipes
open Ranvier.Build.Tui

let lintCmd =
    command "lint" {
        description "Verify F# formatting without modifying files"
        let! target = Arg.dir "path" |> Arg.description "Directory to inspect"
        cmd $"dotnet fantomas --check {target}"
    }

let gitRevision =
    produceFirewall "git-revision" Ranvier.Dag.Hasher.string {
        return! cmd $"git rev-parse --short HEAD" |> Proc.text
    }

let packCmd =
    command "pack" {
        description "Pack libraries stamped with the current commit"

        stage "pack" {
            let! sha = gitRevision
            and! cfg = Dotnet.Opts.configuration
            captureOutput
            cmd $"dotnet pack -c {cfg} -p:SourceRevisionId={sha} -o bin"
        }
        |> Stage.cacheByFiles
            "pack-artifacts-v1"
            { Root = "."
              Include = [ "src/**/*.fs"; "src/**/*.fsproj" ]
              Exclude = [ "**/obj/**"; "**/bin/**" ] }
    }

[<EntryPoint>]
let main argv =
    runCli argv {
        cliName "tool"
        tui
        lintCmd
        packCmd
    }
```

</div>
<div class="rb-code-split__notes">
<div class="rb-note-item">
<h3><code>tool tui</code></h3>
<p>Opens <code>1 Configure</code>, <code>2 Explain</code>, <code>3 Output</code>, and <code>4 Terminal</code> with live theme switching (<code>Ctrl+T</code>) and Vim-safe <code>Esc</code> handling.</p>
</div>
<div class="rb-note-item">
<h3>Warm AI forwarding</h3>
<p>When an AI coding agent invokes <code>tool pack</code> while <code>tool tui</code> is running, execution routes into the TUI's warm <code>BuildHost</code> and returns structured <code>RunReportDoc</code> JSON on stdout.</p>
</div>
<div class="rb-note-item">
<h3>Dry-run <code>--explain</code> &amp; <code>--schema</code></h3>
<p>Inspect static command graphs, pure skip reasons, and <code>WarmMemory</code> / <code>WarmDisk</code> cache states without spawning child processes or mutating disk.</p>
</div>
</div>
</div>
</section>

<section class="rb-section" aria-labelledby="rb-packages">
<div class="rb-section__head">
<h2 id="rb-packages">Six lockstep NuGet packages</h2>
<p>Three reflection-free <code>net10.0</code> libraries paired with exact-version <code>.Traced</code> twins for reactive <code>Ranvier.Graph</code> diagnostics.</p>
</div>
<table class="rb-pkg-table">
<thead>
<tr>
<th>Package</th>
<th>Traced Twin</th>
<th>Purpose</th>
</tr>
</thead>
<tbody>
<tr>
<td><code>Ranvier.Build</code></td>
<td><code>Ranvier.Build.Traced</code></td>
<td>Core CLI (<code>command</code>, <code>cli</code>, <code>Opt</code>, <code>Arg</code>), subprocess runner (<code>cmd</code>, <code>Proc</code>), incremental <code>produce</code> / <code>produceFirewall</code> DAG rules, <code>Stage</code> DSL, disk cache, renderers, and <code>Ranvier.Wire</code> codecs.</td>
</tr>
<tr>
<td><code>Ranvier.Build.Recipes</code></td>
<td><code>Ranvier.Build.Recipes.Traced</code></td>
<td>Composable <code>.NET</code>, CRLF-safe <code>EasyBuild.ShipIt</code>, and <code>ranvier-org</code> cohort recipes (<code>Dotnet</code>, <code>Cohort</code>, <code>ShipIt</code>).</td>
</tr>
<tr>
<td><code>Ranvier.Build.Tui</code></td>
<td><code>Ranvier.Build.Tui.Traced</code></td>
<td>Interactive terminal UI (<code>tui</code>, <code>tuiWith</code>, <code>TuiSession</code>), <code>TuiTheme</code> presets, PTY shell passthrough, and Unix domain socket AI execution bridge.</td>
</tr>
</tbody>
</table>
</section>

<section class="rb-section" aria-labelledby="rb-guides">
<div class="rb-section__head">
<h2 id="rb-guides">Explore the documentation</h2>
<p>Step-by-step guides, cohort recipes, runtime lifecycle specifications, and generated F# API reference.</p>
</div>
<div class="rb-guides-grid">
<a class="rb-guide-card" href="/Ranvier.Build/guide/introduction/">
<span class="rb-guide-card__title">Installation &amp; quick start</span>
<span class="rb-guide-card__desc">Set up compiled <code>Build.fsproj</code> hosts, single-file <code>.fsx</code> scripts, NativeAOT publishing, and built-in flags.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/cli-and-commands/">
<span class="rb-guide-card__title">Commands &amp; CLI trees</span>
<span class="rb-guide-card__desc">Author <code>GroupCommand</code>, <code>ActionCommand</code>, and <code>StageCommand</code> hierarchies with custom exit codes.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/inputs-and-options/">
<span class="rb-guide-card__title">Typed inputs &amp; options</span>
<span class="rb-guide-card__desc">Monomorphic <code>Opt&lt;'T&gt;</code>, <code>Arg&lt;'T&gt;</code>, applicative <code>input { ... }</code>, and secret redaction.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/commands-and-processes/">
<span class="rb-guide-card__title">Processes &amp; output readers</span>
<span class="rb-guide-card__desc">Typed <code>cmd $"..."</code> argument holes, isolated child environments, and <code>Proc&lt;'T&gt;</code> decoders.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/stages-and-pipelines/">
<span class="rb-guide-card__title">Stages &amp; parallelism</span>
<span class="rb-guide-card__desc">Pure skip guards, <code>parallel'</code>, retries, stage vs step timeouts, and <code>finally'</code> teardown.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/producers-and-caching/">
<span class="rb-guide-card__title">Producers &amp; disk caching</span>
<span class="rb-guide-card__desc">Early-cutoff <code>produceFirewall</code> rules, diamond deduplication, and <code>FileStampSpec</code> persistence.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/inspection-and-wire/">
<span class="rb-guide-card__title">Explain, AI mode &amp; wire</span>
<span class="rb-guide-card__desc">Side-effect-free plan inspection, adaptive renderers, and <code>SchemaDoc</code> / <code>ExplainDoc</code> / <code>RunReportDoc</code> codecs.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/interactive-tui/">
<span class="rb-guide-card__title">Interactive TUI &amp; AI bridge</span>
<span class="rb-guide-card__desc">Four-tab terminal UI, keyboard shortcuts, live themes, PTY shell, and Unix domain socket forwarding.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/guide/walkthrough/">
<span class="rb-guide-card__title">Literate F# walkthrough</span>
<span class="rb-guide-card__desc">End-to-end type-checked guide combining action commands, firewall producers, caching, and <code>tui</code>.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/recipes/dotnet/">
<span class="rb-guide-card__title">Cohort &amp; ShipIt recipes</span>
<span class="rb-guide-card__desc">Ready-made <code>Dotnet</code>, <code>Cohort</code>, and CRLF-safe <code>EasyBuild.ShipIt</code> stages and commands.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/architecture/lifetimes-and-concurrency/">
<span class="rb-guide-card__title">Host &amp; stage lifecycles</span>
<span class="rb-guide-card__desc">Ownership, graph dispatcher threading, cancellation, and teardown invariants of <code>BuildHost</code>.</span>
</a>
<a class="rb-guide-card" href="/Ranvier.Build/architecture/tui-and-ai-bridge/">
<span class="rb-guide-card__title">TUI &amp; bridge architecture</span>
<span class="rb-guide-card__desc">Five-facet contracts of <code>TuiSession</code> and <code>TuiBridgeServer</code>, socket contention safety, and wire protocol.</span>
</a>
</div>
</section>

</div>
