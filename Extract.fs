/// Layer 1: Extract target-independent facts from data.win into CodeIR.
///
/// Loads data.win via UndertaleModLib, decompiles every code entry via
/// Underanalyzer's DecompileToAST(), walks each AST exactly once, and
/// collects all instance-variable accesses, call edges, with-blocks,
/// event_perform/event_perform_object calls, and field declarations.
module GmlAnalyzer.Extract

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Security.Cryptography
open System.Threading.Tasks
open UndertaleModLib
open UndertaleModLib.Decompiler
open UndertaleModLib.Models
open Underanalyzer
open Underanalyzer.Decompiler
open Underanalyzer.Decompiler.AST
open GmlAnalyzer.Types

// ── Helpers ───────────────────────────────────────────────────────

let private eventName (et: int) (sub: uint32) =
    EventAlgebra.eventName et sub

/// GML built-in variables that are *purely* read-only at the GML level and carry
/// no mod-relevant semantic when written (e.g. computed bbox dimensions).
/// These are silently excluded from FieldDecl.
///
/// NOTE: writable built-ins like sprite_index, mask_index, image_*, depth, layer,
/// visible are intentionally NOT in this set — modders care about write sites.
/// Derived from Types.builtinVars by removing writable engine vars.
let private builtinExclude =
    builtinVars
    - set [
        "sprite_index"; "mask_index"; "image_index"; "image_speed"
        "image_xscale"; "image_yscale"; "image_angle"; "image_alpha"
        "image_blend"; "image_single"
        "depth"; "layer"; "visible"
        "path_index"; "path_position"; "path_speed"; "path_scale"
        "path_orientation"; "path_endaction"
    ]

/// Provides human-readable asset names by index for each asset category.
/// Built once from data.win and passed into printExpr / inferType.
type private AssetResolver = {
    LookupObject:   int -> string option
    LookupSprite:   int -> string option
    LookupSound:    int -> string option
    LookupRoom:     int -> string option
    LookupFont:     int -> string option
    LookupScript:   int -> string option
}

/// Print an expression node to a human-readable string (for default values / WrittenExpr).
/// Uses AssetResolver to substitute asset indices with their names.
let rec private printExpr (res: AssetResolver) (expr: IExpressionNode) : string =
    let p = printExpr res
    match expr with
    | null -> "null"
    | :? BooleanNode as b -> if b.Value then "true" else "false"
    | :? Int16Node  as n -> string n.Value
    | :? Int32Node  as n -> string n.Value
    | :? Int64Node  as n -> string n.Value
    | :? DoubleNode as n -> string n.Value
    | :? StringNode as s -> $"\"{s.Value.Content}\""
    | :? AssetReferenceNode as ar ->
        let name =
            match ar.AssetType with
            | AssetType.Object   -> res.LookupObject ar.AssetId
            | AssetType.Sprite   -> res.LookupSprite ar.AssetId
            | AssetType.Sound    -> res.LookupSound  ar.AssetId
            | AssetType.Room     -> res.LookupRoom   ar.AssetId
            | AssetType.Font     -> res.LookupFont   ar.AssetId
            | AssetType.Script   -> res.LookupScript ar.AssetId
            | _                  -> None
        match name with
        | Some n -> n
        | None   -> $"{ar.AssetType}[{ar.AssetId}]"
    | :? VariableNode as v -> v.Variable.Name.Content
    | :? MacroValueNode as mv -> mv.ValueName
    | :? FunctionCallNode as f ->
        let args = f.Arguments |> Seq.map p |> String.concat ", "
        $"{f.FunctionName}({args})"
    | :? FunctionReferenceNode as fr -> $"@{fr.Function.Name.Content}"
    | :? NewObjectNode as nn ->
        let args = nn.Arguments |> Seq.map p |> String.concat ", "
        $"new {nn.FunctionName}({args})"
    | :? BinaryNode as bin ->
        let op =
            match bin.Instruction.Kind with
            | IGMInstruction.Opcode.Multiply         -> "*"
            | IGMInstruction.Opcode.Divide           -> "/"
            | IGMInstruction.Opcode.GMLDivRemainder  -> "div"
            | IGMInstruction.Opcode.GMLModulo        -> "mod"
            | IGMInstruction.Opcode.Add              -> "+"
            | IGMInstruction.Opcode.Subtract         -> "-"
            | IGMInstruction.Opcode.And              -> "&"
            | IGMInstruction.Opcode.Or               -> "|"
            | IGMInstruction.Opcode.Xor              -> "^"
            | IGMInstruction.Opcode.ShiftLeft        -> "<<"
            | IGMInstruction.Opcode.ShiftRight       -> ">>"
            | IGMInstruction.Opcode.Compare ->
                match bin.Instruction.ComparisonKind with
                | IGMInstruction.ComparisonType.LesserThan       -> "<"
                | IGMInstruction.ComparisonType.LesserEqualThan  -> "<="
                | IGMInstruction.ComparisonType.EqualTo          -> "=="
                | IGMInstruction.ComparisonType.NotEqualTo       -> "!="
                | IGMInstruction.ComparisonType.GreaterEqualThan -> ">="
                | IGMInstruction.ComparisonType.GreaterThan      -> ">"
                | _                                              -> "?"
            | _ -> "op"
        $"{p bin.Left} {op} {p bin.Right}"
    | :? UnaryNode as un -> $"!{p un.Value}"
    | :? ConditionalNode as cn -> $"{p cn.Condition} ? {p cn.True} : {p cn.False}"
    | :? ArrayInitNode as ai ->
        let elems = ai.Elements |> Seq.map p |> String.concat ", "
        $"[{elems}]"
    | _ ->
        // StackType-based fallback: avoid emitting .NET type names
        match expr.StackType with
        | IGMInstruction.DataType.String  -> "?\"\""
        | IGMInstruction.DataType.Boolean -> "?bool"
        | IGMInstruction.DataType.Double
        | IGMInstruction.DataType.Int32
        | IGMInstruction.DataType.Int64
        | IGMInstruction.DataType.Int16   -> "?0"
        | _                               -> "?"

/// Infer a semantic type from a default-value expression.
/// Asset sub-types are preserved so modders can distinguish sprite/sound/object/etc.
let private inferType (expr: IExpressionNode) : InferredType =
    match expr with
    | null -> TUnknown
    | :? BooleanNode -> TBool
    | :? StringNode  -> TString
    | :? AssetReferenceNode as ar ->
        match ar.AssetType with
        | AssetType.Object        -> TObject
        | AssetType.Sprite        -> TSprite
        | AssetType.Sound         -> TSound
        | AssetType.Room          -> TRoom
        | AssetType.Font          -> TFont
        | AssetType.Script        -> TScript
        | AssetType.Shader        -> TShader
        | AssetType.Timeline      -> TTimeline
        | AssetType.Sequence      -> TSequence
        | AssetType.AnimCurve     -> TAnimCurve
        | AssetType.ParticleSystem-> TParticleSystem
        | _                       -> TNumber   // RoomInstance / Background = numeric id
    | :? MacroValueNode as mv ->
        match mv.ValueName with
        | "noone" | "self" | "other" | "all" -> TInstance
        | "undefined" -> TUndefined
        | "true" | "false" -> TBool
        | _ ->
            // Macro StackType is reliable for numeric/bool constants
            match mv.StackType with
            | IGMInstruction.DataType.Boolean -> TBool
            | IGMInstruction.DataType.String  -> TString
            | IGMInstruction.DataType.Double
            | IGMInstruction.DataType.Int32
            | IGMInstruction.DataType.Int64
            | IGMInstruction.DataType.Int16   -> TNumber
            | _ -> TUnknown
    | :? FunctionCallNode as f ->
        match f.FunctionName with
        | "ds_map_create"  -> TDsMap
        | "ds_list_create" -> TDsList
        | "array_create"   -> TArray
        | "instance_create" | "instance_create_depth" | "instance_create_layer" -> TInstance
        | _ -> TUnknown
    | :? ArrayInitNode -> TArray
    | _ ->
        // StackType fallback covers Int16Node, Int32Node, DoubleNode, etc.
        match expr.StackType with
        | IGMInstruction.DataType.Boolean -> TBool
        | IGMInstruction.DataType.String  -> TString
        | IGMInstruction.DataType.Double
        | IGMInstruction.DataType.Int32
        | IGMInstruction.DataType.Int64
        | IGMInstruction.DataType.Int16   -> TNumber
        | _                               -> TUnknown

// ── AST Walking ───────────────────────────────────────────────────

