/// GML Analyzer — Server Mode
///
/// Usage:
///   gml_analyzer server <data.win>
///
/// Starts a REPL server that keeps AST cache in memory.
/// Commands are sent via stdin; responses end with ---END---
module GmlAnalyzer.Program

[<EntryPoint>]
let main argv =
    match argv |> Array.toList with
    | "server" :: dataWin :: _ ->
        Server.run dataWin
    | _ ->
        eprintfn "GML Analyzer — Server Mode"
        eprintfn ""
        eprintfn "Usage:"
        eprintfn "  gml_analyzer server <data.win>"
        eprintfn ""
        eprintfn "Starts a REPL server that keeps the full AST cache in memory."
        eprintfn "Commands are sent via stdin; responses end with ---END---"
        eprintfn ""
        eprintfn "Available commands (once running):"
        eprintfn "  query <obj> [--depth N] [--summary] [--contracts] [--external-only]"
        eprintfn "  callers <script>"
        eprintfn "  field-writes <field>"
        eprintfn "  effective-events <obj>"
        eprintfn "  access-view <obj>"
        eprintfn "  query-global <var>"
        eprintfn "  diff-objects <obj1> <obj2>"
        eprintfn "  protocols <obj>"
        eprintfn "  event-matrix <obj>"
        eprintfn "  hybrid-verify <child> <parent>"
        eprintfn "  event-flow <obj> [--summary]"
        eprintfn "  plan-verify <parent> <writes.txt>"
        eprintfn "  ping"
        eprintfn "  help"
        1
