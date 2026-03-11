/// Presentation model and formatters for GML analysis reports.
/// Introduces a typed intermediate layer between raw query results
/// (FieldAnalysis) and output (text / HTML), enabling:
///   • Same-as-default override collapsing
///   • Batch-write grouping for high-cardinality fields
///   • Ref-count index before the detail section
///   • Cleaner R/W line notation (:= for writes, "in" for reads)
///   • Self-contained HTML output with interactive filtering
module GmlAnalyzer.Report

open System
open System.Text
open System.Text.Json
open System.Text.Json.Serialization
open GmlAnalyzer.Types
open GmlAnalyzer.Analysis
open GmlAnalyzer.Fmt
open GmlAnalyzer.Query


// ════════════════════════════════════════════════════════════════════
// 1. PRESENTATION MODEL TYPES
// ════════════════════════════════════════════════════════════════════

/// A group of subclass objects that all share the same override value.
type OverrideGroup = {
    Value:            string
    Objects:          string list
    IsSameAsDefault:  bool
}

/// Presentation-ready field declaration.
type PField = {
    Name:               string
    TypeStr:            string       // "TNumber" etc., "" for TUnknown
    DefaultValue:       string       // "" if no default
    DeclaredIn:         string       // "" if same as the target object
    OverrideGroups:     OverrideGroup list
    SameAsDefaultCount: int
    DeviantCount:       int
}

/// A fully-formatted reference line.
type RefLine = {
    IsWrite:    bool
    IsExternal: bool
    CodeEntry:  string       // pretty-printed code entry
    ExprStr:    string       // ":= value" | "in context" | ""
    ReachStr:   string       // "← caller" | "with(obj)" | "" etc.
    Provenance: string list  // "↪ …" annotation lines
}

/// A group of references — either a single line or a collapsed batch.
[<RequireQualifiedAccess>]
type RefGroup =
    | Single    of RefLine
    | BatchWrite of {|
        ExprStr:     string       // ":= false"
        EventSuffix: string       // "Create_0"
        Count:       int
        Objects:     string list
        IsExternal:  bool
      |}

/// All reference groups for one field.
type FieldRefBlock = {
    FieldName:     string
    InternalCount: int
    ExternalCount: int
    Groups:        RefGroup list
}

/// Top-level presentation report.
type FieldReport = {
    TargetObject:  string
    AncestorChain: string list
    LineageCount:  int
    Fields:        PField list
    TotalRefCount: int
    /// Fields sorted by total ref count descending (index / sidebar).
    TopFields: {| Name: string; InternalCount: int; ExternalCount: int |} list
    RefBlocks: FieldRefBlock list
}


// ── Ref line construction ─────────────────────────────────────────

let private buildRefLine (ctx: AnalysisContext) (r: FieldRef) (isExt: bool) : RefLine =
    let exprStr =
        if r.IsWrite then r.WrittenExpr |> Option.map (fun e -> $":= {sanitizeStr e}") |> Option.defaultValue ""
        else            r.ReadContext  |> Option.map (fun c -> $"in {sanitizeStr c}")  |> Option.defaultValue ""
    { IsWrite    = r.IsWrite
      IsExternal = isExt
      CodeEntry  = fmtEntry r.CodeEntry
      ExprStr    = exprStr
      ReachStr   = fmtReach r.Reach isExt
      Provenance = if r.IsWrite then buildProvenance ctx r.WrittenExpr else [] }

// ── Batch grouping ────────────────────────────────────────────────

/// Minimum identical writes (same value, same event type) to collapse.
let private batchThreshold = 4

let private isBatchable (r: FieldRef) =
    r.IsWrite && r.Reach = Direct && r.WrittenExpr.IsSome && r.CodeEntry.StartsWith("gml_Object_")

