namespace Medhavi.Demand.ExplainDemand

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
open Medhavi.Demand.ExplainDemand.DemandExplanation
open Medhavi.Demand.ExplainDemand.DemandExplanation.Model
open Medhavi.Demand.ExplainDemand.DemandExplanation.Ports
open Medhavi.Demand.ExplainDemand.Workflows

/// CA-D-009 — Explain Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management for Explain Demand
type Context =
    {
        Commands: DemandExplanationApi
        Queries: QueryService<DemandExplanationDto, DemandExplanationId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Explain Demand context with all dependencies wired
    let create
        (repo: Repository<DemandExplanation, DemandExplanationId, DemandExplanationEvent>)
        (deps: EnvelopeStoreDependencies<DemandExplanationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService: CreateQueryService<DemandExplanationEvent, DemandExplanationDto, DemandExplanationId>)
        (getPolicy: unit -> Task<Policies.ExplanationGovernancePolicy>)
        (explainPorts: ExplainDemandPorts)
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
                [ ArsIdentifiers.EnterpriseEvents.demandExplanationEstablished.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandExplanationDto, DemandExplanationId> =
                createQueryService Projection.apply validEventTypes state "DemandExplanation"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy deps explainPorts

            // 4. Instantiate parent capability API
            let internalCommands = ExplainDemand.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi internalCommands

            // 5. Wire workflow
            let workflowDeps: DemandExplanationWorkflowDependencies =
                {
                    ForecastPublishedCodec = Medhavi.Foundation.Codec.json
                    QualityAlertCodec = Medhavi.Foundation.Codec.json
                    CriticalBehaviorCodec = Medhavi.Foundation.Codec.json
                    ExceptionDetectionCodec = Medhavi.Foundation.Codec.json
                    ExplanationEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    ExplanationApi = internalCommands
                }

            let! workflowSub: IDisposable =
                createDemandExplanationWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createDemandExplanationNotificationNodeWorkflow workflowDeps ct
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