/// Mutable accumulator for a single code entry's extracted facts.
[<AllowNullLiteral>]
type private Accumulator() =
    let varAccesses = ResizeArray<VarAccess>()
    let withBlocks = ResizeArray<WithBlock>()
    let scriptCalls = ResizeArray<ScriptCall>()
    let eventPerforms = ResizeArray<EventPerform>()
    let eventPerformObjs = ResizeArray<EventPerformObject>()
    let mutable hasEventInherited = false
    let returnExprs = ResizeArray<string>()
    let ancestorChecks = ResizeArray<string>()
    let mutable currentLine = 0
    let conditionStack = ResizeArray<string>()

    /// Current source line number (from ASTPrinter.NodeLineMap).
    member _.CurrentLine with get() = currentLine and set v = currentLine <- v

    /// Push a condition context (entering an if/while/etc. body).
    member _.PushCondition(cond: string) = conditionStack.Add(cond)
    /// Pop the innermost condition context.
    member _.PopCondition() =
        if conditionStack.Count > 0 then
            conditionStack.RemoveAt(conditionStack.Count - 1)
    /// Current innermost condition, or None if unconditional.
    member _.CurrentCondition =
        if conditionStack.Count > 0 then Some conditionStack.[conditionStack.Count - 1]
        else None

    member _.AddVar(v) = varAccesses.Add(v)
    member _.AddWith(w) = withBlocks.Add(w)
    member _.AddCall(c) = scriptCalls.Add(c)
    member _.AddEP(e) = eventPerforms.Add(e)
    member _.AddEPO(e) = eventPerformObjs.Add(e)
    member _.SetEventInherited() = hasEventInherited <- true
    member _.AddReturn(expr: string) = returnExprs.Add(expr)
    member _.AddAncestorCheck(objName: string) = ancestorChecks.Add(objName)

    member _.VarCount = varAccesses.Count

    /// After walking the RHS of an assignment, patch the last recorded write
    /// access (which was added when the LHS VariableNode was visited) with
    /// the human-readable expression string of the value being assigned.
    member _.PatchLastWriteExpr(expr: string) =
        let mutable i = varAccesses.Count - 1
        // Scan backwards because a compound assign may have inserted a read first
        while i >= 0 && not varAccesses.[i].IsWrite do
            i <- i - 1
        if i >= 0 then
            varAccesses.[i] <- { varAccesses.[i] with WrittenExpr = Some expr }

    /// Patch all read accesses added since index `fromIdx` that have no ReadContext yet.
    /// Uses the innermost context (first setter wins) so nested calls get the precise call.
    member _.PatchReadsContext(fromIdx: int, ctx: string) =
        for i in fromIdx .. varAccesses.Count - 1 do
            let va = varAccesses.[i]
            if not va.IsWrite && va.ReadContext.IsNone then
                varAccesses.[i] <- { va with ReadContext = Some ctx }

    /// Patch instance-var accesses for a ds_map handle arg with the resolved string key.
    /// Scans from `fromIdx` to current end, setting DsMapKey on any VarAccess whose Field
    /// matches the handle variable's name and has no DsMapKey yet.
    member _.PatchDsMapKey(fromIdx: int, handleField: string, key: string) =
        for i in fromIdx .. varAccesses.Count - 1 do
            let va = varAccesses.[i]
            if va.Field = handleField && va.DsMapKey.IsNone then
                varAccesses.[i] <- { va with DsMapKey = Some key }

    member _.ToCodeEntryIR(name: string) : CodeEntryIR = {
        Name = name
        VarAccesses = varAccesses |> Seq.toList
        WithBlocks = withBlocks |> Seq.toList
        ScriptCalls = scriptCalls |> Seq.toList
        EventPerforms = eventPerforms |> Seq.toList
        EventPerformObjects = eventPerformObjs |> Seq.toList
        HasEventInherited = hasEventInherited
        ReturnExprs = returnExprs |> Seq.distinct |> Seq.toList
        AncestorChecks = ancestorChecks |> Seq.distinct |> Seq.toList
    }

/// Resolve a variable's access kind and target object from its InstanceTypeNode.
let private resolveAccess
    (objIndexToName: Dictionary<int, string>)
    (varNode: VariableNode)
    (withContext: (string * bool) option)
    (callerObj: string option)
    : AccessKind * string option * bool =
    match varNode.Left with
    | :? InstanceTypeNode as instNode ->
        let instVal = int instNode.InstanceType
        if instVal >= 0 then
            match objIndexToName.TryGetValue(instVal) with
            | true, name -> DotAccess, Some name, false
            | _ -> DotAccess, None, false
        elif instVal = -1 then // Self
            match withContext with
            | Some (ctx, isInst) -> Self, Some ctx, isInst
            | None -> Self, None, false
        elif instVal = -2 then // Other: caller inside with(), no-op outside
            Other, callerObj, false
        elif instVal = -3 then All, None, false
        elif instVal = -5 then Global, None, false
        else Unknown, None, false
    | _ -> Unknown, None, false

/// Check if a variable access should be recorded (only instance-level types).
let private isInstanceAccess (varNode: VariableNode) : bool =
    match varNode.Left with
    | :? InstanceTypeNode as instNode ->
        let v = int instNode.InstanceType
        v = -1 || v = -2 || v = -3 || v = -5 || v >= 0
    | _ -> false

/// Try to resolve an expression node to an object name via asset ID, asset reference,
/// macro, integer literal, or InstanceTypeNode variable.
let private tryResolveObjectArg
    (objIndexToName: Dictionary<int, string>)
    (res: AssetResolver)
    (expr: IExpressionNode)
    : string option =
    match expr with
    | :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
        res.LookupObject ar.AssetId
    | :? MacroValueNode as mv -> Some mv.ValueName
    | :? Int16Node as n ->
        match objIndexToName.TryGetValue(int n.Value) with
        | true, name -> Some name
        | _ -> None
    | :? Int32Node as n ->
        match objIndexToName.TryGetValue(int n.Value) with
        | true, name -> Some name
        | _ -> None
    | :? VariableNode as v ->
        match v.Left with
        | :? InstanceTypeNode as inst ->
            let iv = int inst.InstanceType
            if iv >= 0 then
                match objIndexToName.TryGetValue(iv) with
                | true, name -> Some name
                | _ -> None
            else None
        | _ -> None
    | _ -> None

/// Print a macro/int expression to a human-readable event arg string.
/// Falls back to printExpr for complex/unresolvable expressions.
let private printEventArg (res: AssetResolver) (expr: IExpressionNode) : string =
    match expr with
    | :? MacroValueNode as mv -> mv.ValueName
    | :? AssetReferenceNode as ar ->
        match ar.AssetType with
        | AssetType.Object -> res.LookupObject ar.AssetId |> Option.defaultValue $"Object[{ar.AssetId}]"
        | _ -> $"{ar.AssetType}[{ar.AssetId}]"
    | :? Int16Node  as n -> string n.Value
    | :? Int32Node  as n -> string n.Value
    | :? Int64Node  as n -> string n.Value
    | :? DoubleNode as n -> string n.Value
    | _ -> printExpr res expr

/// Reflective accessor for LocalScope.FirstLocalAssignments (internal type).
/// Returns the dictionary if the node is a LocalScope, otherwise None.
let private tryGetLocalAssignments (node: obj) : Dictionary<string, AssignNode> option =
    if isNull node then None
    else
        let t = node.GetType()
        if t.Name = "LocalScope" then
            let prop = t.GetProperty("FirstLocalAssignments")
            if prop <> null then
                match prop.GetValue(node) with
                | :? Dictionary<string, AssignNode> as d -> Some d
                | _ -> None
            else None
        else None

/// DS built-in mutators: function name → argument index of the DS handle being mutated.
/// When a self/instance field is passed at that position, we synthesize an additional
/// IsWrite=true VarAccess so the mutation is visible in field-access reports.
let private dsMutators : Map<string, int> =
    Map.ofList [
        // ds_list
        "ds_list_add",         0;  "ds_list_insert",   0;  "ds_list_delete",  0
        "ds_list_set",         0;  "ds_list_sort",     0;  "ds_list_clear",   0
        "ds_list_destroy",     0
        // ds_map
        "ds_map_set",          0;  "ds_map_add",       0;  "ds_map_delete",   0
        "ds_map_replace",      0;  "ds_map_add_list",  0;  "ds_map_clear",    0
        "ds_map_destroy",      0;  "ds_map_copy",      0
        // ds_grid
        "ds_grid_set",         0;  "ds_grid_add",      0;  "ds_grid_clear",   0
        "ds_grid_destroy",     0
        // array (GML 2.3+)
        "array_push",          0;  "array_insert",     0;  "array_delete",    0
        "array_sort",          0;  "array_resize",     0
        // buffer
        "buffer_write",        0;  "buffer_fill",      0;  "buffer_poke",     0
        "buffer_delete",       0
    ]

/// DS keyed operations: function name → (handle arg index, key arg index).
/// Used to extract statically-resolvable string keys from ds_map operations.
/// Covers both readers (ds_map_find_value, ds_map_exists) and writers.
let private dsKeyedOps : Map<string, int * int> =
    Map.ofList [
        // ds_map readers (key at arg[1])
        "ds_map_find_value",   (0, 1)
        "ds_map_exists",       (0, 1)
        // ds_map writers (key at arg[1])
        "ds_map_set",          (0, 1)
        "ds_map_add",          (0, 1)
        "ds_map_replace",      (0, 1)
        "ds_map_delete",       (0, 1)
        "ds_map_add_list",     (0, 1)
        // ds_list keyed operations (index at arg[1], but usually numeric — skip)
    ]

