/// Code Intelligence IR — target-independent facts extracted from data.win ASTs.
///
/// Layer 1 (Extract) populates this IR once (~3 min).
/// Layer 2 (Query) consumes it for any object in seconds.
module GmlAnalyzer.Types

open System.Text.Json.Serialization

// ── Object Hierarchy ──────────────────────────────────────────────

type ObjectInfo = {
    Name: string
    Index: int
    Parent: string option
    Children: string list
}

// ── Instance type resolution ──────────────────────────────────────

/// How a variable is accessed — maps to GML's InstanceType enum.
[<JsonConverter(typeof<JsonStringEnumConverter>)>]
type AccessKind =
    | Self          // InstanceType -1: self.field (or bare field in own code)
    | Other         // InstanceType -2: other.field
    | All           // InstanceType -3: all.field
    | Global        // InstanceType -5: global.field
    | DotAccess     // InstanceType >= 0: obj_name.field (resolved to object name)
    | Unknown       // Unresolvable (no InstanceTypeNode on Left)

// ── Variable access records ───────────────────────────────────────

/// A single instance-variable access found in a code entry's AST.
type VarAccess = {
    Field: string
    IsWrite: bool
    Kind: AccessKind
    /// For DotAccess: the resolved object name. For Self inside with(): the with target.
    TargetObj: string option
    /// True when self-access inside a with-block whose target is a specific instance
    /// (e.g. with(instance_create(...)) or with(factory(...))), as opposed to an object
    /// type reference (e.g. with(o_inv_slot)) that iterates all instances of that type.
    IsInstanceTarget: bool
    /// For IsWrite=true: printExpr of the assigned value (e.g. "spr_hero", "0", "ds_list_create()").
    WrittenExpr: string option
    /// For IsWrite=false: the innermost expression this field participates in as a read
    /// (e.g. the full function call "someFunc(field, other)", or the RHS "field + 1").
    ReadContext: string option
    /// For ds_map/ds_list keyed operations: the string literal key if statically resolvable.
    /// e.g. ds_map_find_value(data, "Duration") → DsMapKey = Some "Duration"
    DsMapKey: string option
    /// Innermost if-condition surrounding this access, if any.
    /// e.g. "(is_weapon)" when inside `if (is_weapon) { ... }`.
    /// None when the access is unconditional.
    ConditionContext: string option
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
}

// ── Slim variable access (server mode — no string expressions) ────

/// A lightweight VarAccess without the printExpr-derived string fields.
/// Used by server mode where the AST cache provides on-demand expression printing.
type VarAccessSlim = {
    Field: string
    IsWrite: bool
    Kind: AccessKind
    TargetObj: string option
    IsInstanceTarget: bool
    DsMapKey: string option
    SourceLine: int
}

// ── With block ────────────────────────────────────────────────────

/// A with() block's target resolution result.
[<JsonConverter(typeof<JsonStringEnumConverter>)>]
type WithTargetKind =
    | ResolvedObject   // MacroValueNode or positive ObjectIndex → known object name
    | UnresolvedExpr   // with(local_var), with(func_call()) → runtime-only

type WithBlock = {
    TargetKind: WithTargetKind
    /// Object/asset name if ResolvedObject; printExpr of the expression if UnresolvedExpr.
    TargetName: string
    /// Asset category of the target when ResolvedObject ("Object", "Room", etc.); None if unresolved.
    TargetAssetType: string option
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
}

// ── Call edges ────────────────────────────────────────────────────

/// A script/function call found in a code entry.
type ScriptCall = {
    CalleeName: string
    /// True when the callee has a matching code entry in the IR (i.e. a user-defined
    /// script/function), making it a potential mod hook point.
    /// False for GML built-in functions (draw_sprite, ds_map_set, etc.).
    IsUserScript: bool
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
    /// Active with-context target when this call was made.
    /// None if the call is outside any with-block (i.e. self = owner object).
    /// Enables precise per-target call-chain BFS for protocol extraction.
    WithTarget: string option
}

/// An event_perform() call.
type EventPerform = {
    /// GML event type name (e.g. "ev_alarm").
    EventType: string
    /// Subtype (e.g. "0", "ev_user7").
    EventSubtype: string
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
}

/// An event_perform_object() call.
type EventPerformObject = {
    /// Target object name (resolved) or "?" if unresolvable.
    ObjectName: string
    EventType: string
    EventSubtype: string
    /// 1-based line number in the decompiled GML source. 0 if unknown.
    SourceLine: int
}

