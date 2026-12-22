/// CA-D-003 Sense Demand Composition Root
module Medhavi.Demand.SenseDemand.Context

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
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Model
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Policies
open Medhavi.Demand.SenseDemand.DemandBehaviorAssessment.Projections
open Medhavi.Demand.SenseDemand.Workflows

/// Public context exposing commands, queries, and lifecycle management
type SenseDemandContext =
    { Commands: DemandBehaviorAssessmentApi
      Queries: QueryService<DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId>
      Dispose: unit -> unit }

/// Creates the complete Sense Demand context with all dependencies wired
let create
    (repo: Repository<DemandBehaviorAssessment, DemandBehaviorAssessmentId, DemandBehaviorEvent>)
    (deps: EnvelopeStoreDependencies<DemandBehaviorEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (createQueryService: CreateQueryService<DemandBehaviorEvent, DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId>)
    (getSensingPolicy: unit -> Task<DemandSensingPolicy>)
    (getTriggerPolicy: unit -> Task<ForecastRefreshTriggerPolicy>)
    (ports: DemandPorts)
    : TaskResult<SenseDemandContext, ApplicationError> =
    taskResult {

        // 1. Seed projection read model from repository
        let! aggregates =
            repo.GetAll()
            |> TaskResult.ofTask
            |> TaskResult.mapError(fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

        let state = seedFromAggregates aggregates

        let validEventTypes =
            [ ArsIdentifiers.EnterpriseEvents.demandBehaviorChanged.Id
              ArsIdentifiers.EnterpriseEvents.criticalDemandBehaviorDetected.Id ]
            |> EnvelopeFilter.EventTypes

        // 2. Initialize projection query service
        let! queryCtx: ProjectionContext<DemandBehaviorAssessmentDto, DemandBehaviorAssessmentId> =
            createQueryService apply validEventTypes state "DemandBehaviorAssessment"

        // 3. Instantiate child aggregate API
        let aggregateApi =
            DemandBehaviorAssessment.Capabilities.create
                repo
                publishKnowledge
                getSensingPolicy
                getTriggerPolicy
                deps
                ports

        // 4. Instantiate parent capability API
        let commands = Capabilities.create aggregateApi

        // 5. Wire workflows
        let workflowDeps: SenseDemandWorkflowDependencies =
            { BehaviorEventCodec = Medhavi.Foundation.Codec.json
              ObservationAcceptedCodec = Medhavi.Foundation.Codec.json
              UnderstandingPublishedCodec = Medhavi.Foundation.Codec.json
              Subscribe = deps.Subscribe
              DispatchEnvelope = deps.DispatchEnvelope
              Ports = ports
              CapabilityApi = commands
              ListExistingAssessments = queryCtx.QueryService.GetAll }

        let! notifEscSub: IDisposable =
            createBehaviorNotificationAndEscalationWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(EventStore($"Failed to create sense demand notification/escalation workflow: {err}")))

        let! obsSub: IDisposable =
            createDemandObservationSensingWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(EventStore($"Failed to create observation sensing workflow: {err}")))

        let! baselineSub: IDisposable =
            createBaselineRefreshWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun err ->
                Infrastructure(EventStore($"Failed to create baseline refresh workflow: {err}")))

        // 6. Combine lifecycle disposables
        let dispose () =
            queryCtx.Dispose()
            notifEscSub.Dispose()
            obsSub.Dispose()
            baselineSub.Dispose()

        return
            { Commands = commands
              Queries = queryCtx.QueryService
              Dispose = dispose }
    }