/// DS traversal operations: function name → handle argument index.
/// These operations conceptually read ALL keys from a map (wildcard read).
/// The handle field's VarAccesses get DsMapKey = Some "*".
let private dsTraversalOps : Map<string, int> =
    Map.ofList [
        "ds_map_find_first",   0    // Start iteration over all keys
        "ds_map_find_next",    0    // Continue iteration
        "ds_map_copy",         1    // Copy all keys FROM source (arg[1])
        "ds_map_size",         0    // Reads key-count metadata
    ]

/// Try extracting a static string key from ds_map function call argument.
let private tryExtractStringKey (arg: IExpressionNode) : string option =
    match arg with
    | :? StringNode as s -> Some s.Value.Content
    | _ -> None

/// Walk an AST node, collecting facts into the accumulator.
let rec private walkAST
    (objIndexToName: Dictionary<int, string>)
    (res: AssetResolver)
    (userScriptNames: HashSet<string>)
    (factoryHints: Map<string, int>)
    (acc: Accumulator)
    (lineMap: Dictionary<IBaseASTNode, int>)
    (isAssignTarget: bool)
    (withContext: (string * bool) option)
    (callerObj: string option)
    (currentScope: Dictionary<string, AssignNode> option)
    (node: IBaseASTNode)
    : unit =

    if isNull (node :> obj) then () else

    // Update current source line if this node was recorded by ASTPrinter
    match lineMap.TryGetValue(node) with
    | true, line -> acc.CurrentLine <- line
    | _ -> ()

    let walk (n: IBaseASTNode) = walkAST objIndexToName res userScriptNames factoryHints acc lineMap false withContext callerObj currentScope n
    let walkExpr (n: IExpressionNode) = walk (n :> IBaseASTNode)
    let walkAssignExpr (n: IExpressionNode) =
        walkAST objIndexToName res userScriptNames factoryHints acc lineMap true withContext callerObj currentScope (n :> IBaseASTNode)

    match node with
    | :? WithLoopNode as wln ->
        let target = wln.Target
        let body = wln.Body

        // Resolve with target: try each concrete node kind that can carry a compile-time object.
        // Priority: AssetReferenceNode (GMS2 object literal) > MacroValueNode (macro constant)
        //         > InstanceTypeNode (direct object index) > LocalScope (var target = o_x)
        //         > reflection fallback
        let resolvedWith, assetTypeName =
            match target with
            | :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
                match res.LookupObject ar.AssetId with
                | Some name -> Some name, Some "Object"
                | None -> None, Some "Object"
            | :? AssetReferenceNode as ar ->
                // Non-object asset (room, sprite, etc.) — rare but valid with() target
                let typStr = string ar.AssetType
                let name =
                    match ar.AssetType with
                    | AssetType.Room -> res.LookupRoom ar.AssetId
                    | _             -> None
                match name with
                | Some n -> Some n, Some typStr
                | None   -> Some $"{typStr}[{ar.AssetId}]", Some typStr
            | :? MacroValueNode as mv -> Some mv.ValueName, Some "Object"
            | :? VariableNode as wv ->
                match wv.Left with
                | :? InstanceTypeNode as wi ->
                    let iv = int wi.InstanceType
                    if iv >= 0 then
                        match objIndexToName.TryGetValue(iv) with
                        | true, name -> Some name, Some "Object"
                        | _ -> None, None
                    else None, None
                | _ ->
                    // local var: try LocalScope.FirstLocalAssignments
                    let varName = wv.Variable.Name.Content
                    let resolvedFromScope =
                        match currentScope with
                        | Some dict when dict.ContainsKey(varName) ->
                            let assign = dict.[varName]
                            match assign.Value with
                            | :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
                                match res.LookupObject ar.AssetId with
                                | Some n -> Some n, Some "Object"
                                | None -> None, None
                            | :? MacroValueNode as mv -> Some mv.ValueName, Some "Object"
                            | _ -> None, None
                        | _ -> None, None
                    resolvedFromScope
            | :? FunctionCallNode as fc ->
                // Factory function: check if this is a known instance-creating function.
                // Strip GMS2 prefix for lookup: gml_Script_scr_foo → scr_foo
                let bareName =
                    if fc.FunctionName.StartsWith("gml_GlobalScript_") then fc.FunctionName.["gml_GlobalScript_".Length..]
                    elif fc.FunctionName.StartsWith("gml_Script_") then fc.FunctionName.["gml_Script_".Length..]
                    else fc.FunctionName
                let hintOpt =
                    factoryHints.TryFind bareName
                    |> Option.orElse (factoryHints.TryFind fc.FunctionName)
                match hintOpt with
                | Some objParamIdx when fc.Arguments.Count > objParamIdx ->
                    match tryResolveObjectArg objIndexToName res fc.Arguments.[objParamIdx] with
                    | Some name -> Some name, Some "Object"
                    | None -> None, None
                | _ -> None, None
            | _ ->
                let vp = target.GetType().GetProperty("Value")
                if vp <> null then
                    try
                        let v = Convert.ToInt32(vp.GetValue(target))
                        if v >= 0 then
                            match objIndexToName.TryGetValue(v) with
                            | true, name -> Some name, Some "Object"
                            | _ -> None, None
                        else None, None
                    with _ -> None, None
                else None, None

        let wb : WithBlock = {
            TargetKind = match resolvedWith with Some _ -> ResolvedObject | None -> UnresolvedExpr
            TargetName =
                match resolvedWith with
                | Some name -> name
                | None -> printExpr res target   // human-readable expression, not .NET type name
            TargetAssetType = assetTypeName
            SourceLine = acc.CurrentLine
        }
        acc.AddWith(wb)

        // Determine if this with-block targets a specific instance (factory/instance_create)
        // vs iterating all instances of an object type (direct object reference).
        let isFactory =
            match target with
            | :? FunctionCallNode -> true
            | _ -> false

        walkExpr target
        let bodyCtx =
            match resolvedWith with
            | Some name -> Some (name, isFactory)
            | None -> withContext
        walkAST objIndexToName res userScriptNames factoryHints acc lineMap false bodyCtx callerObj currentScope (body :> IBaseASTNode)

    | :? AssignNode as assign ->
        walkAssignExpr assign.Variable
        // Compound assignment: LHS is also read
        if not (isNull assign.BinaryInstruction) then
            match assign.Variable with
            | :? VariableNode as compVar when isInstanceAccess compVar ->
                let kind, targetObj, isInst = resolveAccess objIndexToName compVar withContext callerObj
                if kind <> Unknown then
                    acc.AddVar {
                        Field = compVar.Variable.Name.Content
                        IsWrite = false
                        Kind = kind
                        TargetObj = targetObj
                        IsInstanceTarget = isInst
                        WrittenExpr = None
                        ReadContext = None
                        DsMapKey = None
                        ConditionContext = acc.CurrentCondition
                        SourceLine = acc.CurrentLine
                    }
            | _ -> ()
        // Snapshot before walking RHS so we can patch all reads in it with context.
        let preRhsCount = acc.VarCount
        walkExpr assign.Value
        // Compute RHS string once; reuse for both ReadContext patch and WrittenExpr patch.
        let rhsStr = printExpr res assign.Value
        acc.PatchReadsContext(preRhsCount, rhsStr)
        // Back-fill WrittenExpr on the LHS variable access.
        match assign.Variable with
        | :? VariableNode as lhsVar when isInstanceAccess lhsVar ->
            acc.PatchLastWriteExpr(rhsStr)
        | _ -> ()

    | :? FunctionCallNode as fcn ->
        let fname = fcn.FunctionName

        if fname = "event_inherited" then
            acc.SetEventInherited()
        elif fname = "event_perform" && fcn.Arguments.Count >= 2 then
            acc.AddEP {
                EventType = printEventArg res fcn.Arguments.[0]
                EventSubtype = printEventArg res fcn.Arguments.[1]
                SourceLine = acc.CurrentLine
            }
        elif fname = "event_user" && fcn.Arguments.Count >= 1 then
            let nStr = printEventArg res fcn.Arguments.[0]
            acc.AddEP {
                EventType = "ev_other"
                EventSubtype = $"ev_user{nStr}"
                SourceLine = acc.CurrentLine
            }
        elif fname = "event_perform_object" && fcn.Arguments.Count >= 3 then
            let objArg =
                tryResolveObjectArg objIndexToName res fcn.Arguments.[0]
                |> Option.defaultValue (printExpr res fcn.Arguments.[0])
            acc.AddEPO {
                ObjectName = objArg
                EventType = printEventArg res fcn.Arguments.[1]
                EventSubtype = printEventArg res fcn.Arguments.[2]
                SourceLine = acc.CurrentLine
            }
        elif fname = "object_is_ancestor" && fcn.Arguments.Count >= 2 then
            match tryResolveObjectArg objIndexToName res fcn.Arguments.[1] with
            | Some name -> acc.AddAncestorCheck(name)
            | None -> ()
        elif fname = "variable_instance_set"
             || fname = "variable_instance_get"
             || fname = "variable_instance_exists" then
            if fcn.Arguments.Count >= 2 then
                match fcn.Arguments.[1] with
                | :? StringNode as strArg ->
                    let writtenExpr =
                        if fname = "variable_instance_set" && fcn.Arguments.Count >= 3
                        then Some (printExpr res fcn.Arguments.[2])
                        else None
                    acc.AddVar {
                        Field = strArg.Value.Content
                        IsWrite = (fname = "variable_instance_set")
                        Kind = Unknown
                        TargetObj = None
                        IsInstanceTarget = false
                        WrittenExpr = writtenExpr
                        ReadContext = None
                        DsMapKey = None
                        ConditionContext = acc.CurrentCondition
                        SourceLine = acc.CurrentLine
                    }
                | _ -> ()

        acc.AddCall { CalleeName = fname; IsUserScript = userScriptNames.Contains fname; SourceLine = acc.CurrentLine; WithTarget = withContext |> Option.map fst }

        // Snapshot before walking arguments so we can annotate all reads with this call as context.
        // PatchReadsContext uses first-setter-wins, so nested calls retain the inner (more precise) context.
        let preArgCount = acc.VarCount
        for arg in fcn.Arguments do
            walkExpr arg
        let callCtx = printExpr res (fcn :> IExpressionNode)
        acc.PatchReadsContext(preArgCount, callCtx)

        // DS mutation: if a self/instance field is the handle argument, synthesize a Write.
        // e.g. ds_map_replace(self.data, "Name", v) → extra Write on 'data'
        match dsMutators.TryFind fname with
        | Some mutArgIdx when fcn.Arguments.Count > mutArgIdx ->
            match fcn.Arguments.[mutArgIdx] with
            | :? VariableNode as mutVar when isInstanceAccess mutVar ->
                let kind, targetObj, isInst = resolveAccess objIndexToName mutVar withContext callerObj
                if kind <> Unknown then
                    let dsKey =
                        match dsKeyedOps.TryFind fname with
                        | Some (_, keyIdx) when fcn.Arguments.Count > keyIdx ->
                            tryExtractStringKey fcn.Arguments.[keyIdx]
                        | _ -> None
                    acc.AddVar {
                        Field       = mutVar.Variable.Name.Content
                        IsWrite     = true
                        Kind        = kind
                        TargetObj   = targetObj
                        IsInstanceTarget = isInst
                        WrittenExpr = Some $"via {callCtx}"
                        ReadContext = None
                        DsMapKey    = dsKey
                        ConditionContext = acc.CurrentCondition
                        SourceLine  = acc.CurrentLine
                    }
            | _ -> ()
        | _ -> ()

        // DS keyed operations: patch the handle VarAccess(es) with the resolved string key.
        // Covers both readers (ds_map_find_value) and writers (ds_map_set — already synthesized above).
        match dsKeyedOps.TryFind fname with
        | Some (handleIdx, keyIdx) when fcn.Arguments.Count > keyIdx ->
            match tryExtractStringKey fcn.Arguments.[keyIdx] with
            | Some key ->
                match fcn.Arguments.[handleIdx] with
                | :? VariableNode as handleVar when isInstanceAccess handleVar ->
                    acc.PatchDsMapKey(preArgCount, handleVar.Variable.Name.Content, key)
                | _ -> ()
            | None -> ()
        | _ -> ()

        // DS traversal: mark handle as wildcard read (DsMapKey = "*").
        // ds_map_find_first/next = iterating all keys; ds_map_copy = bulk read from source.
        match dsTraversalOps.TryFind fname with
        | Some handleIdx when fcn.Arguments.Count > handleIdx ->
            match fcn.Arguments.[handleIdx] with
            | :? VariableNode as handleVar when isInstanceAccess handleVar ->
                acc.PatchDsMapKey(preArgCount, handleVar.Variable.Name.Content, "*")
            | _ -> ()
        | _ -> ()

    | :? VariableNode as varNode ->
        if isInstanceAccess varNode then
            let kind, targetObj, isInst = resolveAccess objIndexToName varNode withContext callerObj
            if kind <> Unknown then
                // WrittenExpr / ReadContext are patched after-the-fact by the parent
                // AssignNode / FunctionCallNode handler once the full expression is available.
                acc.AddVar {
                    Field = varNode.Variable.Name.Content
                    IsWrite = isAssignTarget
                    Kind = kind
                    TargetObj = targetObj
                    IsInstanceTarget = isInst
                    WrittenExpr = None
                    ReadContext = None
                    DsMapKey = None
                    ConditionContext = acc.CurrentCondition
                    SourceLine = acc.CurrentLine
                }

    // ── Statement nodes whose condition expressions are not covered by
    //    AssignNode/FunctionCallNode patching — patch reads in the condition
    //    with the human-readable condition string as ReadContext.

    | :? IfNode as ifn ->
        let condStr =
            if not (isNull (ifn.Condition :> obj)) then
                let preCount = acc.VarCount
                walkExpr ifn.Condition
                let s = printExpr res ifn.Condition
                acc.PatchReadsContext(preCount, s)
                s
            else "(?)"
        if not (isNull ifn.TrueBlock) then
            acc.PushCondition(condStr)
            walk (ifn.TrueBlock :> IBaseASTNode)
            acc.PopCondition()
        if not (isNull ifn.ElseBlock) then
            acc.PushCondition("!" + condStr)
            walk (ifn.ElseBlock :> IBaseASTNode)
            acc.PopCondition()

    | :? WhileLoopNode as whl ->
        if not (isNull (whl.Condition :> obj)) then
            let preCount = acc.VarCount
            walkExpr whl.Condition
            acc.PatchReadsContext(preCount, printExpr res whl.Condition)
        walk (whl.Body :> IBaseASTNode)

    | :? DoUntilLoopNode as dul ->
        walk (dul.Body :> IBaseASTNode)
        if not (isNull (dul.Condition :> obj)) then
            let preCount = acc.VarCount
            walkExpr dul.Condition
            acc.PatchReadsContext(preCount, printExpr res dul.Condition)

    | :? RepeatLoopNode as rl ->
        if not (isNull (rl.TimesToRepeat :> obj)) then
            let preCount = acc.VarCount
            walkExpr rl.TimesToRepeat
            acc.PatchReadsContext(preCount, printExpr res rl.TimesToRepeat)
        walk (rl.Body :> IBaseASTNode)

    | :? ForLoopNode as fl ->
        if not (isNull (fl.Initializer :> obj)) then walk (fl.Initializer :> IBaseASTNode)
        if not (isNull (fl.Condition :> obj)) then
            let preCount = acc.VarCount
            walkExpr fl.Condition
            acc.PatchReadsContext(preCount, printExpr res fl.Condition)
        if not (isNull (fl.Incrementor :> obj)) then walk (fl.Incrementor :> IBaseASTNode)
        walk (fl.Body :> IBaseASTNode)

    | :? ReturnNode as ret ->
        if not (isNull (ret.Value :> obj)) then
            let preCount = acc.VarCount
            walkExpr ret.Value
            let retStr = printExpr res ret.Value
            acc.PatchReadsContext(preCount, retStr)
            acc.AddReturn(retStr)

    | :? SwitchNode as sw ->
        if not (isNull (sw.Expression :> obj)) then
            let preCount = acc.VarCount
            walkExpr sw.Expression
            acc.PatchReadsContext(preCount, printExpr res sw.Expression)
        walk (sw.Body :> IBaseASTNode)

    | _ ->
        for child in node.EnumerateChildren() do
            // If a child is a LocalScope (internal type), extract FirstLocalAssignments via reflection.
            let childScope =
                match tryGetLocalAssignments child with
                | Some d -> Some d
                | None -> currentScope
            walkAST objIndexToName res userScriptNames factoryHints acc lineMap false withContext callerObj childScope child

