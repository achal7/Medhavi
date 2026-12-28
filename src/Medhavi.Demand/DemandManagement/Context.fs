namespace Medhavi.Demand.DemandManagement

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

type Context =
    {
        Commands: DemandApi
        Queries: Medhavi.Demand.DemandManagement.DemandQueries
        Dispose: unit -> unit
    }

module Context =
    let create
        (repo: Repository<Demand, DemandId, DemandEvent>)
        (deps: EnvelopeStoreDependencies<DemandEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService: CreateQueryService<DemandEvent, DemandDto, DemandId>)
        (ports: Medhavi.Demand.DemandPorts)
        (policy: DemandManagementPolicy)
        (ct: CancellationToken)
        = //: TaskResult<DemandManagementContext, ApplicationError> =
        taskResult {
            // 1. Projection
            let! aggregates: Demand list =
                repo.GetAll() |> TaskResult.ofTask |> TaskResult.mapError(fun e -> Infrastructure(Database $"%A{e}"))

            let! queries, projectionDispose = Projection.createProjection createQueryService ports aggregates

            // 2. Capabilities
            let internalCommands = Capabilities.create repo publishKnowledge policy deps
            let commands = Capabilities.toPublicApi internalCommands

            // 3. Wire FS-C-009: Demand Recording Workflow (consumes BN-D-006)
            let workflowDeps: DemandRecordingWorkflowDependencies =
                {
                    Codec = Medhavi.Foundation.Codec.json<DemandObservationAcceptedNotification>
                    DemandApi = internalCommands
                    Subscribe = deps.Subscribe
                }

            let! (workflowSubscription: IDisposable) =
                createDemandRecordingWorkflow workflowDeps ct
                |> Medhavi.Demand.BoundaryHelpers.orDisposeOnError [ projectionDispose ]

            // 4. Dispose (subscriptions before projections)
            let dispose () =
                Medhavi.Demand.BoundaryHelpers.disposeAll [ workflowSubscription.Dispose; projectionDispose ]

            return { Commands = commands; Queries = queries; Dispose = dispose }
        }