let private buildRefGroups (ctx: AnalysisContext) (refs: FieldRef list) (isExt: bool) : RefGroup list =
    let batchable, nonBatch = refs |> List.partition isBatchable
    let grouped  = batchable |> List.groupBy (fun r -> r.WrittenExpr.Value, eventSuffix r.CodeEntry)
    let big, small = grouped |> List.partition (fun (_, g) -> g.Length >= batchThreshold)

    let batchGroups =
        big |> List.map (fun ((expr, evSuffix), group) ->
            let objs = group |> List.choose (fun r -> extractObjName r.CodeEntry) |> List.sort
            RefGroup.BatchWrite {| ExprStr = $":= {sanitizeStr expr}"; EventSuffix = evSuffix
                                   Count = group.Length; Objects = objs; IsExternal = isExt |})

    let singles =
        [ yield! nonBatch
          yield! small |> List.collect snd ]
        |> List.sortBy (fun r -> r.CodeEntry)
        |> List.map (fun r -> RefGroup.Single (buildRefLine ctx r isExt))

    singles @ batchGroups


// ════════════════════════════════════════════════════════════════════
// 3. TO PRESENTATION MODEL
// ════════════════════════════════════════════════════════════════════

let private buildPField (targetObj: string) (fe: FieldEntry) : PField =
    let defVal = fe.Canonical.DefaultValue
    let groups =
        fe.Overrides
        |> List.groupBy snd
        |> List.map (fun (value, pairs) ->
            { Value = value
              Objects = pairs |> List.map fst |> List.sort
              IsSameAsDefault = value = defVal })
        |> List.sortByDescending (fun g -> g.Objects.Length)
    { Name               = fe.Name
      TypeStr            = match fe.Canonical.InferredType with TUnknown -> "" | t -> string t
      DefaultValue       = defVal
      DeclaredIn         = if fe.Canonical.DeclaredIn = targetObj then "" else fe.Canonical.DeclaredIn
      OverrideGroups     = groups
      SameAsDefaultCount = groups |> List.sumBy (fun g -> if g.IsSameAsDefault     then g.Objects.Length else 0)
      DeviantCount       = groups |> List.sumBy (fun g -> if not g.IsSameAsDefault then g.Objects.Length else 0) }

let toPresentationModel (ctx: AnalysisContext) (analysis: FieldAnalysis) : FieldReport =
    let fields      = analysis.Fields |> List.map (buildPField analysis.TargetObject)
    let intByField  = analysis.InternalRefs |> List.groupBy (fun r -> r.Field) |> Map.ofList
    let extByField  = analysis.ExternalRefs |> List.groupBy (fun r -> r.Field) |> Map.ofList

    let refBlocks =
        fields |> List.choose (fun pf ->
            let int_ = intByField |> Map.tryFind pf.Name |> Option.defaultValue []
            let ext_ = extByField |> Map.tryFind pf.Name |> Option.defaultValue []
            if int_.IsEmpty && ext_.IsEmpty then None
            else
                let ig = buildRefGroups ctx (int_ |> List.sortBy (fun r -> r.CodeEntry)) false
                let eg = buildRefGroups ctx (ext_ |> List.sortBy (fun r -> r.CodeEntry)) true
                Some { FieldName     = pf.Name
                       InternalCount = int_.Length
                       ExternalCount = ext_.Length
                       Groups        = ig @ eg })

    let topFields =
        refBlocks
        |> List.map (fun b -> {| Name = b.FieldName; InternalCount = b.InternalCount; ExternalCount = b.ExternalCount |})
        |> List.sortByDescending (fun x -> x.InternalCount + x.ExternalCount)

    { TargetObject  = analysis.TargetObject
      AncestorChain = analysis.AncestorChain
      LineageCount  = analysis.LineageSet.Count
      Fields        = fields
      TotalRefCount = analysis.InternalRefs.Length + analysis.ExternalRefs.Length
      TopFields     = topFields
      RefBlocks     = refBlocks }


// ════════════════════════════════════════════════════════════════════
// 4. TEXT FORMATTER (improved)
// ════════════════════════════════════════════════════════════════════

