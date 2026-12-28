namespace Medhavi.Demand.UnderstandDemand

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Medhavi.Demand.UnderstandDemand.DemandObservation.Model
open Medhavi.Demand.UnderstandDemand.DemandObservation.Policies
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding.Model
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding.Policies
open Medhavi.Demand.UnderstandDemand.Workflows

/// CA-D-001 Understand Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management for Understand Demand
type Context =
    {
        Commands: UnderstandDemandApis
        ObservationQueries: QueryService<DemandObservationDto, DemandObservationId>
        UnderstandingQueries: QueryService<DemandUnderstandingDto, PlanningScopeId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Understand Demand context with all child aggregates, projections, and workflows wired
    let create
        (obsRepo: Repository<DemandObservation, DemandObservationId, ObservationEvent>)
        (obsDeps: EnvelopeStoreDependencies<ObservationEvent>)
        (obsQueryService: CreateQueryService<ObservationEvent, DemandObservationDto, DemandObservationId>)
        (getObsPolicy: unit -> Task<DemandDataAcceptancePolicy>)
        (undRepo: Repository<DemandUnderstanding, PlanningScopeId, DemandUnderstandingEvent>)
        (undDeps: EnvelopeStoreDependencies<DemandUnderstandingEvent>)
        (undQueryService: CreateQueryService<DemandUnderstandingEvent, DemandUnderstandingDto, PlanningScopeId>)
        (getMaterialityPolicy: unit -> Task<MaterialityPolicy>)
        (getCadencePolicy: unit -> Task<CadencePolicy>)
        (publishKnowledge: KnowledgeRepresentation)
        (ports: DemandPorts)
        (defaultScopeId: string)
        (ct: CancellationToken)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Initialize Demand Observation projection
            let! obsAggregates: DemandObservation list =
                obsRepo.GetAll()
                |> TaskResult.ofTask
                |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

            let obsInitialState = DemandObservation.Projection.seedFromAggregates obsAggregates

            let obsValidEvents =
                [
                    ArsIdentifiers.EnterpriseEvents.demandObservationReceived.Id
                    ArsIdentifiers.EnterpriseEvents.demandObservationEvaluated.Id
                ]
                |> EnvelopeFilter.EventTypes

            let! obsQueryCtx: ProjectionContext<DemandObservationDto, DemandObservationId> =
                obsQueryService DemandObservation.Projection.apply obsValidEvents obsInitialState "DemandObservation"

            // 2. Initialize Demand Understanding projection
            let! undAggregates: DemandUnderstanding list =
                undRepo.GetAll()
                |> TaskResult.ofTask
                |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

            let undInitialState = DemandUnderstanding.Projection.seedFromAggregates undAggregates

            let undValidEvents =
                [
                    ArsIdentifiers.EnterpriseEvents.demandUnderstandingRevised.Id
                    ArsIdentifiers.EnterpriseEvents.demandUnderstandingPublished.Id
                ]
                |> EnvelopeFilter.EventTypes

            let! undQueryCtx: ProjectionContext<DemandUnderstandingDto, PlanningScopeId> =
                undQueryService DemandUnderstanding.Projection.apply undValidEvents undInitialState "DemandUnderstanding"
                |> BoundaryHelpers.orDisposeOnError [ obsQueryCtx.Dispose ]

            // 3. Instantiate Child Aggregate APIs
            let obsAggApi = DemandObservation.Capabilities.create obsRepo publishKnowledge getObsPolicy obsDeps ports

            let undAggApi =
                DemandUnderstanding.Capabilities.create
                    undRepo
                    publishKnowledge
                    getMaterialityPolicy
                    getCadencePolicy
                    undDeps
                    ports

            // 4. Instantiate Parent Capability API
            let capabilities = Capabilities.create obsAggApi undAggApi
            let apis = Capabilities.toPublicApi capabilities

            // 5. Wire workflow dependencies
            let workflowDeps: UnderstandDemandWorkflowDependencies =
                {
                    ObservationEventCodec = Medhavi.Foundation.Codec.json
                    UnderstandingEventCodec = Medhavi.Foundation.Codec.json
                    EnterprisePictureCodec = Medhavi.Foundation.Codec.json
                    ForecastPublishedCodec = Medhavi.Foundation.Codec.json
                    TraceCodec = obsDeps.TraceCodec
                    Subscribe = obsDeps.Subscribe
                    DispatchEnvelope = obsDeps.DispatchEnvelope
                    LoadObservation = obsRepo.Get
                    Apis = capabilities
                    DefaultScopeId = defaultScopeId
                }

            let! obsSub: IDisposable =
                createDemandObservationWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ undQueryCtx.Dispose; obsQueryCtx.Dispose ]

            let! epSub: IDisposable =
                createEnterprisePictureWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ obsSub.Dispose; undQueryCtx.Dispose; obsQueryCtx.Dispose ]

            let! undPubSub: IDisposable =
                createDemandUnderstandingPublishWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError
                    [ epSub.Dispose; obsSub.Dispose; undQueryCtx.Dispose; obsQueryCtx.Dispose ]

            let! notifSub: IDisposable =
                createNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError
                    [ undPubSub.Dispose; epSub.Dispose; obsSub.Dispose; undQueryCtx.Dispose; obsQueryCtx.Dispose ]

            // 6. Combine lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll
                    [ notifSub.Dispose; undPubSub.Dispose; epSub.Dispose; obsSub.Dispose; undQueryCtx.Dispose; obsQueryCtx.Dispose ]

            return
                {
                    Commands = apis
                    ObservationQueries = obsQueryCtx.QueryService
                    UnderstandingQueries = undQueryCtx.QueryService
                    Dispose = dispose
                }
        }
