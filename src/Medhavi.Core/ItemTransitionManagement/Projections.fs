/// CA-C-021 Item Transition Management Projections
module Medhavi.Core.ItemTransitionManagement.Projections

open Medhavi.Common
open Medhavi.Core
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Model

/// Map aggregate state to DTO.
let mapToDto (transition: ItemTransition) : ItemTransitionDto =
    {
        TransitionId = TransitionId.value transition.TransitionIdentifier
        SupersededItem = ItemId.value transition.SupersededItem
        SupersedingItem = ItemId.value transition.SupersedingItem
        TransitionType = VocabularyEntryId.value transition.TransitionType
        EffectiveDate = Timestamp.value transition.EffectiveDate
        EndDate = transition.EndDate |> Option.map Timestamp.value
        LifecycleState =
            match transition.LifecycleState with
            | ItemTransitionLifecycleState.Active -> "Active"
            | ItemTransitionLifecycleState.Inactive -> "Inactive"
            | ItemTransitionLifecycleState.Retired -> "Retired"
    }

/// Projection state: Map of TransitionId to DTO.
type State = Map<TransitionId, ItemTransitionDto>

let initial: State = Map.empty

/// Pure projection fold.
let apply (state: State) (event: ItemTransitionEvent) : State =
    match event with
    | ItemTransitionRecognized transition -> state |> Map.add transition.TransitionIdentifier (mapToDto transition)
    | ItemTransitionSuspended(transitionId, _) ->
        state |> Map.change transitionId (Option.map(fun dto -> { dto with LifecycleState = "Inactive" }))
    | ItemTransitionReinstated(transitionId, _) ->
        state |> Map.change transitionId (Option.map(fun dto -> { dto with LifecycleState = "Active" }))
    | ItemTransitionRetired(transitionId, _) ->
        state |> Map.change transitionId (Option.map(fun dto -> { dto with LifecycleState = "Retired" }))

/// Seed projection from existing aggregates.
let seedFromAggregates (aggregates: ItemTransition list) : State =
    aggregates
    |> List.fold
        (fun state agg ->
            let dto = mapToDto agg
            Map.add agg.TransitionIdentifier dto state)
        initial

let getAnalogItem
    (repo: QueryService<ItemTransitionDto, TransitionId>)
    : GetAnalogItem =
    fun (itemId: ItemId) ->
        taskResult {
            let! allTransitions = repo.GetAll()

            let analog =
                allTransitions
                |> List.tryPick(fun t ->
                    if t.SupersededItem = ItemId.value itemId then
                        t.SupersedingItem |> ItemId.create |> Result.mapError(fun e -> e.ToString()) |> Result.toOption
                    elif t.SupersedingItem = ItemId.value itemId then
                        t.SupersededItem |> ItemId.create |> Result.mapError(fun e -> e.ToString()) |> Result.toOption
                    else
                        None)

            return analog
        }

type Projection =
    {
        BaseQueries: QueryService<ItemTransitionDto, TransitionId>
        GetAnalogItem: GetAnalogItem
    }

let createProjection
    (createQueryService: CreateQueryService<ItemTransitionEvent, ItemTransitionDto, TransitionId>)
    (aggregates: list<ItemTransition>)
    =
    taskResult {
        let state = seedFromAggregates aggregates

        let validEventTypes =
            [
                ArsIdentifiers.EnterpriseEvents.itemTransitionRecognized.Id
                ArsIdentifiers.EnterpriseEvents.itemTransitionSuspended.Id
                ArsIdentifiers.EnterpriseEvents.itemTransitionReinstated.Id
                ArsIdentifiers.EnterpriseEvents.itemTransitionRetired.Id
            ]
            |> EnvelopeFilter.EventTypes

        let! queryCtx: ProjectionContext<ItemTransitionDto, TransitionId> =
            createQueryService apply validEventTypes state "ItemTransition"

        let queries =
            {
                BaseQueries = queryCtx.QueryService
                GetAnalogItem = getAnalogItem queryCtx.QueryService
            }

        return queries, queryCtx.Dispose
    }