let formatText (report: FieldReport) : string =
    let sb   = StringBuilder()
    let ln s = sb.AppendLine(s: string) |> ignore
    let blank () = sb.AppendLine("") |> ignore
    let rule t = ln $"\u2500\u2500\u2500 {t}"

    ln $"\u2550\u2550\u2550 Field Analysis: {report.TargetObject} \u2550\u2550\u2550"
    blank ()

    if report.AncestorChain.Length <= 6 then
        let chain = report.AncestorChain |> String.concat " \u2192 "
        ln $"Ancestors ({report.AncestorChain.Length}): {chain}"
    else
        ln $"Ancestors ({report.AncestorChain.Length}):"; for a in report.AncestorChain do ln $"  {a}"
    ln $"Code scope: {report.LineageCount} objects"
    blank ()

    // ── Fields (grouped by declaration source) ────────────────────
    rule $"Fields ({report.Fields.Length})"
    blank ()

    let ancestorIndex =
        report.AncestorChain |> List.mapi (fun i n -> n, i) |> Map.ofList

    let fieldsBySource =
        report.Fields
        |> List.groupBy (fun f -> if f.DeclaredIn = "" then report.TargetObject else f.DeclaredIn)
        |> List.sortBy (fun (src, _) ->
            ancestorIndex |> Map.tryFind src |> Option.defaultValue 999)

    for src, fields in fieldsBySource do
        let label =
            if src = report.TargetObject then $"Own ({fields.Length})"
            elif report.AncestorChain |> List.contains src then $"Inherited from {src} ({fields.Length})"
            else $"Implicit via {src} ({fields.Length})"
        ln $"  \u2500\u2500 {label} \u2500\u2500"
        for f in fields do
            let typeStr = if f.TypeStr      <> "" then $" : {f.TypeStr}"                   else ""
            let defStr  = if f.DefaultValue <> "" then $" = {sanitizeStr f.DefaultValue}"  else ""
            ln $"    {f.Name}{typeStr}{defStr}"
            // Show only deviant overrides inline
            for g in f.OverrideGroups do
                if not g.IsSameAsDefault then
                    for obj in g.Objects do
                        let v = if g.Value <> "" then $" = {sanitizeStr g.Value}" else ""
                        ln $"      \u21b3 {obj}{v}"
            // Summarize same-as-default in one line
            if f.SameAsDefaultCount > 0 then
                let more = if f.DeviantCount > 0 then " more" else ""
                ln $"      \u21b3 ({f.SameAsDefaultCount}{more} = default, collapsed)"
    blank ()

    // ── Ref index ────────────────────────────────────────────────────
    rule $"References ({report.TotalRefCount})"
    blank ()
    let topN = report.TopFields |> List.truncate 15
    for x in topN do
        let ext = if x.ExternalCount > 0 then $" + {x.ExternalCount} ext" else ""
        ln (sprintf "  %-32s %d%s" x.Name x.InternalCount ext)
    if report.TopFields.Length > 15 then
        ln $"  \u2026 ({report.TopFields.Length - 15} more fields)"
    blank ()

    // ── Per-field detail ─────────────────────────────────────────────
    rule "Detail"
    blank ()

    for block in report.RefBlocks do
        let cnt =
            if   block.ExternalCount = 0 then $"{block.InternalCount}"
            elif block.InternalCount = 0 then $"{block.ExternalCount} ext"
            else $"{block.InternalCount} + {block.ExternalCount} ext"
        ln $"  {block.FieldName} ({cnt}):"
        for group in block.Groups do
            match group with
            | RefGroup.Single line ->
                let pfx   = if line.IsExternal then "  > " else "    "
                let rw    = if line.IsWrite then "W" else "R"
                let expr  = if line.ExprStr  <> "" then $"  {line.ExprStr}"  else ""
                let reach = if line.ReachStr <> "" then $"  {line.ReachStr}" else ""
                ln $"{pfx}{rw}  {line.CodeEntry}{expr}{reach}"
                for pline in line.Provenance do ln $"{pfx}   {pline}"
            | RefGroup.BatchWrite b ->
                let pfx = if b.IsExternal then "  > " else "    "
                ln $"{pfx}W  ({b.Count} objects) :: {b.EventSuffix}  {b.ExprStr}"
        blank ()

    sb.ToString()


