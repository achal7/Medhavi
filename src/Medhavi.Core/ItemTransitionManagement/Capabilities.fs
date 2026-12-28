/// CA-C-021 Item Transition Management Capabilities
module Medhavi.Core.ItemTransitionManagement.Capabilities

open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.Core
open Medhavi.Core.BoundaryHelpers
open Medhavi.Core.ArsIdentifiers
open Model
open Policies

let private hasActiveTransitionForItem
    (repo: Repository<ItemTransition, TransitionId, ItemTransitionEvent>)
    (itemId: ItemId)
    : TaskResult<bool, ApplicationError> =
    repo.GetAll()
    |> TaskResult.ofTask
    |> TaskResult.mapError(fun repoErr -> Infrastructure(Database $"%A{repoErr}"))
    |> TaskResult.map(
        List.exists(fun transition ->
            transition.SupersededItem = itemId
            && transition.LifecycleState = ItemTransitionLifecycleState.Active)
    )

let private requireItemState
    (getItemState: GetItemLifecycleState)
    (itemId: ItemId)
    : TaskResult<ReferenceLifecycleState, ApplicationError> =
    getItemState itemId
    |> TaskResult.requireSome(DomainError.notFound("Item", ItemId.value itemId) |> ApplicationError.fromDomainError)

let private loadRecognitionFacts
    (getItemState: GetItemLifecycleState)
    (hasActiveTransition: ItemId -> TaskResult<bool, ApplicationError>)
    (intent: RecognizeItemTransitionIntent)
    : TaskResult<ItemTransitionRecognitionFacts, ApplicationError> =
    // Start all three independent TaskResults eagerly so they execute concurrently.
    let supersededTr = requireItemState getItemState intent.SupersededItem
    let supersedingTr = requireItemState getItemState intent.SupersedingItem
    let hasActiveTr = hasActiveTransition intent.SupersededItem

    let toFacts
        (supersededState: ReferenceLifecycleState)
        (supersedingState: ReferenceLifecycleState)
        (hasActive: bool)
        : ItemTransitionRecognitionFacts =
        {
            SupersededItemState = supersededState
            SupersedingItemState = supersedingState
            HasActiveTransitionForSupersededItem = hasActive
        }

    TaskResult.return' toFacts
    |> fun f -> TaskResult.apply f supersededTr
    |> fun f -> TaskResult.apply f supersedingTr
    |> fun f -> TaskResult.apply f hasActiveTr

/// Creates the public API for Item Transition Management.
let create
    (repo: Repository<ItemTransition, TransitionId, ItemTransitionEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (policy: ItemTransitionPolicy)
    (deps: AggregateStages.EnvelopeStoreDependencies<ItemTransitionEvent>)
    (getItemState: GetItemLifecycleState)
    : ItemTransitionApi =

    let decider = Behaviors.decide policy
    let pipeline = CommandPipeline.create repo ItemTransitionCmd.GetId decider deps

    {
        Recognize =
            fun req ->
                taskResult {
                    let! intent = ACL.toRecognizeIntent req |> CommandCapabilities.liftValidation
                    let! facts = loadRecognitionFacts getItemState (hasActiveTransitionForItem repo) intent
                    let cmd = ItemTransitionCmd.Recognize { Intent = intent; Facts = facts }

                    return! CommandCapabilities.runPipeline pipeline publishKnowledge Projections.mapToDto cmd
                }
                |> TaskResult.mapError mapAppErrorToApiError

        Suspend =
            let cmd = ACL.toSuspendCmd >> Validation.map ItemTransitionCmd.Suspend

            fun req ->
                CommandCapabilities.runCapability
                    cmd
                    pipeline
                    publishKnowledge
                    Projections.mapToDto
                    mapAppErrorToApiError
                    req
        Reinstate =
            let cmd = ACL.toReinstateCmd >> Validation.map ItemTransitionCmd.Reinstate

            fun req ->
                CommandCapabilities.runCapability
                    cmd
                    pipeline
                    publishKnowledge
                    Projections.mapToDto
                    mapAppErrorToApiError
                    req
        Retire =
            let cmd = ACL.toRetireCmd >> Validation.map ItemTransitionCmd.Retire

            fun req ->
                CommandCapabilities.runCapability
                    cmd
                    pipeline
                    publishKnowledge
                    Projections.mapToDto
                    mapAppErrorToApiError
                    req
    }
