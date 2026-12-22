module Medhavi.Demand.DemandManagement.Context

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Demand.DemandManagement.Workflows
open Model
open Policies
open Projections

type DemandManagementContext =
    {
        Commands: DemandApi
        Queries: DemandQueries
        Dispose: unit -> unit
    }

let create
    (repo: Repository<Demand, DemandId, DemandEvent>)
    (deps: EnvelopeStoreDependencies<DemandEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (createQueryService: CreateQueryService<DemandEvent, DemandDto, DemandId>)
    (ports: Medhavi.Demand.DemandPorts)
    (policy: DemandManagementPolicy)
    : TaskResult<DemandManagementContext, ApplicationError> =
    taskResult {
        // 1. Projection
        let! aggregates: Demand list =
            repo.GetAll() |> TaskResult.ofTask |> TaskResult.mapError(fun e -> Infrastructure(Database $"%A{e}"))

        let! queries, projectionDispose = Projections.createProjection createQueryService ports aggregates

        // 2. Capabilities
        let commands = Capabilities.create repo publishKnowledge policy deps

        // 3. Wire FS-C-009: Demand Recording Workflow (consumes BN-D-006)
        let workflowDeps: DemandRecordingWorkflowDependencies =
            {
                Codec = Medhavi.Foundation.Codec.json<DemandObservationAcceptedNotification>
                DemandApi = commands
                Subscribe = deps.Subscribe
            }

        let! (workflowSubscription: IDisposable) =
            createDemandRecordingWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(Database($"Failed to create demand recording workflow: {err}")))

        // 4. Dispose
        let dispose () =
            projectionDispose()
            workflowSubscription.Dispose()

        return
            {
                Commands = commands
                Queries = queries
                Dispose = dispose
            }
    }