// ════════════════════════════════════════════════════════════════════
// 5. OUTPUT FORMAT ENUM + HTML FORMATTER
// ════════════════════════════════════════════════════════════════════

type OutputFormat = Text | Json | Html | Md

// ════════════════════════════════════════════════════════════════════
// HTML FORMATTER
// ════════════════════════════════════════════════════════════════════

// ── CSS (non-interpolated — contains raw { }) ─────────────────────

let private css = """
:root{--bg:#0d0d14;--bgs:#13121f;--bge:#1b1928;--bdr:#242238;--txt:#c4bba8;--mut:#6e6660;--fnt:#3a3540;--acc:#8070cc;--wc:#d0845a;--rc:#5a90cc;--xc:#a89a28;--bc:#50a060;--hov:#1e1c2e}
*{box-sizing:border-box;margin:0;padding:0}
body{background:var(--bg);color:var(--txt);font:12.5px/1.6 Consolas,Monaco,'Courier New',monospace;display:flex;height:100vh;overflow:hidden}
a{color:inherit;text-decoration:none}
a:hover{color:var(--acc)}
/* sidebar */
.sb{width:230px;min-width:230px;border-right:1px solid var(--bdr);display:flex;flex-direction:column;overflow:hidden;background:var(--bgs)}
.sb-head{padding:12px 12px 8px;border-bottom:1px solid var(--bdr)}
.sb-obj{font-size:14px;color:var(--acc);font-weight:bold;word-break:break-all}
.sb-meta{color:var(--mut);font-size:11px;margin-top:2px}
.sb-filter{padding:7px 8px;border-bottom:1px solid var(--bdr);display:flex;flex-direction:column;gap:5px}
#fsearch{background:var(--bge);border:1px solid var(--bdr);color:var(--txt);padding:4px 7px;font:inherit;font-size:11.5px;border-radius:3px;width:100%}
#fsearch:focus{outline:none;border-color:var(--acc)}
.toggles{display:flex;gap:4px}
.tog{background:var(--bge);border:1px solid var(--bdr);color:var(--mut);padding:2px 7px;font:inherit;font-size:11px;border-radius:3px;cursor:pointer;transition:all .15s}
.tog.w.active{color:var(--wc);border-color:var(--wc)}
.tog.r.active{color:var(--rc);border-color:var(--rc)}
.tog.x.active{color:var(--xc);border-color:var(--xc)}
.flist{flex:1;overflow-y:auto;padding:4px 0;list-style:none}
.fitem{display:flex;align-items:baseline;padding:2px 10px 2px 12px;gap:6px;cursor:pointer;font-size:11.5px}
.fitem:hover{background:var(--hov)}
.fitem a{flex:1;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;color:var(--txt)}
.fitem a:hover{color:var(--acc)}
.fitem .rc{color:var(--mut);font-size:10.5px;flex-shrink:0}
.fitem .xcnt{color:var(--xc);font-size:10.5px}
/* main */
.main{flex:1;overflow-y:auto;padding:16px 22px 40px}
.sec-hdr{font-size:12.5px;color:var(--mut);border-bottom:1px solid var(--bdr);padding-bottom:5px;margin:20px 0 10px;letter-spacing:.05em}
.sec-hdr:first-child{margin-top:0}
/* fields */
.field{margin-bottom:2px}
.fn{color:var(--txt)}
.ft{color:var(--mut);margin-left:4px}
.fv{color:var(--acc);margin-left:4px}
.fsrc{color:var(--fnt);margin-left:6px;font-size:11px}
.ov-list{margin-left:22px;list-style:none;font-size:11.5px}
.ov-item{color:var(--mut)}
.ov-item .on{color:var(--txt)}
.ov-same>summary{color:var(--fnt);font-size:11px;cursor:pointer;margin-left:22px;margin-top:1px;list-style:none;display:block}
.ov-same>summary:hover{color:var(--mut)}
.ov-same>summary::before{content:"\25B6  ";font-size:9px}
.ov-same[open]>summary::before{content:"\25BC  ";font-size:9px}
.ov-same-list{margin-left:38px;list-style:none;font-size:11px;color:var(--fnt);column-count:3;column-gap:10px}
/* ref index */
.ref-idx{border-collapse:collapse;font-size:11.5px;margin-bottom:16px;width:100%}
.ref-idx td,.ref-idx th{padding:2px 10px 2px 0;text-align:left;vertical-align:top}
.ref-idx th{color:var(--mut);font-weight:normal;font-size:11px;border-bottom:1px solid var(--bdr);padding-bottom:4px}
.ref-idx .fn-cell a{color:var(--txt)}
.ref-idx .fn-cell a:hover{color:var(--acc)}
.ref-idx .cnt-cell{color:var(--acc);text-align:right;font-size:11px}
.ref-idx .ext-cell{color:var(--xc);font-size:10.5px;padding-left:4px}
/* ref blocks */
.rb{margin-bottom:14px;scroll-margin-top:8px}
.rb-hdr{font-size:12px;color:var(--mut);margin-bottom:4px;display:flex;align-items:baseline;gap:8px}
.rb-hdr .rn{color:var(--txt)}
.rb-hdr .rc{font-size:11px}
/* ref lines */
.rl{display:flex;align-items:baseline;gap:5px;padding:1px 0;font-size:12px}
.rl:hover{background:var(--hov)}
.rw-b,.rr-b{width:14px;text-align:center;font-size:11px;font-weight:bold;flex-shrink:0;border-radius:2px;padding:0 1px}
.rw-b{color:var(--wc)}
.rr-b{color:var(--rc)}
.rl.ext{color:var(--mut);border-left:2px solid var(--xc);padding-left:4px}
.rl.ext .ce{color:var(--xc)}
.ce{flex:0 0 auto;max-width:55%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.expr{color:var(--acc);flex-shrink:0}
.reach{color:var(--fnt);font-size:11px;flex-shrink:0}
.prov{padding-left:22px;color:var(--fnt);font-size:11px;line-height:1.4}
/* batch groups */
.batch>summary{display:flex;align-items:baseline;gap:5px;padding:1px 0;font-size:12px;cursor:pointer;list-style:none}
.batch>summary:hover{background:var(--hov)}
.batch>summary::marker{display:none}
.batch-icon{color:var(--bc);font-size:10px;width:14px;text-align:center;flex-shrink:0}
.batch-cnt{color:var(--bc);flex-shrink:0}
.batch-ev{color:var(--mut)}
.batch-expr{color:var(--acc)}
.batch-objs{margin-left:22px;list-style:none;font-size:11px;color:var(--mut);column-count:3;column-gap:10px;padding:2px 0 4px}
/* hide toggles */
body.hide-w .rl.rw{display:none}
body.hide-w .batch.bw{display:none}
body.hide-r .rl.rr{display:none}
body.hide-x .rl.ext{display:none}
/* scrollbar */
::-webkit-scrollbar{width:6px;height:6px}
::-webkit-scrollbar-track{background:var(--bgs)}
::-webkit-scrollbar-thumb{background:var(--bdr);border-radius:3px}
::-webkit-scrollbar-thumb:hover{background:var(--mut)}
"""

