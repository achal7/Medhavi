namespace Medhavi.Demand.ClassifyDemand

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Model
open Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment.Policies
open Medhavi.Demand.ClassifyDemand.Workflows

/// CA-D-005 — Classify Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management for Classify Demand
type Context =
    {
        Commands: DemandBehaviorClassificationApi
        Queries: QueryService<DemandBehaviorAssignmentDto, DemandBehaviorAssignmentId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Classify Demand context with all dependencies wired
    let create
        (repo: Repository<DemandBehaviorAssignment, DemandBehaviorAssignmentId, DemandBehaviorEvent>)
        (deps: EnvelopeStoreDependencies<DemandBehaviorEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<DemandBehaviorEvent, DemandBehaviorAssignmentDto, DemandBehaviorAssignmentId>)
        (getPolicy: unit -> Task<ClassificationPolicy>)
        (getOverridePolicy: unit -> Task<ClassificationOverridePolicy>)
        (demandQueries: DemandManagement.DemandQueries)
        (ports: DemandPorts)
        (defaultLocationId: string)
        (ct: CancellationToken)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Seed projection read model from repository
            let! aggregates =
                repo.GetAll()
                |> TaskResult.ofTask
                |> TaskResult.mapError(fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

            let state = Projection.seedFromAggregates aggregates

            let validEventTypes =
                [ ArsIdentifiers.EnterpriseEvents.demandBehaviorClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandBehaviorAssignmentDto, DemandBehaviorAssignmentId> =
                createQueryService Projection.apply validEventTypes state "DemandBehaviorAssignment"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy getOverridePolicy deps

            // 4. Instantiate parent capability API
            let internalCommands = ClassifyDemand.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi internalCommands

            // 5. Wire workflow
            let workflowDeps: DemandBehaviorClassificationWorkflowDependencies =
                {
                    UnderstandingCodec = Medhavi.Foundation.Codec.json
                    BehaviorEventCodec = Medhavi.Foundation.Codec.json
                    DemandQueries = demandQueries
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    Ports = ports
                    ClassificationApi = internalCommands
                    DefaultLocationId = defaultLocationId
                }

            let! workflowSub: IDisposable =
                createDemandBehaviorClassificationWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createDemandBehaviorNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ workflowSub.Dispose; queryCtx.Dispose ]

            // 6. Lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll [ notifSub.Dispose; workflowSub.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
