namespace Medhavi.Demand.EvaluateDemandQuality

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
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment
open Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment.Model
open Medhavi.Demand.EvaluateDemandQuality.Workflows

/// CA-D-007 — Evaluate Demand Quality Composition Root
/// Public context exposing commands, queries, and lifecycle management for Evaluate Demand Quality
type Context =
    {
        Commands: ForecastQualityApi
        Queries: QueryService<ForecastQualityAssessmentDto, ForecastQualityAssessmentId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Evaluate Demand Quality context with all dependencies wired
    let create
        (repo: Repository<ForecastQualityAssessment, ForecastQualityAssessmentId, ForecastQualityEvent>)
        (deps: EnvelopeStoreDependencies<ForecastQualityEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<ForecastQualityEvent, ForecastQualityAssessmentDto, ForecastQualityAssessmentId>)
        (getPolicy: unit -> Task<Policies.ForecastMeasurementPolicy>)
        (demandQueries: DemandManagement.DemandQueries)
        (ports: DemandPorts)
        (tryGetForecastPublication: ForecastPublicationId -> Task<ForecastPublicationDto option>)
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
                [ ArsIdentifiers.EnterpriseEvents.forecastQualityAssessmentPublished.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<ForecastQualityAssessmentDto, ForecastQualityAssessmentId> =
                createQueryService Projection.apply validEventTypes state "ForecastQualityAssessment"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy deps

            // 4. Instantiate parent capability API
            let internalCommands = Medhavi.Demand.EvaluateDemandQuality.Capabilities.create aggregateApi
            let commands = Medhavi.Demand.EvaluateDemandQuality.Capabilities.toPublicApi internalCommands

            // 5. Wire workflow
            let workflowDeps: ForecastQualityWorkflowDependencies =
                {
                    ForecastPublishedCodec = Medhavi.Foundation.Codec.json
                    QualityEventCodec = Medhavi.Foundation.Codec.json
                    DemandQueries = demandQueries
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    Ports = ports
                    TryGetForecastPublication = tryGetForecastPublication
                    QualityApi = internalCommands
                }

            let! workflowSub: IDisposable =
                createForecastQualityWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createForecastQualityNotificationNodeWorkflow workflowDeps ct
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
