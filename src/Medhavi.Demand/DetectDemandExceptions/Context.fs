namespace Medhavi.Demand.DetectDemandExceptions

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
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Model
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Policies
open Medhavi.Demand.DetectDemandExceptions.Workflows

/// CA-D-008 — Detect Demand Exceptions Composition Root
/// Public context exposing commands, queries, and lifecycle management for Detect Demand Exceptions
type Context =
    {
        Commands: DemandExceptionApi
        Queries: QueryService<DemandExceptionEvidenceDto, DemandExceptionEvidenceId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Detect Demand Exceptions context with all dependencies wired
    let create
        (repo: Repository<DemandExceptionEvidenceAggregate, DemandExceptionEvidenceId, DemandExceptionEvent>)
        (deps: EnvelopeStoreDependencies<DemandExceptionEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<DemandExceptionEvent, DemandExceptionEvidenceDto, DemandExceptionEvidenceId>)
        (getPolicy: unit -> Task<DemandExceptionEvidencePolicy>)
        (listQualityAssessments: unit -> Task<ForecastQualityAssessmentDto list>)
        (defaultScopeId: string)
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
                [ ArsIdentifiers.EnterpriseEvents.demandExceptionEvidenceEvaluated.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandExceptionEvidenceDto, DemandExceptionEvidenceId> =
                createQueryService Projection.apply validEventTypes state "DemandExceptionEvidence"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy deps

            // 4. Instantiate parent capability API
            let internalCommands = DetectDemandExceptions.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi internalCommands

            // 5. Wire workflow
            let workflowDeps: DemandExceptionWorkflowDependencies =
                {
                    QualityAlertCodec = Medhavi.Foundation.Codec.json
                    CriticalBehaviorCodec = Medhavi.Foundation.Codec.json
                    ExceptionEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    ListQualityAssessments = listQualityAssessments
                    ExceptionApi = internalCommands
                    DefaultScopeId = defaultScopeId
                }

            let! workflowSub: IDisposable =
                createDemandExceptionWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createDemandExceptionNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ workflowSub.Dispose; queryCtx.Dispose ]

            // 6. Lifecycle disposables (subscriptions before projections)
            let dispose () = BoundaryHelpers.disposeAll [ notifSub.Dispose; workflowSub.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
