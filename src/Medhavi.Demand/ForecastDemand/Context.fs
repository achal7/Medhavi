namespace Medhavi.Demand.ForecastDemand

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
open Medhavi.Demand.ForecastDemand.ForecastPublication.Model
open Medhavi.Demand.ForecastDemand.ForecastPublication.Policies
open Medhavi.Demand.ForecastDemand.Workflows

/// CA-D-002 Forecast Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management
type Context =
    {
        Commands: ForecastPublicationApi
        Queries: QueryService<ForecastPublicationDto, ForecastPublicationId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Forecast Demand context with all dependencies wired
    let create
        (repo: Repository<ForecastPublication, ForecastPublicationId, ForecastPublicationEvent>)
        (deps: EnvelopeStoreDependencies<ForecastPublicationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService: CreateQueryService<ForecastPublicationEvent, ForecastPublicationDto, ForecastPublicationId>)
        (getModelGovernancePolicy: unit -> Task<ForecastModelGovernancePolicy>)
        (getUnforecastablePolicy: unit -> Task<UnforecastableSeriesPolicy>)
        (getPublicationGovernancePolicy: unit -> Task<ForecastPublicationGovernancePolicy>)
        (getOverridePolicy: unit -> Task<ForecastOverrideAuthorizationPolicy>)
        (getModelParamsPolicy: unit -> Task<ForecastModelParametersPolicy>)
        (demandQueries: DemandManagement.DemandQueries)
        (ports: DemandPorts)
        (defaultScopeId: string)
        (ct: CancellationToken)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Seed projection read model from repository
            let! aggregates: ForecastPublication list =
                repo.GetAll()
                |> TaskResult.ofTask
                |> TaskResult.mapError(fun repoErr -> Infrastructure(Database $"%A{repoErr}"))

            let state = ForecastPublication.Projection.seedFromAggregates aggregates

            let validEventTypes =
                [
                    ArsIdentifiers.EnterpriseEvents.forecastCycleEstablished.Id
                    ArsIdentifiers.EnterpriseEvents.championModelSelected.Id
                    ArsIdentifiers.EnterpriseEvents.forecastProjectionProduced.Id
                    ArsIdentifiers.EnterpriseEvents.forecastOverrideRecorded.Id
                    ArsIdentifiers.EnterpriseEvents.forecastPublicationPublished.Id
                ]
                |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<ForecastPublicationDto, ForecastPublicationId> =
                createQueryService ForecastPublication.Projection.apply validEventTypes state "ForecastPublication"

            // 3. Instantiate child aggregate API
            let aggregateApi =
                ForecastPublication.Capabilities.create
                    repo
                    publishKnowledge
                    getModelGovernancePolicy
                    getUnforecastablePolicy
                    getPublicationGovernancePolicy
                    getOverridePolicy
                    getModelParamsPolicy
                    deps
                    demandQueries
                    ports

            // 4. Instantiate parent capability API
            let internalCommands = Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi internalCommands

            // 5. Wire workflow dependencies
            let workflowDeps: ForecastDemandWorkflowDependencies =
                {
                    CriticalBehaviorCodec = Medhavi.Foundation.Codec.json
                    PublicationEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    ForecastApi = internalCommands
                    DefaultScopeId = defaultScopeId
                }

            let! critSub: IDisposable =
                createCriticalDemandForecastWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! autoPubSub: IDisposable =
                createForecastAutoPublishWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ critSub.Dispose; queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createForecastNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ autoPubSub.Dispose; critSub.Dispose; queryCtx.Dispose ]

            // 6. Combine lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll [ notifSub.Dispose; autoPubSub.Dispose; critSub.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
