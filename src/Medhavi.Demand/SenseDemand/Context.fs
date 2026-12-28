namespace Medhavi.Demand.SenseDemand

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
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Model
open Medhavi.Demand.SenseDemand.Workflows

/// CA-D-003 Sense Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management
type Context =
    {
        Commands: DemandBehaviorAssessmentApi
        Queries: QueryService<DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Sense Demand context with all dependencies wired
    let create
        (repo: Repository<DemandBehaviorAssessment, DemandBehaviorAssessmentId, DemandBehaviorEvent>)
        (deps: EnvelopeStoreDependencies<DemandBehaviorEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<DemandBehaviorEvent, DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId>)
        (getSensingPolicy: unit -> Task<Policies.DemandSensingPolicy>)
        (getTriggerPolicy: unit -> Task<Policies.ForecastRefreshTriggerPolicy>)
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
                [
                    ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
                    ArsIdentifiers.EnterpriseEvents.criticalDemandBehaviorDetected.Id
                ]
                |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId> =
                createQueryService Projection.apply validEventTypes state "DemandBehaviorAssessment"

            // 3. Instantiate child aggregate API
            let aggregateApi =
                Capabilities.create
                    repo
                    publishKnowledge
                    getSensingPolicy
                    getTriggerPolicy
                    deps
                    ports

            // 4. Instantiate parent capability API
            let capabilities = SenseDemand.Capabilities.create aggregateApi
            let commands = SenseDemand.Capabilities.toPublicApi capabilities

            // 5. Wire workflows
            let workflowDeps: SenseDemandWorkflowDependencies =
                {
                    BehaviorEventCodec = Medhavi.Foundation.Codec.json
                    ObservationAcceptedCodec = Medhavi.Foundation.Codec.json
                    UnderstandingPublishedCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    Ports = ports
                    CapabilityApi = capabilities
                    ListExistingAssessments = queryCtx.QueryService.GetAll
                }

            let! notifEscSub: IDisposable =
                createBehaviorNotificationAndEscalationWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! obsSub: IDisposable =
                createDemandObservationSensingWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ notifEscSub.Dispose; queryCtx.Dispose ]

            let! baselineSub: IDisposable =
                createBaselineRefreshWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ obsSub.Dispose; notifEscSub.Dispose; queryCtx.Dispose ]

            // 6. Combine lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll [ baselineSub.Dispose; obsSub.Dispose; notifEscSub.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