// ── Post-walk: fill WrittenExpr for VariableNode write sites ─────────────────
// walkAST visits the VariableNode (LHS) before the AssignNode's RHS is available.
// We fix this up by re-visiting accesses and matching them to the assign context.
// Rather than restructuring the recursive walk, we handle this inside AssignNode:
// when isAssignTarget=true arrives at VariableNode, we annotate directly.
// The current code sets WrittenExpr=None in VariableNode; the AssignNode branch
// must overwrite the last-added entry after walking the RHS. We do this below.

// ══════════════════════════════════════════════════════════════════
// ── Slim accumulator + walker (server mode) ──────────────────────
// ══════════════════════════════════════════════════════════════════
// AccumulatorSlim + walkASTSlim omit the printExpr-derived fields
// (WrittenExpr, ReadContext, ConditionContext, ReturnExprs) since
// the server mode keeps the AST cache and can print on demand.

/// Slim accumulator — drops conditionStack, returnExprs, PatchLastWriteExpr, PatchReadsContext.
[<AllowNullLiteral>]
type private AccumulatorSlim() =
    let varAccesses = ResizeArray<VarAccessSlim>()
    let withBlocks = ResizeArray<WithBlock>()
    let scriptCalls = ResizeArray<ScriptCall>()
    let eventPerforms = ResizeArray<EventPerform>()
    let eventPerformObjs = ResizeArray<EventPerformObject>()
    let mutable hasEventInherited = false
    let ancestorChecks = ResizeArray<string>()
    let mutable currentLine = 0

    member _.CurrentLine with get() = currentLine and set v = currentLine <- v

    member _.AddVar(v: VarAccessSlim) = varAccesses.Add(v)
    member _.AddWith(w) = withBlocks.Add(w)
    member _.AddCall(c) = scriptCalls.Add(c)
    member _.AddEP(e) = eventPerforms.Add(e)
    member _.AddEPO(e) = eventPerformObjs.Add(e)
    member _.SetEventInherited() = hasEventInherited <- true
    member _.AddAncestorCheck(objName: string) = ancestorChecks.Add(objName)

    member _.VarCount = varAccesses.Count

    /// Patch instance-var accesses for a ds_map handle arg with the resolved string key.
    member _.PatchDsMapKey(fromIdx: int, handleField: string, key: string) =
        for i in fromIdx .. varAccesses.Count - 1 do
            let va = varAccesses.[i]
            if va.Field = handleField && va.DsMapKey.IsNone then
                varAccesses.[i] <- { va with DsMapKey = Some key }

    member _.ToCodeEntrySlim(name: string) : CodeEntrySlim = {
        Name = name
        VarAccesses = varAccesses |> Seq.toList
        WithBlocks = withBlocks |> Seq.toList
        ScriptCalls = scriptCalls |> Seq.toList
        EventPerforms = eventPerforms |> Seq.toList
        EventPerformObjects = eventPerformObjs |> Seq.toList
        HasEventInherited = hasEventInherited
        AncestorChecks = ancestorChecks |> Seq.distinct |> Seq.toList
    }

