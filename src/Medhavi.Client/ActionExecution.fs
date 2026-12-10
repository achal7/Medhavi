namespace Medhavi.Client.ActionExecution

open System
open System.Threading.Tasks
open Medhavi.Client
open Medhavi.Client.ViewComposition.Identity
open Medhavi.Client.ViewComposition.Component

/// Immutable execution context provided to every action handler at dispatch time.
type ActionExecutionContext =
    { DomainServices: DomainServices
      OriginComponentId: ViewComponentId
      TargetKeys: string list
      Payload: ActionPayload
      PlanningContext: PlanningContext }
    with
        member this.Domain: DomainServices = this.DomainServices

/// Immutable outcome summary from executing a command across one or more target keys.
type BatchExecutionResult =
    { Succeeded: (string * string) list
      Failed: (string * string) list }

/// Governed outcome of a domain action dispatch that UserShell coordinates generically.
[<RequireQualifiedAccess>]
type ActionExecutionOutcome =
    | Completed of 
        SuccessMessage: string * 
        RefreshedStores: DataStoreId list
    | JobInitiated of 
        JobId: string * 
        Description: string * 
        PollIntervalMs: int
    | ExplainRequested of 
        EntityId: string * 
        EntityKind: string
    | NavigationRequested of 
        TargetView: ViewDefId
    | ClientSideDialogRequested of 
        Title: string * 
        Message: string

/// A pure action execution function: context -> async outcome or error message.
type ActionHandler = 
    ActionExecutionContext -> Task<Result<ActionExecutionOutcome, string>>

module ActionHandler =

    /// Resolves distinct non-empty target keys from ActionExecutionContext.
    let resolveTargets (ctx: ActionExecutionContext) : string list =
        ctx.TargetKeys
        |> List.filter(not << String.IsNullOrWhiteSpace)
        |> List.distinct

    /// Resolves a single target key when exactly one target is present.
    let trySingleTarget (ctx: ActionExecutionContext) : string option =
        match resolveTargets ctx with
        | [ single ] -> Some single
        | _ -> None

    /// Default summary formatter for batch command outcomes.
    let defaultBatchSummary
        (entityNoun: string)
        (actionVerb: string)
        (result: BatchExecutionResult)
        : Result<string, string> =
        match result.Succeeded, result.Failed with
        | [], [] -> Error $"No {entityNoun} selected."
        | [], errs ->
            errs |> List.map(fun (k, e) -> $"{k}: {e}") |> String.concat "; " |> Error
        | [ (_, singleMsg) ], [] -> Ok singleMsg
        | okItems, [] -> Ok $"{okItems.Length} {entityNoun}(s) {actionVerb}."
        | okItems, errs ->
            let errSummary = errs |> List.map(fun (k, e) -> $"{k}: {e}") |> String.concat "; "
            Ok $"{okItems.Length} {entityNoun}(s) {actionVerb}; {errs.Length} failed ({errSummary})."

    /// Lifts a single-entity handler requiring exactly one selected target key.
    let forSingleTarget
        (emptyError: string)
        (executeOne: string -> ActionExecutionContext -> Task<Result<ActionExecutionOutcome, string>>)
        : ActionHandler =
        fun ctx ->
            task {
                match resolveTargets ctx with
                | [ single ] -> return! executeOne single ctx
                | [] -> return Error emptyError
                | _ -> return Error "Select a single item to perform this action."
            }

    let rec private executeTargetsLoop
        (executeOne: string -> ActionExecutionContext -> Task<Result<string, string>>)
        (ctx: ActionExecutionContext)
        (remaining: string list)
        (succeeded: (string * string) list)
        (failed: (string * string) list)
        =
        async {
            match remaining with
            | [] ->
                return
                    { Succeeded = List.rev succeeded
                      Failed = List.rev failed }
            | key :: rest ->
                match! executeOne key ctx |> Async.AwaitTask with
                | Ok summary ->
                    return! executeTargetsLoop executeOne ctx rest ((key, summary) :: succeeded) failed
                | Error err ->
                    return! executeTargetsLoop executeOne ctx rest succeeded ((key, err) :: failed)
        }

    /// Lifts a single-entity async command into a governed multi-target ActionHandler.
    let forEachTarget
        (emptyError: string)
        (refreshedStores: DataStoreId list)
        (formatSummary: BatchExecutionResult -> Result<string, string>)
        (executeOne: string -> ActionExecutionContext -> Task<Result<string, string>>)
        : ActionHandler =
        fun ctx ->
            task {
                match resolveTargets ctx with
                | [] -> return Error emptyError
                | targets ->
                    let! batchResult = executeTargetsLoop executeOne ctx targets [] [] |> Async.StartAsTask

                    return
                        formatSummary batchResult
                        |> Result.map(fun msg -> ActionExecutionOutcome.Completed(msg, refreshedStores))
            }

/// Pure functional registry storing action handlers mapped by ActionDefId.
type ActionRegistry = ActionRegistry of Map<ActionDefId, ActionHandler>

module ActionRegistry =
    let empty : ActionRegistry = ActionRegistry Map.empty

    let register (actionId: ActionDefId) (handler: ActionHandler) (ActionRegistry reg) : ActionRegistry =
        ActionRegistry (Map.add actionId handler reg)

    let registerAll (actions: (ActionDefId * ActionHandler) list) (ActionRegistry reg) : ActionRegistry =
        ActionRegistry (List.fold (fun acc (id, handler) -> Map.add id handler acc) reg actions)

    let contains (actionId: ActionDefId) (ActionRegistry reg) : bool =
        Map.containsKey actionId reg

    let tryFind (actionId: ActionDefId) (ActionRegistry reg) : ActionHandler option =
        Map.tryFind actionId reg

    let merge (ActionRegistry a) (ActionRegistry b) : ActionRegistry =
        ActionRegistry (Map.fold (fun acc k v -> Map.add k v acc) b a)

module ActionRouter =
    let execute 
        (registry: ActionRegistry) 
        (ctx: ActionExecutionContext) 
        (actionId: ActionDefId) 
        : Task<Result<ActionExecutionOutcome, string>> =
        match ActionRegistry.tryFind actionId registry with
        | Some handler -> handler ctx
        | None -> Task.FromResult (Error (sprintf "Action '%s' is not registered in ActionRegistry." (ActionDefId.value actionId)))