// ── Code entry IR ─────────────────────────────────────────────────

/// All facts extracted from a single code entry (one GML script/event handler).
type CodeEntryIR = {
    /// Code entry name (e.g. "gml_Object_o_inv_slot_Create_0").
    Name: string
    /// Instance variable accesses (only Self/Other/All/Global/DotAccess — locals filtered).
    VarAccesses: VarAccess list
    /// with() blocks found.
    WithBlocks: WithBlock list
    /// Script/function calls.
    ScriptCalls: ScriptCall list
    /// event_perform() calls.
    EventPerforms: EventPerform list
    /// event_perform_object() calls.
    EventPerformObjects: EventPerformObject list
    /// Whether this code entry calls event_inherited().
    HasEventInherited: bool
    /// Distinct return expressions found in this code entry (for cross-procedure provenance).
    ReturnExprs: string list
    /// Parent object names checked via object_is_ancestor(_, parent) — type dispatch patterns.
    AncestorChecks: string list
}

// ── Slim code entry (server mode) ─────────────────────────────────

/// Lightweight CodeEntryIR without printExpr-derived fields (WrittenExpr,
/// ReadContext, ConditionContext, ReturnExprs).  Used by server mode where
/// the AST cache can provide these on demand via ASTPrinter.
type CodeEntrySlim = {
    Name: string
    VarAccesses: VarAccessSlim list
    WithBlocks: WithBlock list
    ScriptCalls: ScriptCall list
    EventPerforms: EventPerform list
    EventPerformObjects: EventPerformObject list
    HasEventInherited: bool
    AncestorChecks: string list
}

// ── Field declarations ────────────────────────────────────────────

/// Inferred type of a field from its default value expression.
/// Asset sub-types (TObject..TParticleSystem) map 1-to-1 to GML AssetType values
/// so that modders can understand semantic intent, not just raw storage type.
[<JsonConverter(typeof<JsonStringEnumConverter>)>]
type InferredType =
    | TNumber       // bare numeric constant, flag, enum, timer, etc.
    | TString
    | TBool
    | TArray
    | TDsMap
    | TDsList
    // ── Asset reference sub-types (AssetReferenceNode) ───────────
    | TObject       // object type reference (e.g. o_enemy) — NOT a live instance
    | TSprite       // sprite asset (spr_*)
    | TSound        // audio asset (snd_*, aud_*)
    | TRoom         // room asset (rm_*)
    | TFont         // font asset (fnt_*)
    | TScript       // script/function reference (scr_* / GMS1)
    | TShader       // shader asset
    | TTimeline     // timeline asset
    | TSequence     // sequence asset
    | TAnimCurve    // animation curve asset
    | TParticleSystem // particle system asset
    // ── Runtime values ────────────────────────────────────────────
    | TInstance     // live instance id: noone, id, instance_create() return value
    | TUndefined
    | TUnknown

/// A field declared in an object's Create (or PreCreate) event.
type FieldDecl = {
    Name: string
    DeclaredIn: string       // Object that declares it
    DeclaredEvent: string    // Event name
    DefaultValue: string     // Human-readable expression string
    InferredType: InferredType
}

// ── Object → code entry mapping ───────────────────────────────────

/// Maps an object's event to its code entry name.
type EventEntry = {
    EventName: string        // e.g. "Create_0", "Alarm_2"
    CodeEntryName: string    // e.g. "gml_Object_o_inv_slot_Create_0"
}

type ObjectCodeMap = {
    ObjectName: string
    Events: EventEntry list
}

// ── Registry hints (human-annotated provenance) ──────────────────

/// A registry pattern: an accessor function backed by a global ds_map
/// that is bulk-populated during initialization.
type RegistryHint = {
    /// Accessor function name (e.g. "scr_item_get_asset").
    Accessor: string
    /// Initializer function that populates the backing store.
    Initializer: string
    /// Global variable used as backing store.
    BackingStore: string
    /// Index of the key parameter in the accessor call.
    KeyParam: int
    /// Index of the lookup parameter (string literal).
    LookupParam: int
    /// Lookup value → provenance expression template.
    /// Use {0}, {1}... for accessor parameter substitution.
    Entries: Map<string, string>
}

// ── Built-in variables ────────────────────────────────────────────