/// Slim walker — identical traversal logic to walkAST but:
/// - Emits VarAccessSlim (no WrittenExpr/ReadContext/ConditionContext)
/// - Skips PatchLastWriteExpr / PatchReadsContext
/// - Skips condition context push/pop
/// - Skips ReturnExprs collection
/// - Only calls printExpr for WithBlock.TargetName fallback and EventPerformObject.ObjectName fallback
let rec private walkASTSlim
    (objIndexToName: Dictionary<int, string>)
    (res: AssetResolver)
    (userScriptNames: HashSet<string>)
    (factoryHints: Map<string, int>)
    (acc: AccumulatorSlim)
    (lineMap: Dictionary<IBaseASTNode, int>)
    (isAssignTarget: bool)
    (withContext: (string * bool) option)
    (callerObj: string option)
    (currentScope: Dictionary<string, AssignNode> option)
    (node: IBaseASTNode)
    : unit =

    if isNull (node :> obj) then () else

    match lineMap.TryGetValue(node) with
    | true, line -> acc.CurrentLine <- line
    | _ -> ()

    let walk (n: IBaseASTNode) = walkASTSlim objIndexToName res userScriptNames factoryHints acc lineMap false withContext callerObj currentScope n
    let walkExpr (n: IExpressionNode) = walk (n :> IBaseASTNode)
    let walkAssignExpr (n: IExpressionNode) =
        walkASTSlim objIndexToName res userScriptNames factoryHints acc lineMap true withContext callerObj currentScope (n :> IBaseASTNode)

    match node with
    | :? WithLoopNode as wln ->
        let target = wln.Target
        let body = wln.Body

        let resolvedWith, assetTypeName =
            match target with
            | :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
                match res.LookupObject ar.AssetId with
                | Some name -> Some name, Some "Object"
                | None -> None, Some "Object"
            | :? AssetReferenceNode as ar ->
                let typStr = string ar.AssetType
                let name =
                    match ar.AssetType with
                    | AssetType.Room -> res.LookupRoom ar.AssetId
                    | _             -> None
                match name with
                | Some n -> Some n, Some typStr
                | None   -> Some $"{typStr}[{ar.AssetId}]", Some typStr
            | :? MacroValueNode as mv -> Some mv.ValueName, Some "Object"
            | :? VariableNode as wv ->
                match wv.Left with
                | :? InstanceTypeNode as wi ->
                    let iv = int wi.InstanceType
                    if iv >= 0 then
                        match objIndexToName.TryGetValue(iv) with
                        | true, name -> Some name, Some "Object"
                        | _ -> None, None
                    else None, None
                | _ ->
                    let varName = wv.Variable.Name.Content
                    match currentScope with
                    | Some dict when dict.ContainsKey(varName) ->
                        let assign = dict.[varName]
                        match assign.Value with
                        | :? AssetReferenceNode as ar when ar.AssetType = AssetType.Object ->
                            match res.LookupObject ar.AssetId with
                            | Some n -> Some n, Some "Object"
                            | None -> None, None
                        | :? MacroValueNode as mv -> Some mv.ValueName, Some "Object"
                        | _ -> None, None
                    | _ -> None, None
            | :? FunctionCallNode as fc ->
                let bareName =
                    if fc.FunctionName.StartsWith("gml_GlobalScript_") then fc.FunctionName.["gml_GlobalScript_".Length..]
                    elif fc.FunctionName.StartsWith("gml_Script_") then fc.FunctionName.["gml_Script_".Length..]
                    else fc.FunctionName
                let hintOpt =
                    factoryHints.TryFind bareName
                    |> Option.orElse (factoryHints.TryFind fc.FunctionName)
                match hintOpt with
                | Some objParamIdx when fc.Arguments.Count > objParamIdx ->
                    match tryResolveObjectArg objIndexToName res fc.Arguments.[objParamIdx] with
                    | Some name -> Some name, Some "Object"
                    | None -> None, None
                | _ -> None, None
            | _ ->
                let vp = target.GetType().GetProperty("Value")
                if vp <> null then
                    try
                        let v = Convert.ToInt32(vp.GetValue(target))
                        if v >= 0 then
                            match objIndexToName.TryGetValue(v) with
                            | true, name -> Some name, Some "Object"
                            | _ -> None, None
                        else None, None
                    with _ -> None, None
                else None, None

        let wb : WithBlock = {
            TargetKind = match resolvedWith with Some _ -> ResolvedObject | None -> UnresolvedExpr
            TargetName =
                match resolvedWith with
                | Some name -> name
                | None -> printExpr res target
            TargetAssetType = assetTypeName
            SourceLine = acc.CurrentLine
        }
        acc.AddWith(wb)

        let isFactory =
            match target with
            | :? FunctionCallNode -> true
            | _ -> false

        walkExpr target
        let bodyCtx =
            match resolvedWith with
            | Some name -> Some (name, isFactory)
            | None -> withContext
        walkASTSlim objIndexToName res userScriptNames factoryHints acc lineMap false bodyCtx callerObj currentScope (body :> IBaseASTNode)

    | :? AssignNode as assign ->
        walkAssignExpr assign.Variable
        // Compound assignment: LHS is also read
        if not (isNull assign.BinaryInstruction) then
            match assign.Variable with
            | :? VariableNode as compVar when isInstanceAccess compVar ->
                let kind, targetObj, isInst = resolveAccess objIndexToName compVar withContext callerObj
                if kind <> Unknown then
                    acc.AddVar {
                        Field = compVar.Variable.Name.Content
                        IsWrite = false
                        Kind = kind
                        TargetObj = targetObj
                        IsInstanceTarget = isInst
                        DsMapKey = None
                        SourceLine = acc.CurrentLine
                    }
            | _ -> ()
        // Walk RHS (no PatchReadsContext / PatchLastWriteExpr)
        walkExpr assign.Value

    | :? FunctionCallNode as fcn ->
        let fname = fcn.FunctionName

        if fname = "event_inherited" then
            acc.SetEventInherited()
        elif fname = "event_perform" && fcn.Arguments.Count >= 2 then
            acc.AddEP {
                EventType = printEventArg res fcn.Arguments.[0]
                EventSubtype = printEventArg res fcn.Arguments.[1]
                SourceLine = acc.CurrentLine
            }
        elif fname = "event_user" && fcn.Arguments.Count >= 1 then
            let nStr = printEventArg res fcn.Arguments.[0]
            acc.AddEP {
                EventType = "ev_other"
                EventSubtype = $"ev_user{nStr}"
                SourceLine = acc.CurrentLine
            }
        elif fname = "event_perform_object" && fcn.Arguments.Count >= 3 then
            let objArg =
                tryResolveObjectArg objIndexToName res fcn.Arguments.[0]
                |> Option.defaultValue (printExpr res fcn.Arguments.[0])
            acc.AddEPO {
                ObjectName = objArg
                EventType = printEventArg res fcn.Arguments.[1]
                EventSubtype = printEventArg res fcn.Arguments.[2]
                SourceLine = acc.CurrentLine
            }
        elif fname = "object_is_ancestor" && fcn.Arguments.Count >= 2 then
            match tryResolveObjectArg objIndexToName res fcn.Arguments.[1] with
            | Some name -> acc.AddAncestorCheck(name)
            | None -> ()
        elif fname = "variable_instance_set"
             || fname = "variable_instance_get"
             || fname = "variable_instance_exists" then
            if fcn.Arguments.Count >= 2 then
                match fcn.Arguments.[1] with
                | :? StringNode as strArg ->
                    acc.AddVar {
                        Field = strArg.Value.Content
                        IsWrite = (fname = "variable_instance_set")
                        Kind = Unknown
                        TargetObj = None
                        IsInstanceTarget = false
                        DsMapKey = None
                        SourceLine = acc.CurrentLine
                    }
                | _ -> ()

        acc.AddCall { CalleeName = fname; IsUserScript = userScriptNames.Contains fname; SourceLine = acc.CurrentLine; WithTarget = withContext |> Option.map fst }

        let preArgCount = acc.VarCount
        for arg in fcn.Arguments do
            walkExpr arg
        // No PatchReadsContext in slim mode

        // DS mutation: synthesize a Write
        match dsMutators.TryFind fname with
        | Some mutArgIdx when fcn.Arguments.Count > mutArgIdx ->
            match fcn.Arguments.[mutArgIdx] with
            | :? VariableNode as mutVar when isInstanceAccess mutVar ->
                let kind, targetObj, isInst = resolveAccess objIndexToName mutVar withContext callerObj
                if kind <> Unknown then
                    let dsKey =
                        match dsKeyedOps.TryFind fname with
                        | Some (_, keyIdx) when fcn.Arguments.Count > keyIdx ->
                            tryExtractStringKey fcn.Arguments.[keyIdx]
                        | _ -> None
                    acc.AddVar {
                        Field       = mutVar.Variable.Name.Content
                        IsWrite     = true
                        Kind        = kind
                        TargetObj   = targetObj
                        IsInstanceTarget = isInst
                        DsMapKey    = dsKey
                        SourceLine  = acc.CurrentLine
                    }
            | _ -> ()
        | _ -> ()

        // DS keyed operations: patch the handle VarAccess with resolved string key
        match dsKeyedOps.TryFind fname with
        | Some (handleIdx, keyIdx) when fcn.Arguments.Count > keyIdx ->
            match tryExtractStringKey fcn.Arguments.[keyIdx] with
            | Some key ->
                match fcn.Arguments.[handleIdx] with
                | :? VariableNode as handleVar when isInstanceAccess handleVar ->
                    acc.PatchDsMapKey(preArgCount, handleVar.Variable.Name.Content, key)
                | _ -> ()
            | None -> ()
        | _ -> ()

        // DS traversal: mark handle as wildcard read (DsMapKey = "*")
        match dsTraversalOps.TryFind fname with
        | Some handleIdx when fcn.Arguments.Count > handleIdx ->
            match fcn.Arguments.[handleIdx] with
            | :? VariableNode as handleVar when isInstanceAccess handleVar ->
                acc.PatchDsMapKey(preArgCount, handleVar.Variable.Name.Content, "*")
            | _ -> ()
        | _ -> ()

    | :? VariableNode as varNode ->
        if isInstanceAccess varNode then
            let kind, targetObj, isInst = resolveAccess objIndexToName varNode withContext callerObj
            if kind <> Unknown then
                acc.AddVar {
                    Field = varNode.Variable.Name.Content
                    IsWrite = isAssignTarget
                    Kind = kind
                    TargetObj = targetObj
                    IsInstanceTarget = isInst
                    DsMapKey = None
                    SourceLine = acc.CurrentLine
                }

    // ── Statement nodes: walk children, no condition context tracking ──

    | :? IfNode as ifn ->
        if not (isNull (ifn.Condition :> obj)) then
            walkExpr ifn.Condition
        if not (isNull ifn.TrueBlock) then
            walk (ifn.TrueBlock :> IBaseASTNode)
        if not (isNull ifn.ElseBlock) then
            walk (ifn.ElseBlock :> IBaseASTNode)

    | :? WhileLoopNode as whl ->
        if not (isNull (whl.Condition :> obj)) then
            walkExpr whl.Condition
        walk (whl.Body :> IBaseASTNode)

    | :? DoUntilLoopNode as dul ->
        walk (dul.Body :> IBaseASTNode)
        if not (isNull (dul.Condition :> obj)) then
            walkExpr dul.Condition

    | :? RepeatLoopNode as rl ->
        if not (isNull (rl.TimesToRepeat :> obj)) then
            walkExpr rl.TimesToRepeat
        walk (rl.Body :> IBaseASTNode)

    | :? ForLoopNode as fl ->
        if not (isNull (fl.Initializer :> obj)) then walk (fl.Initializer :> IBaseASTNode)
        if not (isNull (fl.Condition :> obj)) then walkExpr fl.Condition
        if not (isNull (fl.Incrementor :> obj)) then walk (fl.Incrementor :> IBaseASTNode)
        walk (fl.Body :> IBaseASTNode)

    | :? ReturnNode as ret ->
        if not (isNull (ret.Value :> obj)) then
            walkExpr ret.Value
        // No ReturnExprs collection in slim mode

    | :? SwitchNode as sw ->
        if not (isNull (sw.Expression :> obj)) then
            walkExpr sw.Expression
        walk (sw.Body :> IBaseASTNode)

    | _ ->
        for child in node.EnumerateChildren() do
            let childScope =
                match tryGetLocalAssignments child with
                | Some d -> Some d
                | None -> currentScope
            walkASTSlim objIndexToName res userScriptNames factoryHints acc lineMap false withContext callerObj childScope child