// ── JS (non-interpolated) ─────────────────────────────────────────

let private js = """
(function(){
  // Filter toggles
  document.querySelectorAll('.tog').forEach(function(btn){
    btn.addEventListener('click',function(){
      var cls=this.dataset.cls;
      if(this.classList.contains('active')){
        this.classList.remove('active');
        document.body.classList.add(cls);
      } else {
        this.classList.add('active');
        document.body.classList.remove(cls);
      }
    });
  });
  // Sidebar field search
  var fsearch=document.getElementById('fsearch');
  if(fsearch){
    fsearch.addEventListener('input',function(){
      var q=this.value.toLowerCase();
      document.querySelectorAll('.fitem').forEach(function(el){
        el.style.display=(q===''||el.dataset.name.indexOf(q)>=0)?'':'none';
      });
    });
  }
})();
"""

// ── HTML element builders ─────────────────────────────────────────

let private buildSidebar (report: FieldReport) : string =
    let sb = StringBuilder()
    let a s = sb.Append(s: string) |> ignore

    a """<div class="sb">"""
    a $"""<div class="sb-head"><div class="sb-obj">{escHtml report.TargetObject}</div>"""
    a $"""<div class="sb-meta">{report.AncestorChain.Length} ancestors &middot; {report.LineageCount} objects</div></div>"""
    a """<div class="sb-filter">"""
    a """<input id="fsearch" type="text" placeholder="filter fields&hellip;">"""
    a """<div class="toggles">"""
    a """<button class="tog w active" data-cls="hide-w" title="Toggle writes">W</button>"""
    a """<button class="tog r active" data-cls="hide-r" title="Toggle reads">R</button>"""
    a """<button class="tog x active" data-cls="hide-x" title="Toggle external refs">ext</button>"""
    a """</div></div>"""
    a """<ul class="flist">"""
    for f in report.TopFields do
        let extStr =
            if f.ExternalCount > 0 then $""" <span class="xcnt">+{f.ExternalCount}</span>""" else ""
        a $"""<li class="fitem" data-name="{escHtml (f.Name.ToLower())}">"""
        a $"""<a href="#rf-{escHtml f.Name}">{escHtml f.Name}</a>"""
        a $"""<span class="rc">{f.InternalCount}{extStr}</span></li>"""
    a "</ul></div>"
    sb.ToString()

