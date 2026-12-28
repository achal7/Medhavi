namespace Medhavi.Demand.ModelDemandInterventions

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
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact
open Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact.Model
open Medhavi.Demand.ModelDemandInterventions.Workflows

/// CA-D-011 Model Demand Interventions Composition Root
/// Public context exposing commands, queries, and lifecycle management
type Context =
    {
        Commands: DemandInterventionApi
        Queries: QueryService<DemandInterventionImpactDto, DemandInterventionImpactId>
        Dispose: unit -> unit
    }

module Context =
    /// Creates the complete Model Demand Interventions context with all dependencies wired
    let create
        (repo: Repository<DemandInterventionImpact, DemandInterventionImpactId, DemandInterventionImpactEvent>)
        (deps: EnvelopeStoreDependencies<DemandInterventionImpactEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (createQueryService:
            CreateQueryService<DemandInterventionImpactEvent, DemandInterventionImpactDto, DemandInterventionImpactId>)
        (getPolicy: unit -> Task<Policies.InterventionModelingGovernancePolicy>)
        (ports: DemandPorts)
        (defaultItemId: string)
        (defaultLocationId: string)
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
                [ ArsIdentifiers.EnterpriseEvents.demandInterventionImpactPublished.Id ] |> EnvelopeFilter.EventTypes

            // 2. Initialize projection query service
            let! queryCtx: ProjectionContext<DemandInterventionImpactDto, DemandInterventionImpactId> =
                createQueryService Projection.apply validEventTypes state "DemandInterventionImpact"

            // 3. Instantiate child aggregate API
            let aggregateApi = DemandInterventionImpact.Capabilities.create repo publishKnowledge getPolicy deps ports

            // 4. Instantiate parent capability API
            let capabilities = ModelDemandInterventions.Capabilities.create aggregateApi
            let commands = Capabilities.toPublicApi capabilities

            // 5. Wire workflow dependencies
            let workflowDeps: DemandInterventionWorkflowDependencies =
                {
                    ScenarioAdjustmentCodec = Medhavi.Foundation.Codec.json
                    ImpactEventCodec = Medhavi.Foundation.Codec.json
                    Subscribe = deps.Subscribe
                    DispatchEnvelope = deps.DispatchEnvelope
                    CapabilityApi = capabilities
                }

            let! assessSub: IDisposable =
                createDemandInterventionAssessmentWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ queryCtx.Dispose ]

            let! pubSub: IDisposable =
                createDemandInterventionPublishWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ assessSub.Dispose; queryCtx.Dispose ]

            let! notifSub: IDisposable =
                createDemandInterventionNotificationNodeWorkflow workflowDeps ct
                |> BoundaryHelpers.orDisposeOnError [ pubSub.Dispose; assessSub.Dispose; queryCtx.Dispose ]

            // 6. Combine lifecycle disposables (subscriptions before projections)
            let dispose () =
                BoundaryHelpers.disposeAll [ notifSub.Dispose; pubSub.Dispose; assessSub.Dispose; queryCtx.Dispose ]

            return
                {
                    Commands = commands
                    Queries = queryCtx.QueryService
                    Dispose = dispose
                }
        }