/// GML engine-provided instance variables.  Present on every object,
/// so they carry no discriminating value for protocol extraction.
/// Also used by Extract to filter field declarations.
let builtinVars =
    set [
        "x"; "y"; "xprevious"; "yprevious"; "xstart"; "ystart"
        "hspeed"; "vspeed"; "direction"; "speed"; "friction"; "gravity"
        "object_index"; "id"; "solid"; "persistent"
        "alarm"; "timeline_index"; "timeline_position"; "timeline_speed"
        "sprite_width"; "sprite_height"; "sprite_xoffset"; "sprite_yoffset"
        "bbox_left"; "bbox_right"; "bbox_top"; "bbox_bottom"
        "room_speed"
        "sprite_index"; "mask_index"; "image_index"; "image_speed"
        "image_xscale"; "image_yscale"; "image_angle"; "image_alpha"
        "image_blend"; "image_single"
        "depth"; "layer"; "visible"
        "path_index"; "path_position"; "path_speed"; "path_scale"
        "path_orientation"; "path_endaction"
    ]

/// Check if a field name (possibly dotted like "field.key") is a built-in.
let isBuiltinVar (field: string) =
    let baseField =
        let dot = field.IndexOf('.')
        if dot > 0 then field.[..dot-1] else field
    builtinVars.Contains baseField

// ── Factory hints (instance-creating function annotations) ───────

/// A factory function that creates instances of a known object type.
/// Used to resolve `with(factory(...))` targets during extraction.
type FactoryHint = {
    /// Function name (e.g. "scr_guiCreateInteractive").
    Function: string
    /// 0-based index of the parameter that contains the object asset ID/reference.
    ObjectParam: int
}

// ── Top-level IR ──────────────────────────────────────────────────

/// The complete Code Intelligence IR — everything extracted from data.win.
type CodeIR = {
    /// Game version / data.win identity (for cache invalidation).
    DataWinHash: string
    /// All game objects with hierarchy info.
    Objects: ObjectInfo list
    /// Object name → index for fast lookup.
    ObjectIndex: Map<string, int>
    /// All code entries with extracted facts.
    CodeEntries: CodeEntryIR list
    /// All field declarations (from Create events of all objects).
    FieldDecls: FieldDecl list
    /// Object → event → code entry mapping.
    ObjectCodeMaps: ObjectCodeMap list
}

/// Server-mode IR — lightweight facts without printExpr-derived strings.
/// The AST cache (held in ServerContext) provides on-demand expression printing.
type SlimIR = {
    Objects: ObjectInfo list
    ObjectIndex: Map<string, int>
    CodeEntries: CodeEntrySlim list
    FieldDecls: FieldDecl list
    ObjectCodeMaps: ObjectCodeMap list
}

// ── Slim → full uplift (M0 compatibility bridge) ──────────────────

/// Uplift VarAccessSlim to VarAccess with None for string fields.
let toVarAccess (va: VarAccessSlim) : VarAccess = {
    Field = va.Field
    IsWrite = va.IsWrite
    Kind = va.Kind
    TargetObj = va.TargetObj
    IsInstanceTarget = va.IsInstanceTarget
    WrittenExpr = None
    ReadContext = None
    DsMapKey = va.DsMapKey
    ConditionContext = None
    SourceLine = va.SourceLine
}

/// Uplift CodeEntrySlim to CodeEntryIR with empty ReturnExprs.
let toCodeEntryIR (ce: CodeEntrySlim) : CodeEntryIR = {
    Name = ce.Name
    VarAccesses = ce.VarAccesses |> List.map toVarAccess
    WithBlocks = ce.WithBlocks
    ScriptCalls = ce.ScriptCalls
    EventPerforms = ce.EventPerforms
    EventPerformObjects = ce.EventPerformObjects
    HasEventInherited = ce.HasEventInherited
    ReturnExprs = []
    AncestorChecks = ce.AncestorChecks
}

/// Uplift SlimIR to CodeIR for use with existing Analysis.build.
let toCodeIR (slim: SlimIR) : CodeIR = {
    DataWinHash = ""
    Objects = slim.Objects
    ObjectIndex = slim.ObjectIndex
    CodeEntries = slim.CodeEntries |> List.map toCodeEntryIR
    FieldDecls = slim.FieldDecls
    ObjectCodeMaps = slim.ObjectCodeMaps
}
