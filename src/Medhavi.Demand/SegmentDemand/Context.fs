namespace Medhavi.Demand.SegmentDemand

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
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Model
open Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment.Policies
open Medhavi.Demand.SegmentDemand.Workflows

/// CA-D-004 — Segment Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management for Segment Demand
type Context =
    {
        Commands: PlanningClassificationApi
        Queries: QueryService<PlanningClassificationDto, PlanningClassificationAssignmentId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Segment Demand context with all dependencies wired
    let create
        (repo: Repository<PlanningClassificationAssignment, PlanningClassificationAssignmentId, PlanningClassificationEvent>)
        (deps: EnvelopeStoreDependencies<PlanningClassificationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<PlanningClassificationEvent, PlanningClassificationDto, PlanningClassificationAssignmentId>)
        (getPolicy: unit -> Task<SegmentationPolicy>)
        (getOverridePolicy: unit -> Task<SegmentationOverridePolicy>)
        (demandQueries: DemandManagement.DemandQueries)
        (ports: DemandPorts)
        (ct: CancellationToken)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Seed projection read model from repository
            let! aggregates =
                repo.GetAll()
                |> TaskResult.ofTask
                |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

            let state = Projection.seedFromAggregates aggregates

            let validEventTypes =
                [ ArsIdentifiers.EnterpriseEvents.planningClassificationChanged.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<PlanningClassificationDto, PlanningClassificationAssignmentId> =
                createQueryService Projection.apply validEventTypes state "PlanningClassification"

            // 3. Instantiate child aggregate API
            let aggregateApi =
                Capabilities.create
                    repo
                    publishKnowledge
                    getPolicy
                    getOverridePolicy
                    deps
                    ports

            // 4. Instantiate parent capability API
            let capabilities = SegmentDemand.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi capabilities

            // 5. Wire workflow
            let workflowDeps: PlanningClassificationWorkflowDependencies =
                {
                    UnderstandingCodec = Medhavi.Foundation.Codec.json
                    ClassificationEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    Ports = ports
                    ClassificationApi = capabilities
                }

            let! workflowSub: IDisposable =
                createPlanningClassificationWorkflow workflowDeps demandQueries ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createPlanningClassificationNotificationNodeWorkflow workflowDeps ct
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
