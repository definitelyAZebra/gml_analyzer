/// Static classification of GML expression AST nodes.
///
/// Classifies every assignment RHS into one of:
///   Constant   — literal int/double/string/bool
///   Asset      — AssetReferenceNode (sprite, object, sound, …)
///   ConstExpr  — pure constant sub-expressions (e.g. 2 + 2)
///   DsLookup   — ds_map_find_value / ds_list_find_value call
///   RegistryCall — user-script call (scr_*)
///   Computed   — contains variable reads
///   SideEffect — contains instance_create, ds_*_create, etc.
module GmlAnalyzer.ExprClassify

open Underanalyzer.Decompiler.AST

/// Expression static-ness classification (ordered by "safety" — lower = safer to copy).
type ExprClass =
    | Constant      // literal value
    | Asset         // asset reference (resolved by ID)
    | ConstExpr     // pure expression over constants (e.g. 2+2, -1)
    | DsLookup      // ds_map_find_value / ds_list_find_value
    | RegistryCall  // user-script function call
    | Computed      // depends on runtime variable reads
    | SideEffect    // creates instances, data structures, or has other side effects

/// Set of built-in function names that produce side effects.
let private sideEffectFunctions =
    set [
        "instance_create"; "instance_create_depth"; "instance_create_layer"
        "instance_destroy"; "instance_deactivate_all"; "instance_activate_all"
        "ds_map_create"; "ds_list_create"; "ds_grid_create"; "ds_stack_create"
        "ds_queue_create"; "ds_priority_create"
        "ds_map_add"; "ds_map_replace"; "ds_map_delete"; "ds_map_destroy"
        "ds_list_add"; "ds_list_delete"; "ds_list_destroy"
        "buffer_create"; "surface_create"; "sprite_duplicate"
        "audio_play_sound"; "audio_stop_sound"
        "room_goto"; "room_goto_next"; "room_goto_previous"; "game_restart"
        "show_message"; "show_message_async"
    ]

/// Set of built-in function names that perform ds_ lookups (read-only).
let private dsLookupFunctions =
    set [
        "ds_map_find_value"; "ds_map_find_first"; "ds_map_find_next"
        "ds_map_find_previous"; "ds_map_find_last"; "ds_map_size"
        "ds_map_exists"; "ds_list_find_value"; "ds_list_find_index"
        "ds_list_size"; "ds_grid_get"; "ds_grid_width"; "ds_grid_height"
    ]

/// Recursively classify an expression node.
let rec classifyExpr (node: IExpressionNode) : ExprClass =
    if isNull node then Constant
    else
        match node with
        | :? BooleanNode | :? Int16Node | :? Int32Node
        | :? Int64Node   | :? DoubleNode | :? StringNode ->
            Constant

        | :? AssetReferenceNode ->
            Asset

        | :? MacroValueNode | :? InstanceTypeNode | :? EnumValueNode ->
            Constant

        | :? VariableNode ->
            Computed

        | :? FunctionCallNode as f ->
            if sideEffectFunctions.Contains f.FunctionName then
                SideEffect
            elif dsLookupFunctions.Contains f.FunctionName then
                let argClasses = f.Arguments |> Seq.map classifyExpr |> Seq.toList
                mergeAll (DsLookup :: argClasses)
            elif f.FunctionName.StartsWith("scr_") then
                let argClasses = f.Arguments |> Seq.map classifyExpr |> Seq.toList
                mergeAll (RegistryCall :: argClasses)
            else
                let argClasses = f.Arguments |> Seq.map classifyExpr |> Seq.toList
                mergeAll (Computed :: argClasses)

        | :? NewObjectNode ->
            SideEffect

        | :? BinaryNode as bin ->
            merge (classifyExpr bin.Left) (classifyExpr bin.Right)

        | :? UnaryNode as un ->
            classifyExpr un.Value

        | :? ConditionalNode as cn ->
            mergeAll [classifyExpr cn.Condition; classifyExpr cn.True; classifyExpr cn.False]

        | :? ShortCircuitNode as sc ->
            sc.Conditions |> Seq.map classifyExpr |> Seq.fold merge Constant

        | :? NullishCoalesceNode as nc ->
            merge (classifyExpr nc.Left) (classifyExpr nc.Right)

        | :? ArrayInitNode as ai ->
            ai.Elements |> Seq.map classifyExpr |> Seq.fold merge Constant

        | :? FunctionReferenceNode ->
            Constant

        | _ ->
            Computed   // unknown node → conservative

/// Merge two classifications: the "worse" (higher ordinal) wins.
and private merge (a: ExprClass) (b: ExprClass) : ExprClass =
    if a >= b then a else b

/// Merge a list of classifications.
and private mergeAll (xs: ExprClass list) : ExprClass =
    xs |> List.fold merge Constant

/// Classify an optional expression node.
let classifyExprOpt (node: IExpressionNode option) : ExprClass =
    match node with
    | None   -> Constant
    | Some n -> classifyExpr n
