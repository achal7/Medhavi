namespace Medhavi.Promise.MeasurePerformance

open System
open System.Threading
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Medhavi.Promise.MeasurePerformance.PromiseQualityAssessment
open Medhavi.Promise.MeasurePerformance.PromiseQualityAssessment.Model
open Medhavi.Promise.MeasurePerformance.PromiseQualityAssessment.Policies

/// CA-P-010 Measure Promise Performance & Service Quality — Composition Root
type Context =
    { Commands: PromiseQualityApi
      QualityQueries: QueryService<PromiseQualityAssessmentDto, PromiseQualityAssessmentId>
      Dispose: unit -> unit }

module Context =
    let create
        (repo: Repository<PromiseQualityAssessment, PromiseQualityAssessmentId, CommitmentQualityEvent>)
        (deps: EnvelopeStoreDependencies<CommitmentQualityEvent>)
        (queryService: CreateQueryService<CommitmentQualityEvent, PromiseQualityAssessmentDto, PromiseQualityAssessmentId>)
        (policy: SlaMeasurementPolicy)
        (publishKnowledge: KnowledgeRepresentation)
        : TaskResult<Context, ApplicationError> =
        taskResult {
            let! aggregates =
                repo.GetAll ()
                |> TaskResult.ofTask
                |> TaskResult.mapError (fun err -> Infrastructure(Database $"%A{err}"))

            let initialState = Projection.seedFromAggregates aggregates

            let validEvents =
                [ ArsIdentifiers.EnterpriseEvents.commitmentQualityAudited.Id
                  ArsIdentifiers.EnterpriseEvents.commitmentDisputeRecorded.Id ]
                |> EnvelopeFilter.EventTypes

            let! queryCtx: ProjectionContext<PromiseQualityAssessmentDto, PromiseQualityAssessmentId> =
                queryService Projection.apply validEvents initialState ArsIdentifiers.SemanticObjects.promiseQualityAssessment.Id

            let aggApi = Capabilities.create repo publishKnowledge policy deps
            let parentApi = Capabilities.createApi aggApi

            // Auditing workflow detached and fake DispatchNotification sink removed (Q6b Option A);
            // tracked in Documents/Unratified_Dependencies_And_Backlog.md.
            let dispose () =
                queryCtx.Dispose ()

            return
                { Commands = parentApi
                  QualityQueries = queryCtx.QueryService
                  Dispose = dispose }
        }