// ── Field extraction from Create events ───────────────────────────

/// Extract field declarations from a block (and nested if-blocks).
let rec private extractFields
    (res: AssetResolver)
    (objName: string)
    (evtName: string)
    (isCreate: bool)
    (fields: Dictionary<string, FieldDecl>)
    (blk: BlockNode)
    : unit =
    for stmt in blk.Children do
        match stmt with
        | :? IfNode as ifn ->
            if not (isNull ifn.TrueBlock) then
                extractFields res objName evtName isCreate fields ifn.TrueBlock
            if not (isNull ifn.ElseBlock) then
                extractFields res objName evtName isCreate fields ifn.ElseBlock
        | :? AssignNode as assign ->
            match assign.Variable with
            | :? VariableNode as varNode when
                not assign.DeclareLocalVar
                && (varNode.Left :? InstanceTypeNode) ->
                let name = varNode.Variable.Name.Content
                if not (builtinExclude.Contains name) && not (name.StartsWith("__")) then
                    if not (fields.ContainsKey name) then
                        fields.[name] <- {
                            Name = name
                            DeclaredIn = objName
                            DeclaredEvent = evtName
                            DefaultValue = if isCreate then printExpr res assign.Value else ""
                            InferredType = if isCreate then inferType assign.Value else TUnknown
                        }
                    elif isCreate && fields.[name].DefaultValue = "" then
                        fields.[name] <- {
                            fields.[name] with
                                DeclaredIn = objName
                                DeclaredEvent = evtName
                                DefaultValue = printExpr res assign.Value
                                InferredType = inferType assign.Value
                        }
            | _ -> ()
        | _ -> ()

// ── Main extraction ───────────────────────────────────────────────

