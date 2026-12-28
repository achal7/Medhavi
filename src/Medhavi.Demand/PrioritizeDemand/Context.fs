namespace Medhavi.Demand.PrioritizeDemand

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
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment
open Medhavi.Demand.PrioritizeDemand.PlanningPriorityAssignment.Model
open Medhavi.Demand.PrioritizeDemand.Workflows

/// CA-D-006 — Prioritize Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management for Prioritize Demand
type Context =
    {
        Commands: PlanningPriorityApi
        Queries: QueryService<PlanningPriorityDto, PlanningPriorityAssignmentId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Prioritize Demand context with all dependencies wired
    let create
        (repo: Repository<PlanningPriorityAssignment, PlanningPriorityAssignmentId, PlanningPriorityEvent>)
        (deps: EnvelopeStoreDependencies<PlanningPriorityEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService: CreateQueryService<PlanningPriorityEvent, PlanningPriorityDto, PlanningPriorityAssignmentId>)
        (getPolicy: unit -> Task<Policies.PrioritizationPolicy>)
        (getOverridePolicy: unit -> Task<Policies.PrioritizationOverridePolicy>)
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
                [ ArsIdentifiers.EnterpriseEvents.planningPriorityChanged.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<PlanningPriorityDto, PlanningPriorityAssignmentId> =
                createQueryService Projection.apply validEventTypes state "PlanningPriorityAssignment"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy getOverridePolicy deps ports

            // 4. Instantiate parent capability API
            let capabilities = PrioritizeDemand.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi capabilities

            // 5. Wire workflow
            let workflowDeps: PlanningPriorityWorkflowDependencies =
                {
                    PlanningClassificationCodec = Medhavi.Foundation.Codec.json
                    BehaviorClassificationCodec = Medhavi.Foundation.Codec.json
                    PriorityEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    PriorityApi = capabilities
                }

            let! workflowSub: IDisposable =
                createPlanningPriorityWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createPlanningPriorityNotificationNodeWorkflow workflowDeps ct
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