let private buildFieldsSection (report: FieldReport) : string =
    let sb = StringBuilder()
    let a s = sb.Append(s: string) |> ignore

    a $"""<h2 class="sec-hdr">Fields ({report.Fields.Length})</h2>"""
    for f in report.Fields do
        a $"""<div class="field" id="fd-{escHtml f.Name}">"""
        a $"""<span class="fn">{escHtml f.Name}</span>"""
        if f.TypeStr <> "" then
            a $""" <span class="ft">: {escHtml f.TypeStr}</span>"""
        if f.DefaultValue <> "" then
            a $""" <span class="fv">= {escHtml (sanitizeStr f.DefaultValue)}</span>"""
        if f.DeclaredIn <> "" then
            a $""" <span class="fsrc">&larr; {escHtml f.DeclaredIn}</span>"""
        // Deviant overrides
        let devGroups = f.OverrideGroups |> List.filter (fun g -> not g.IsSameAsDefault)
        if not devGroups.IsEmpty then
            a """<ul class="ov-list">"""
            for g in devGroups do
                for obj in g.Objects do
                    let v = if g.Value <> "" then $" = {escHtml (sanitizeStr g.Value)}" else ""
                    a $"""<li class="ov-item"><span class="on">&rdsh; {escHtml obj}</span>{v}</li>"""
            a "</ul>"
        // Same-as-default collapsible
        if f.SameAsDefaultCount > 0 then
            let extra = if f.DeviantCount > 0 then " more" else ""
            a $"""<details class="ov-same"><summary>{f.SameAsDefaultCount}{extra} objects = default</summary>"""
            a """<ul class="ov-same-list">"""
            for g in f.OverrideGroups do
                if g.IsSameAsDefault then
                    for obj in g.Objects do a $"<li>{escHtml obj}</li>"
            a "</ul></details>"
        a "</div>"
    sb.ToString()

let private htmlRefLine (line: RefLine) : string =
    let sb = StringBuilder()
    let a s = sb.Append(s: string) |> ignore

    let extCls = if line.IsExternal then " ext" else ""
    let rwCls  = if line.IsWrite    then "rw"   else "rr"
    a $"""<div class="rl {rwCls}{extCls}">"""
    if line.IsWrite then a """<span class="rw-b">W</span>"""
    else                 a """<span class="rr-b">R</span>"""
    a $"""<span class="ce">{escHtml line.CodeEntry}</span>"""
    if line.ExprStr <> "" then
        a $""" <span class="expr">{escHtml line.ExprStr}</span>"""
    if line.ReachStr <> "" then
        a $""" <span class="reach">{escHtml line.ReachStr}</span>"""
    a "</div>"
    if not line.Provenance.IsEmpty then
        a """<div class="prov">"""
        for p in line.Provenance do a $"{escHtml p}<br>"
        a "</div>"
    sb.ToString()