/// Load data.win and extract the complete CodeIR.
let extractFromDataWin (dataWinPath: string) (factoryHints: Map<string, int>) (dumpGmlDir: string option) (progress: string -> unit) : CodeIR =
    // ── Load data.win ─────────────────────────────────────────────
    progress "Loading data.win..."
    let data =
        use stream = File.OpenRead(dataWinPath)
        UndertaleIO.Read(
            stream,
            UndertaleReader.WarningHandlerDelegate(fun _ _ -> ()),
            UndertaleReader.MessageHandlerDelegate(fun _ -> ()),
            false
        )

    progress $"Loaded: {data.Code.Count} code entries, {data.GameObjects.Count} objects"

    // ── Compute hash for cache invalidation ───────────────────────
    let dataHash =
        use stream = File.OpenRead(dataWinPath)
        use sha = SHA256.Create()
        sha.ComputeHash(stream)
        |> Array.map (fun b -> b.ToString("x2"))
        |> String.concat ""
        |> fun s -> s.[..15]

    // ── Object hierarchy ──────────────────────────────────────────
    progress "Building object hierarchy..."
    let objIndexToName = Dictionary<int, string>()
    let objects = ResizeArray<ObjectInfo>()

    for i in 0 .. data.GameObjects.Count - 1 do
        let obj = data.GameObjects.[i]
        objIndexToName.[i] <- obj.Name.Content

    let childrenMap = Dictionary<string, ResizeArray<string>>()
    for obj in data.GameObjects do
        let name = obj.Name.Content
        if not (isNull obj.ParentId) then
            let pName = obj.ParentId.Name.Content
            if not (childrenMap.ContainsKey pName) then
                childrenMap.[pName] <- ResizeArray()
            childrenMap.[pName].Add(name)

    for i in 0 .. data.GameObjects.Count - 1 do
        let obj = data.GameObjects.[i]
        let name = obj.Name.Content
        objects.Add {
            Name = name
            Index = i
            Parent =
                if not (isNull obj.ParentId) then Some (obj.ParentId.Name.Content)
                else None
            Children =
                match childrenMap.TryGetValue(name) with
                | true, ch -> ch |> Seq.toList
                | _ -> []
        }

    progress $"  {objects.Count} objects"

    // ── Asset resolver ──────────────────────────────────────────────
    progress "Building asset resolver..."
    let inline makeNameLookup (list: System.Collections.Generic.IList<'T>) (getName: 'T -> string) =
        fun (i: int) ->
            if i >= 0 && i < list.Count then Some (getName list.[i])
            else None
    let res : AssetResolver = {
        LookupObject = fun i ->
            if i >= 0 && i < data.GameObjects.Count then
                Some data.GameObjects.[i].Name.Content
            else None
        LookupSprite = makeNameLookup data.Sprites (fun s -> s.Name.Content)
        LookupSound  = makeNameLookup data.Sounds  (fun s -> s.Name.Content)
        LookupRoom   = makeNameLookup data.Rooms   (fun r -> r.Name.Content)
        LookupFont   = makeNameLookup data.Fonts   (fun f -> f.Name.Content)
        LookupScript = makeNameLookup data.Scripts (fun s -> s.Name.Content)
    }

    // ── Object → code entry mapping ───────────────────────────────
    progress "Mapping objects to code entries..."
    let objectCodeMaps = ResizeArray<ObjectCodeMap>()

    for obj in data.GameObjects do
        let entries = ResizeArray<EventEntry>()
        for evtIdx in 0 .. obj.Events.Count - 1 do
            for evt in obj.Events.[evtIdx] do
                let eName = eventName evtIdx evt.EventSubtype
                for action in evt.Actions do
                    if not (isNull action.CodeId) then
                        entries.Add {
                            EventName = eName
                            CodeEntryName = action.CodeId.Name.Content
                        }
        if entries.Count > 0 then
            objectCodeMaps.Add {
                ObjectName = obj.Name.Content
                Events = entries |> Seq.toList
            }

    // ── Decompiler context ────────────────────────────────────────
    let globalCtx = GlobalDecompileContext(data)
    let decompSettings = DecompileSettings()
    // ── User script name set (for IsUserScript flag on ScriptCall) ────────────
    // A callee is "user" if there is a matching code entry in data.Code.
    // GML built-ins have no code entry; user scripts/functions do.
    let userScriptNames =
        data.Code
        |> Seq.map (fun c ->
            // Code entries are named like gml_GlobalScript_foo or gml_Script_foo.
            // Callers use bare name "foo", so we expose both forms.
            let full = c.Name.Content
            let bare =
                if full.StartsWith("gml_GlobalScript_") then full.["gml_GlobalScript_".Length..]
                elif full.StartsWith("gml_Script_") then full.["gml_Script_".Length..]
                else full
            [| full; bare |])
        |> Seq.concat
        |> HashSet
    // ── Field declarations ────────────────────────────────────────
    progress "Extracting field declarations..."
    let allFields = Dictionary<string, Dictionary<string, FieldDecl>>()

    for objCodeMap in objectCodeMaps do
        let objName = objCodeMap.ObjectName
        for entry in objCodeMap.Events do
            let isCreate =
                entry.EventName.StartsWith("Create")
                || entry.EventName.StartsWith("PreCreate")
            let code = data.Code |> Seq.find (fun c -> c.Name.Content = entry.CodeEntryName)
            try
                let ctx = DecompileContext(globalCtx, code, decompSettings)
                let ast = ctx.DecompileToAST()
                match ast with
                | :? BlockNode as blk ->
                    if not (allFields.ContainsKey objName) then
                        allFields.[objName] <- Dictionary()
                    extractFields res objName entry.EventName isCreate allFields.[objName] blk
                | _ -> ()
            with _ -> ()

    let fieldDecls =
        allFields
        |> Seq.collect (fun kv -> kv.Value.Values)
        |> Seq.toList

    progress $"  {fieldDecls.Length} field declarations across {allFields.Count} objects"

    // ── AST walk: extract all facts from every code entry ─────────
    progress "Walking all code entry ASTs..."
    // Include child entries (GMS2 function bodies defined with the `function` keyword
    // are stored as child code entries).  Each entry is keyed by its own name so the
    // BFS call-chain lookup in Query.fs can resolve them directly.
    let codeEntries = data.Code |> Seq.toArray
    progress $"  {codeEntries.Length} code entries to process"

    // Build code-entry-name → owner-object-name mapping for caller resolution.
    let codeToObject = Dictionary<string, string>()
    for ocm in objectCodeMaps do
        for ev in ocm.Events do
            codeToObject.[ev.CodeEntryName] <- ocm.ObjectName

    // ── GML dump setup ─────────────────────────────────────────────
    let maxFilenameLen = 200
    let safeFilename (name: string) =
        let baseName =
            if name.Length > maxFilenameLen then
                let hash = abs(name.GetHashCode()).ToString("X8")
                name.[.. maxFilenameLen - 10] + "_" + hash
            else name
        baseName + ".gml"

    match dumpGmlDir with
    | Some dir ->
        Directory.CreateDirectory(dir) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "Duplicates")) |> ignore
        Directory.CreateDirectory(Path.Combine(dir, "Failed")) |> ignore
        progress $"  GML dump enabled → {dir}"
    | None -> ()

    let dumpManifest = ConcurrentBag<string>()
    let dumpErrors = ConcurrentBag<string>()
    let mutable dumpSuccess = 0
    let mutable dumpFailed = 0

    let results = ConcurrentBag<CodeEntryIR>()
    let mutable progressCount = 0

    Parallel.ForEach(
        codeEntries,
        ParallelOptions(MaxDegreeOfParallelism = Environment.ProcessorCount),
        fun (code: UndertaleCode) ->
            let name = code.Name.Content
            let isChild = not (isNull code.ParentEntry)
            try
                let ctx = DecompileContext(globalCtx, code, decompSettings)
                let ast = ctx.DecompileToAST()

                // Print AST to populate per-statement line number map
                let printer = ASTPrinter(ctx)
                ast.Print(printer)
                let lineMap = printer.NodeLineMap

                // ── IR extraction (always) ────────────────────────
                let acc = Accumulator()
                let callerObj =
                    match codeToObject.TryGetValue(name) with
                    | true, n -> Some n
                    | _ -> None
                walkAST objIndexToName res userScriptNames factoryHints acc lineMap false (None: (string * bool) option) callerObj None (ast :> IBaseASTNode)
                let ir = acc.ToCodeEntryIR(name)
                if ir.VarAccesses.Length > 0
                   || ir.WithBlocks.Length > 0
                   || ir.ScriptCalls.Length > 0
                   || ir.EventPerforms.Length > 0
                   || ir.EventPerformObjects.Length > 0
                   || ir.HasEventInherited
                   || ir.ReturnExprs.Length > 0 then
                    results.Add(ir)

                // ── GML dump (reuse printer output) ───────────────
                match dumpGmlDir with
                | Some dir ->
                    let sourceText = printer.OutputString
                    let filename = safeFilename name
                    let subDir = if isChild then "Duplicates" else ""
                    let path = Path.Combine(dir, subDir, filename)
                    File.WriteAllText(path, sourceText, System.Text.Encoding.UTF8)
                    let relName = if isChild then Path.Combine("Duplicates", filename) else filename
                    dumpManifest.Add($"{name}\t{relName}")
                    System.Threading.Interlocked.Increment(&dumpSuccess) |> ignore
                | None -> ()
            with ex ->
                // ── GML dump failure fallback ─────────────────────
                match dumpGmlDir with
                | Some dir when not isChild ->
                    dumpErrors.Add($"{name}: {ex.Message}")
                    System.Threading.Interlocked.Increment(&dumpFailed) |> ignore
                    let filename = safeFilename name
                    let failedPath = Path.Combine(dir, "Failed", filename)
                    try
                        let sb = System.Text.StringBuilder()
                        sb.AppendLine("/*") |> ignore
                        sb.AppendLine("DECOMPILER FAILED!") |> ignore
                        sb.AppendLine("") |> ignore
                        sb.AppendLine(ex.ToString()) |> ignore
                        sb.AppendLine("*/") |> ignore
                        sb.AppendLine("") |> ignore
                        sb.AppendLine("// === DISASSEMBLY FALLBACK ===") |> ignore
                        try
                            let locals = if isNull data.CodeLocals then null else data.CodeLocals.For(code)
                            sb.AppendLine(code.Disassemble(data.Variables, locals)) |> ignore
                        with disEx ->
                            sb.AppendLine($"// DISASSEMBLY ALSO FAILED: {disEx.Message}") |> ignore
                        File.WriteAllText(failedPath, sb.ToString(), System.Text.Encoding.UTF8)
                    with _ -> ()
                | Some _ ->
                    dumpErrors.Add($"[dup] {name}: {ex.Message}")
                    System.Threading.Interlocked.Increment(&dumpFailed) |> ignore
                | None -> ()

            let p = System.Threading.Interlocked.Increment(&progressCount)
            if p % 2000 = 0 then
                progress $"  {p}/{codeEntries.Length}"
    ) |> ignore

    progress $"  Done: {results.Count} code entries with data"

    // ── Write dump manifest & errors ──────────────────────────────
    match dumpGmlDir with
    | Some dir ->
        let sorted = dumpManifest |> Seq.sort |> Seq.toArray
        let manifestPath = Path.Combine(dir, "_manifest.tsv")
        File.WriteAllText(
            manifestPath,
            "original_name\tfilename\n" + String.Join("\n", sorted),
            System.Text.Encoding.UTF8)
        let errors = dumpErrors |> Seq.sort |> Seq.toArray
        if errors.Length > 0 then
            let errorPath = Path.Combine(dir, "_errors.log")
            File.WriteAllText(errorPath, String.Join("\n", errors), System.Text.Encoding.UTF8)
        progress $"  GML dump: {dumpSuccess} ok, {dumpFailed} failed, manifest → {manifestPath}"
    | None -> ()

    // ── Build CodeIR ──────────────────────────────────────────────
    {
        DataWinHash = dataHash
        Objects = objects |> Seq.toList
        ObjectIndex = objects |> Seq.map (fun o -> o.Name, o.Index) |> Map.ofSeq
        CodeEntries = results |> Seq.toList
        FieldDecls = fieldDecls
        ObjectCodeMaps = objectCodeMaps |> Seq.toList
    }

