/// AST structural equivalence comparison for IExpressionNode trees.
///
/// Compares two AST nodes recursively with semantic equivalence rules:
///   - BooleanNode(false) ≡ Int32Node(0), BooleanNode(true) ≡ Int32Node(1)
///   - AssetReferenceNode compared by (AssetType, AssetId) — not by name
///   - Numeric literals compared by value across Int16/Int32/Int64/Double
///   - FunctionCallNode compared by FunctionName + recursive arguments
///   - VariableNode compared by Variable.Name.Content
module GmlAnalyzer.AstCompare

open Underanalyzer
open Underanalyzer.Decompiler.AST

/// Normalize a node to a numeric value if it is a constant numeric or boolean literal.
let private tryNumericValue (node: IExpressionNode) : double option =
    match node with
    | :? Int16Node   as n -> Some (double n.Value)
    | :? Int32Node   as n -> Some (double n.Value)
    | :? Int64Node   as n -> Some (double n.Value)
    | :? DoubleNode  as n -> Some n.Value
    | :? BooleanNode as b -> Some (if b.Value then 1.0 else 0.0)
    | _ -> None

/// Recursively compare two AST nodes for structural equivalence.
let rec astEqual (a: IExpressionNode) (b: IExpressionNode) : bool =
    if obj.ReferenceEquals(a, b) then true
    elif isNull a || isNull b then isNull a && isNull b
    else
        // Try numeric/boolean unification first
        match tryNumericValue a, tryNumericValue b with
        | Some va, Some vb -> va = vb
        | _ ->

        match a, b with
        | :? StringNode as sa, (:? StringNode as sb) ->
            sa.Value.Content = sb.Value.Content

        | :? AssetReferenceNode as ra, (:? AssetReferenceNode as rb) ->
            ra.AssetType = rb.AssetType && ra.AssetId = rb.AssetId

        | :? MacroValueNode as ma, (:? MacroValueNode as mb) ->
            ma.ValueName = mb.ValueName

        | :? InstanceTypeNode as ia, (:? InstanceTypeNode as ib) ->
            ia.InstanceType = ib.InstanceType

        | :? VariableNode as va, (:? VariableNode as vb) ->
            va.Variable.Name.Content = vb.Variable.Name.Content
            && va.ReferenceType = vb.ReferenceType
            && astEqual va.Left vb.Left
            && listEqual (optListOf va.ArrayIndices) (optListOf vb.ArrayIndices)

        | :? FunctionCallNode as fa, (:? FunctionCallNode as fb) ->
            fa.FunctionName = fb.FunctionName
            && listEqual (seqToList fa.Arguments) (seqToList fb.Arguments)

        | :? FunctionReferenceNode as fra, (:? FunctionReferenceNode as frb) ->
            fra.Function.Name.Content = frb.Function.Name.Content

        | :? NewObjectNode as na, (:? NewObjectNode as nb) ->
            na.FunctionName = nb.FunctionName
            && listEqual (seqToList na.Arguments) (seqToList nb.Arguments)

        | :? BinaryNode as ba, (:? BinaryNode as bb) ->
            ba.Instruction.Kind = bb.Instruction.Kind
            && (ba.Instruction.Kind <> IGMInstruction.Opcode.Compare
                || ba.Instruction.ComparisonKind = bb.Instruction.ComparisonKind)
            && astEqual ba.Left bb.Left
            && astEqual ba.Right bb.Right

        | :? UnaryNode as ua, (:? UnaryNode as ub) ->
            ua.Instruction.Kind = ub.Instruction.Kind
            && astEqual ua.Value ub.Value

        | :? ConditionalNode as ca, (:? ConditionalNode as cb) ->
            astEqual ca.Condition cb.Condition
            && astEqual ca.True cb.True
            && astEqual ca.False cb.False

        | :? ShortCircuitNode as sa, (:? ShortCircuitNode as sb) ->
            sa.LogicType = sb.LogicType
            && listEqual (seqToList sa.Conditions) (seqToList sb.Conditions)

        | :? NullishCoalesceNode as na, (:? NullishCoalesceNode as nb) ->
            astEqual na.Left nb.Left
            && astEqual na.Right nb.Right

        | :? ArrayInitNode as aa, (:? ArrayInitNode as ab) ->
            listEqual (seqToList aa.Elements) (seqToList ab.Elements)

        | :? EnumValueNode as ea, (:? EnumValueNode as eb) ->
            ea.EnumName = eb.EnumName && ea.EnumValueName = eb.EnumValueName

        | _ -> false   // different node types or unhandled → not equal

/// Compare two lists of AST nodes for pairwise structural equivalence.
and private listEqual (xs: IExpressionNode list) (ys: IExpressionNode list) : bool =
    List.length xs = List.length ys
    && List.forall2 astEqual xs ys

/// Convert a nullable List<T> (from C# interop) to an F# list.
and private optListOf (xs: System.Collections.Generic.List<IExpressionNode>) : IExpressionNode list =
    if isNull xs then [] else xs |> Seq.toList

/// Convert a Seq to an F# list.
and private seqToList (xs: seq<IExpressionNode>) : IExpressionNode list =
    if isNull xs then [] else xs |> Seq.toList

/// Compare two optional AST nodes, treating None/None as equal.
let astEqualOpt (a: IExpressionNode option) (b: IExpressionNode option) : bool =
    match a, b with
    | None,   None   -> true
    | Some x, Some y -> astEqual x y
    | _              -> false
