/// CA-D-008 — Detect Demand Exceptions Composition Root
module Medhavi.Demand.DetectDemandExceptions.Context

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
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Model
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Policies
open Medhavi.Demand.DetectDemandExceptions.DemandExceptionEvidence.Projections
open Medhavi.Demand.DetectDemandExceptions.Workflows

/// Public context exposing commands, queries, and lifecycle management for Detect Demand Exceptions
type DemandExceptionContext =
    { Commands: DemandExceptionApi
      Queries: QueryService<DemandExceptionEvidenceDto, DemandExceptionEvidenceId>
      Dispose: unit -> unit }

/// Creates the complete Detect Demand Exceptions context with all dependencies wired
let create
    (repo: Repository<DemandExceptionEvidenceAggregate, DemandExceptionEvidenceId, DemandExceptionEvent>)
    (deps: EnvelopeStoreDependencies<DemandExceptionEvent>)
    (publishKnowledge: KnowledgeRepresentation)
    (createQueryService: CreateQueryService<DemandExceptionEvent, DemandExceptionEvidenceDto, DemandExceptionEvidenceId>)
    (getPolicy: unit -> Task<DemandExceptionEvidencePolicy>)
    (listQualityAssessments: unit -> Task<ForecastQualityAssessmentDto list>)
    (defaultScopeId: string)
    : TaskResult<DemandExceptionContext, ApplicationError> =
    taskResult {

        // 1. Seed projection read model from repository
        let! aggregates =
            repo.GetAll()
            |> TaskResult.ofTask
            |> TaskResult.mapError (fun repoErr -> Infrastructure(Database(sprintf "%A" repoErr)))

        let state = seedFromAggregates aggregates

        let validEventTypes =
            [ ArsIdentifiers.EnterpriseEvents.demandExceptionEvidenceEvaluated.Id ]
            |> EnvelopeFilter.EventTypes

        // 2. Initialize projection query service
        let! queryCtx: ProjectionContext<DemandExceptionEvidenceDto, DemandExceptionEvidenceId> =
            createQueryService apply validEventTypes state "DemandExceptionEvidence"

        // 3. Instantiate child aggregate API
        let aggregateApi =
            DemandExceptionEvidence.Capabilities.create
                repo
                publishKnowledge
                getPolicy
                deps

        // 4. Instantiate parent capability API
        let commands = Capabilities.create aggregateApi

        // 5. Wire workflow
        let workflowDeps: DemandExceptionWorkflowDependencies =
            { QualityAlertCodec = Medhavi.Foundation.Codec.json
              CriticalBehaviorCodec = Medhavi.Foundation.Codec.json
              ExceptionEventCodec = Medhavi.Foundation.Codec.json
              Subscribe = deps.Subscribe
              DispatchEnvelope = deps.DispatchEnvelope
              ListQualityAssessments = listQualityAssessments
              ExceptionApi = commands
              DefaultScopeId = defaultScopeId }

        let! workflowSub: IDisposable =
            createDemandExceptionWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError (fun err ->
                Infrastructure(EventStore($"Failed to create demand exception workflow: {err}")))

        let! notifSub: IDisposable =
            createDemandExceptionNotificationNodeWorkflow workflowDeps CancellationToken.None
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError (fun err ->
                Infrastructure(EventStore($"Failed to create demand exception notification workflow: {err}")))

        // 6. Lifecycle disposables
        let dispose () =
            queryCtx.Dispose()
            workflowSub.Dispose()
            notifSub.Dispose()

        return
            { Commands = commands
              Queries = queryCtx.QueryService
              Dispose = dispose }
    }
