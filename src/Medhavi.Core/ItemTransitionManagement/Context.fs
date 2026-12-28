/// CA-C-021 Item Transition Management Composition Root
module Medhavi.Core.ItemTransitionManagement.Context

open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.SemanticModel
open Medhavi.SemanticModel
open Medhavi.Core
open Model
open Policies

/// Public context exposing commands and queries.
type ItemTransitionManagementContext =
    {
        Commands: ItemTransitionApi
        Queries: Projections.Projection
        Dispose: unit -> unit
    }

/// Creates the complete context with all dependencies wired.
let rec create
    (repo: Repository<ItemTransition, TransitionId, ItemTransitionEvent>)
    (deps: EnvelopeStoreDependencies<ItemTransitionEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (createQueryService: CreateQueryService<ItemTransitionEvent, ItemTransitionDto, TransitionId>)
    (policy: ItemTransitionPolicy)
    (getItemState: GetItemLifecycleState)
    : TaskResult<ItemTransitionManagementContext, ApplicationError> =
    taskResult {

        // 1. Projection
        let! aggregates =
            repo.GetAll()
            |> TaskResult.ofTask
            |> TaskResult.mapError(fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

        let! projection, dispose = Projections.createProjection createQueryService aggregates

        // 2. Create capabilities
        let commands = Capabilities.create repo publishKnowledge policy deps getItemState

        // 3. No workflows needed — Item Transitions are triggered by internal stewardship API calls.

        // 4. Dispose
        let dispose () = dispose()

        return
            {
                Commands = commands
                Queries = projection
                Dispose = dispose
            }
    }
