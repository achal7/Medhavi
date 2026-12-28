namespace Medhavi.Demand.LearnFromDemand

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
open Medhavi.Demand.LearnFromDemand.DemandLearning
open Medhavi.Demand.LearnFromDemand.DemandLearning.Model
open Medhavi.Demand.LearnFromDemand.Workflows

/// CA-D-010 Learn From Demand Composition Root
/// Public context exposing commands, queries, and lifecycle management
type Context =
    {
        Commands: DemandLearningApi
        Queries: QueryService<DemandLearningDto, DemandLearningId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Learn From Demand context with all dependencies wired
    let create
        (repo: Repository<DemandLearning, DemandLearningId, DemandLearningEvent>)
        (deps: EnvelopeStoreDependencies<DemandLearningEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService: CreateQueryService<DemandLearningEvent, DemandLearningDto, DemandLearningId>)
        (getPolicy: unit -> Task<Policies.LearningAnalysisPolicy>)
        (ports: DemandPorts)
        (listQualityAssessments: unit -> Task<ForecastQualityAssessmentDto list>)
        (listDemandExceptions: unit -> Task<DemandExceptionEvidenceDto list>)
        (listPlanningClassifications: unit -> Task<PlanningClassificationDto list>)
        (listForecastPublications: unit -> Task<ForecastPublicationDto list>)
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
                [ ArsIdentifiers.EnterpriseEvents.demandLearningEstablished.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandLearningDto, DemandLearningId> =
                createQueryService Projection.apply validEventTypes state "DemandLearning"

            // 3. Instantiate child aggregate API
            let aggregateApi = Capabilities.create repo publishKnowledge getPolicy deps ports

            // 4. Instantiate parent capability API
            let capabilities = Medhavi.Demand.LearnFromDemand.Capabilities.create aggregateApi
            let commands = Medhavi.Demand.LearnFromDemand.Capabilities.toPublicApi capabilities

            // 5. Wire FS-D-017: Establish Demand Learning workflow & Notification Node
            let workflowDeps: DemandLearningWorkflowDependencies =
                {
                    QualityAlertCodec = Medhavi.Foundation.Codec.json
                    ExceptionDetectionCodec = Medhavi.Foundation.Codec.json
                    LearningEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    ListQualityAssessments = listQualityAssessments
                    ListDemandExceptions = listDemandExceptions
                    ListPlanningClassifications = listPlanningClassifications
                    ListForecastPublications = listForecastPublications
                    LearningApi = capabilities
                }

            let! workflowSubscription: IDisposable =
                createDemandLearningWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createDemandLearningNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ workflowSubscription.Dispose; queryCtx.Dispose ]

            // 6. Combine lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll [ notifSub.Dispose; workflowSubscription.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