// ══════════════════════════════════════════════════════════════════
// ── Server mode initialization ───────────────────────────────────
// ══════════════════════════════════════════════════════════════════

/// Server-mode result: full IR + AST cache + decompile context for on-demand queries.
type ServerData = {
    IR: CodeIR
    /// code entry name → decompiled AST root.
    AstCache: Dictionary<string, IStatementNode>
    /// Shared decompile context (for ASTPrinter on-demand).
    GlobalCtx: GlobalDecompileContext
    DecompSettings: DecompileSettings
    /// code entry name → code object (for creating per-entry DecompileContext).
    CodeByName: Dictionary<string, UndertaleCode>
}

/// Load data.win and build the full CodeIR + AST cache in a single pass.
/// Uses the full walkAST to populate WrittenExpr/ReadContext/ConditionContext.
let serverInit (dataWinPath: string) (factoryHints: Map<string, int>) (progress: string -> unit) : ServerData =
    // ── Load data.win ─────────────────────────────────────────────
    progress "Loading data.win..."
    let data =
        use stream = File.OpenRead(dataWinPath)
        UndertaleIO.Read(
            stream,
            UndertaleReader.WarningHandlerDelegate(fun _ _ -> ()),
            UndertaleReader.MessageHandlerDelegate(fun _ -> ()),
            false
        )
    progress $"Loaded: {data.Code.Count} code entries, {data.GameObjects.Count} objects"

    // ── Object hierarchy ──────────────────────────────────────────
    progress "Building object hierarchy..."
    let objIndexToName = Dictionary<int, string>()
    let objects = ResizeArray<ObjectInfo>()

    for i in 0 .. data.GameObjects.Count - 1 do
        objIndexToName.[i] <- data.GameObjects.[i].Name.Content

    let childrenMap = Dictionary<string, ResizeArray<string>>()
    for obj in data.GameObjects do
        let name = obj.Name.Content
        if not (isNull obj.ParentId) then
            let pName = obj.ParentId.Name.Content
            if not (childrenMap.ContainsKey pName) then
                childrenMap.[pName] <- ResizeArray()
            childrenMap.[pName].Add(name)

    for i in 0 .. data.GameObjects.Count - 1 do
        let obj = data.GameObjects.[i]
        let name = obj.Name.Content
        objects.Add {
            Name = name
            Index = i
            Parent =
                if not (isNull obj.ParentId) then Some (obj.ParentId.Name.Content)
                else None
            Children =
                match childrenMap.TryGetValue(name) with
                | true, ch -> ch |> Seq.toList
                | _ -> []
        }

    // ── Asset resolver ──────────────────────────────────────────────
    let inline makeNameLookup (list: System.Collections.Generic.IList<'T>) (getName: 'T -> string) =
        fun (i: int) ->
            if i >= 0 && i < list.Count then Some (getName list.[i])
            else None
    let res : AssetResolver = {
        LookupObject = fun i ->
            if i >= 0 && i < data.GameObjects.Count then
                Some data.GameObjects.[i].Name.Content
            else None
        LookupSprite = makeNameLookup data.Sprites (fun s -> s.Name.Content)
        LookupSound  = makeNameLookup data.Sounds  (fun s -> s.Name.Content)
        LookupRoom   = makeNameLookup data.Rooms   (fun r -> r.Name.Content)
        LookupFont   = makeNameLookup data.Fonts   (fun f -> f.Name.Content)
        LookupScript = makeNameLookup data.Scripts (fun s -> s.Name.Content)
    }

    // ── Object → code entry mapping ───────────────────────────────
    progress "Mapping objects to code entries..."
    let objectCodeMaps = ResizeArray<ObjectCodeMap>()

    for obj in data.GameObjects do
        let entries = ResizeArray<EventEntry>()
        for evtIdx in 0 .. obj.Events.Count - 1 do
            for evt in obj.Events.[evtIdx] do
                let eName = eventName evtIdx evt.EventSubtype
                for action in evt.Actions do
                    if not (isNull action.CodeId) then
                        entries.Add {
                            EventName = eName
                            CodeEntryName = action.CodeId.Name.Content
                        }
        if entries.Count > 0 then
            objectCodeMaps.Add {
                ObjectName = obj.Name.Content
                Events = entries |> Seq.toList
            }

    // ── Decompiler context ────────────────────────────────────────
    let globalCtx = GlobalDecompileContext(data)
    let decompSettings = DecompileSettings()

    let userScriptNames =
        data.Code
        |> Seq.map (fun c ->
            let full = c.Name.Content
            let bare =
                if full.StartsWith("gml_GlobalScript_") then full.["gml_GlobalScript_".Length..]
                elif full.StartsWith("gml_Script_") then full.["gml_Script_".Length..]
                else full
            [| full; bare |])
        |> Seq.concat
        |> HashSet

    // ── Field declarations (from ASTs) ────────────────────────────
    progress "Extracting field declarations..."
    let allFields = Dictionary<string, Dictionary<string, FieldDecl>>()

    for objCodeMap in objectCodeMaps do
        let objName = objCodeMap.ObjectName
        for entry in objCodeMap.Events do
            let isCreate =
                entry.EventName.StartsWith("Create")
                || entry.EventName.StartsWith("PreCreate")
            let code = data.Code |> Seq.find (fun c -> c.Name.Content = entry.CodeEntryName)
            try
                let ctx = DecompileContext(globalCtx, code, decompSettings)
                let ast = ctx.DecompileToAST()
                match ast with
                | :? BlockNode as blk ->
                    if not (allFields.ContainsKey objName) then
                        allFields.[objName] <- Dictionary()
                    extractFields res objName entry.EventName isCreate allFields.[objName] blk
                | _ -> ()
            with _ -> ()

    let fieldDecls =
        allFields
        |> Seq.collect (fun kv -> kv.Value.Values)
        |> Seq.toList

    progress $"  {fieldDecls.Length} field declarations across {allFields.Count} objects"

    // ── Single-pass: decompile all code entries → AST cache + full walk ──
    progress "Decompiling and walking all code entries..."
    let codeEntries = data.Code |> Seq.toArray
    progress $"  {codeEntries.Length} code entries to process"

    let codeToObject = Dictionary<string, string>()
    for ocm in objectCodeMaps do
        for ev in ocm.Events do
            codeToObject.[ev.CodeEntryName] <- ocm.ObjectName

    let astCache = ConcurrentDictionary<string, IStatementNode>()
    let codeByName = ConcurrentDictionary<string, UndertaleCode>()
    let results = ConcurrentBag<CodeEntryIR>()
    let mutable progressCount = 0

    Parallel.ForEach(
        codeEntries,
        ParallelOptions(MaxDegreeOfParallelism = Environment.ProcessorCount),
        fun (code: UndertaleCode) ->
            let name = code.Name.Content
            try
                let ctx = DecompileContext(globalCtx, code, decompSettings)
                let ast = ctx.DecompileToAST()

                // Cache the AST for on-demand queries
                astCache.[name] <- ast
                codeByName.[name] <- code

                // Print AST to populate line map
                let printer = ASTPrinter(ctx)
                ast.Print(printer)
                let lineMap = printer.NodeLineMap

                // Full walk — produces CodeEntryIR with all expression fields
                let acc = Accumulator()
                let callerObj =
                    match codeToObject.TryGetValue(name) with
                    | true, n -> Some n
                    | _ -> None
                walkAST objIndexToName res userScriptNames factoryHints acc lineMap false (None: (string * bool) option) callerObj None (ast :> IBaseASTNode)
                let ir = acc.ToCodeEntryIR(name)
                if ir.VarAccesses.Length > 0
                   || ir.WithBlocks.Length > 0
                   || ir.ScriptCalls.Length > 0
                   || ir.EventPerforms.Length > 0
                   || ir.EventPerformObjects.Length > 0
                   || ir.HasEventInherited
                   || ir.ReturnExprs.Length > 0 then
                    results.Add(ir)
            with _ -> ()

            let p = System.Threading.Interlocked.Increment(&progressCount)
            if p % 2000 = 0 then
                progress $"  {p}/{codeEntries.Length}"
    ) |> ignore

    progress $"  Done: {results.Count} code entries with data, {astCache.Count} ASTs cached"

    let ir : CodeIR = {
        DataWinHash = ""
        Objects = objects |> Seq.toList
        ObjectIndex = objects |> Seq.map (fun o -> o.Name, o.Index) |> Map.ofSeq
        CodeEntries = results |> Seq.toList
        FieldDecls = fieldDecls
        ObjectCodeMaps = objectCodeMaps |> Seq.toList
    }

    {
        IR = ir
        AstCache = Dictionary(astCache)
        GlobalCtx = globalCtx
        DecompSettings = decompSettings
        CodeByName = Dictionary(codeByName)
    }