let private buildBatchGroup (b: {| ExprStr: string; EventSuffix: string; Count: int; Objects: string list; IsExternal: bool |}) : string =
    let sb = StringBuilder()
    let a s = sb.Append(s: string) |> ignore
    let extCls = if b.IsExternal then " ext" else ""
    a $"""<details class="batch bw{extCls}">"""
    a """<summary>"""
    a """<span class="batch-icon">&#9654;</span>"""
    a """<span class="rw-b">W</span>"""
    a $"""<span class="batch-cnt">({b.Count} objects)</span>"""
    a $""" <span class="batch-ev">:: {escHtml b.EventSuffix}</span>"""
    a $""" <span class="batch-expr">{escHtml b.ExprStr}</span>"""
    a "</summary>"
    a """<ul class="batch-objs">"""
    for obj in b.Objects do a $"<li>{escHtml obj}</li>"
    a "</ul></details>"
    sb.ToString()

let private buildRefsSection (report: FieldReport) : string =
    let sb = StringBuilder()
    let a s = sb.Append(s: string) |> ignore

    a $"""<h2 class="sec-hdr">References ({report.TotalRefCount})</h2>"""

    // Index table
    a """<table class="ref-idx"><thead><tr>"""
    a """<th>Field</th><th class="cnt-cell">internal</th><th class="ext-cell">ext</th>"""
    a """</tr></thead><tbody>"""
    for x in report.TopFields do
        a $"""<tr><td class="fn-cell"><a href="#rf-{escHtml x.Name}">{escHtml x.Name}</a></td>"""
        a $"""<td class="cnt-cell">{x.InternalCount}</td>"""
        let ext = if x.ExternalCount > 0 then string x.ExternalCount else ""
        a $"""<td class="ext-cell">{ext}</td></tr>"""
    a "</tbody></table>"

    // Per-field blocks
    for block in report.RefBlocks do
        let cnt =
            if   block.ExternalCount = 0 then string block.InternalCount
            elif block.InternalCount = 0 then $"{block.ExternalCount} ext"
            else $"{block.InternalCount} + {block.ExternalCount} ext"
        a $"""<div class="rb" id="rf-{escHtml block.FieldName}">"""
        a $"""<div class="rb-hdr"><span class="rn">{escHtml block.FieldName}</span> <span class="rc">({cnt})</span></div>"""
        for group in block.Groups do
            match group with
            | RefGroup.Single line    -> a (htmlRefLine line)
            | RefGroup.BatchWrite b   -> a (buildBatchGroup b)
        a "</div>"

    sb.ToString()

// ── formatHtml ────────────────────────────────────────────────────

let formatHtml (report: FieldReport) : string =
    let sidebar   = buildSidebar report
    let fields    = buildFieldsSection report
    let refs      = buildRefsSection report
    let ancestors =
        report.AncestorChain
        |> List.map escHtml
        |> String.concat " &rarr; "

    String.concat "" [
        "<!DOCTYPE html><html lang=\"en\"><head>"
        "<meta charset=\"UTF-8\">"
        "<meta name=\"viewport\" content=\"width=device-width,initial-scale=1\">"
        "<title>GML: "; escHtml report.TargetObject; "</title>"
        "<style>"; css; "</style>"
        "</head><body>"
        sidebar
        "<div class=\"main\">"
        "<p style=\"color:var(--mut);font-size:11px;margin-bottom:14px\">"
        ancestors
        "</p>"
        fields
        refs
        "</div>"
        "<script>"; js; "</script>"
        "</body></html>"
    ]
