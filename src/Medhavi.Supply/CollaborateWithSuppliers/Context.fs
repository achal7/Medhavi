namespace Medhavi.Supply.CollaborateWithSuppliers

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitment.Model
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitment.Decisions
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitmentAssessment.Model
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCommitmentAssessment.Policies
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCollaborationHealth.Model
open Medhavi.Supply.CollaborateWithSuppliers.SupplierCollaborationHealth.Policies

type Context =
    { Commands: CollaborateWithSuppliersApis
      CommitmentQueries: QueryService<SupplierCommitmentDto, SupplierCommitmentId>
      AssessmentQueries: QueryService<SupplierCommitmentAssessmentDto, SupplierId>
      HealthQueries: QueryService<SupplierCollaborationHealthAssessmentDto, SupplierCollaborationHealthAssessmentId>
      Dispose: unit -> unit }

/// CA-S-005 Collaborate with Suppliers Composition Root
module Context =

    let create
        (commitmentRepo: Repository<SupplierCommitment, SupplierCommitmentId, SupplierCommitmentEvent>)
        (commitmentDeps: EnvelopeStoreDependencies<SupplierCommitmentEvent>)
        (commitmentQueryService: CreateQueryService<SupplierCommitmentEvent, SupplierCommitmentDto, SupplierCommitmentId>)
        (assessmentRepo: Repository<SupplierCommitmentAssessment, SupplierId, SupplierCommitmentAssessmentEvent>)
        (assessmentDeps: EnvelopeStoreDependencies<SupplierCommitmentAssessmentEvent>)
        (assessmentQueryService: CreateQueryService<SupplierCommitmentAssessmentEvent, SupplierCommitmentAssessmentDto, SupplierId>)
        (healthRepo: Repository<SupplierCollaborationHealthAssessment, SupplierCollaborationHealthAssessmentId, SupplierCollaborationHealthEvent>)
        (healthDeps: EnvelopeStoreDependencies<SupplierCollaborationHealthEvent>)
        (healthQueryService: CreateQueryService<SupplierCollaborationHealthEvent, SupplierCollaborationHealthAssessmentDto, SupplierCollaborationHealthAssessmentId>)
        (supplierPolicy: SupplierCollaborationPolicy)
        (healthPolicy: SupplierCollaborationHealthPolicy)
        (publishKnowledge: KnowledgeRepresentation)
        (ports: SupplyPorts)
        (defaultSupplierId: string)
        (defaultItemId: string)
        (defaultScopeId: string)
        (defaultPeriodId: string)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Projections
            let! commitmentAggs: SupplierCommitment list =
                commitmentRepo.GetAll ()
                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let commitmentInitial = SupplierCommitment.Projection.seedFromAggregates commitmentAggs
            let commitmentFilter = [ ArsIdentifiers.EnterpriseEvents.supplierCommitmentChanged.Id ] |> EnvelopeFilter.EventTypes
            let! commitmentQueryCtx: ProjectionContext<SupplierCommitmentDto, SupplierCommitmentId> =
                commitmentQueryService SupplierCommitment.Projection.apply commitmentFilter commitmentInitial "SupplierCommitment"

            let! assessmentAggs: SupplierCommitmentAssessment list =
                assessmentRepo.GetAll ()
                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let assessmentInitial = SupplierCommitmentAssessment.Projection.seedFromAggregates assessmentAggs
            let assessmentFilter = [ ArsIdentifiers.EnterpriseEvents.supplierCommitmentAssessmentChanged.Id ] |> EnvelopeFilter.EventTypes
            let! assessmentQueryCtx: ProjectionContext<SupplierCommitmentAssessmentDto, SupplierId> =
                assessmentQueryService SupplierCommitmentAssessment.Projection.apply assessmentFilter assessmentInitial "SupplierCommitmentAssessment"

            let! healthAggs: SupplierCollaborationHealthAssessment list =
                healthRepo.GetAll ()
                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let healthInitial = SupplierCollaborationHealth.Projections.seedFromAggregates healthAggs
            let healthFilter = [ ArsIdentifiers.EnterpriseEvents.supplierCollaborationHealthAssessmentPublished.Id ] |> EnvelopeFilter.EventTypes
            let! healthQueryCtx: ProjectionContext<SupplierCollaborationHealthAssessmentDto, SupplierCollaborationHealthAssessmentId> =
                healthQueryService SupplierCollaborationHealth.Projections.apply healthFilter healthInitial "SupplierCollaborationHealthAssessment"

            // 2. Fact Providers (A5: refuse fabricated defaults when upstream telemetry/portfolio facts are missing)
            let factsProvider: SupplierCommitment.SupplierEvaluationFactsProvider =
                fun supplierId _itemId ->
                    taskResult {
                        let sid = SupplierId.value supplierId
                        let! (telemetryOpt: SupplierTelemetryFact option) = ports.GetSupplierTelemetry supplierId

                        match telemetryOpt with
                        | Some t ->
                            return
                                { AcknowledgeHours = t.AverageAcknowledgementHours
                                  CommitHours = t.AverageCommitmentHours
                                  HistoricalOtif = t.HistoricalOTIF
                                  IsCriticalItem = false
                                  ActiveRiskSignals = [] }
                        | None ->
                            return! TaskResult.fail(ApplicationError.Domain(DomainError.notFound("SupplierTelemetry", sid)))
                    }

            let assessmentFactsProvider: SupplierCommitmentAssessment.SupplierAssessmentFactsProvider =
                fun supplierId ->
                    taskResult {
                        let sid = SupplierId.value supplierId
                        let! portfolioOpt = ports.GetSupplierPortfolio supplierId
                        let! (telemetryOpt: SupplierTelemetryFact option) = ports.GetSupplierTelemetry supplierId

                        match portfolioOpt, telemetryOpt with
                        | Some portfolio, Some telemetry -> return (portfolio, telemetry)
                        | None, _ ->
                            return! TaskResult.fail(ApplicationError.Domain(DomainError.notFound("SupplierPortfolio", sid)))
                        | _, None ->
                            return! TaskResult.fail(ApplicationError.Domain(DomainError.notFound("SupplierTelemetry", sid)))
                    }

            let scopeAssessmentsProvider: SupplierCollaborationHealth.ScopeAssessmentsProvider =
                fun scopeId ->
                    taskResult {
                        let! suppliers = ports.GetScopeSuppliers scopeId

                        let! (assessments: Result<SupplierCommitmentAssessment option, RepositoryError> array) =
                            suppliers
                            |> List.map(fun sid -> assessmentRepo.Get sid)
                            |> Task.WhenAll
                            |> TaskResult.ofTaskValue

                        let folder
                            (accRes: Result<SupplierCommitmentAssessmentFact list, ApplicationError>)
                            (res: Result<SupplierCommitmentAssessment option, RepositoryError>)
                            =
                            match accRes, res with
                            | Error pf, _ -> Error pf
                            | Ok _, Error repoErr ->
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Database $"SupplierCommitmentAssessment.Get: %A{repoErr}"
                                    )
                                )
                            | Ok facts, Ok None -> Ok facts
                            | Ok facts, Ok(Some a) ->
                                let fact: SupplierCommitmentAssessmentFact =
                                    { SupplierId = a.SupplierId
                                      OnTimeDeliveryRate = a.OnTimeDeliveryRate
                                      AverageAcknowledgementHours = a.AverageAcknowledgementHours
                                      ActiveRiskSignalsCount = a.ActiveRiskSignals.Length
                                      AuthoritativeHealthState = a.AuthoritativeHealthState
                                      OverallConfidence = a.OverallConfidence }

                                Ok(fact :: facts)

                        return!
                            assessments
                            |> Array.fold folder (Ok [])
                            |> Result.map List.rev
                            |> TaskResult.ofResult
                    }

            // 3. Child Aggregate APIs
            let commitmentApi = SupplierCommitment.Capabilities.create commitmentRepo publishKnowledge commitmentDeps factsProvider
            let assessmentApi = SupplierCommitmentAssessment.Capabilities.create assessmentRepo publishKnowledge assessmentDeps assessmentFactsProvider supplierPolicy
            let healthApi = SupplierCollaborationHealth.Capabilities.create healthRepo publishKnowledge healthDeps scopeAssessmentsProvider healthPolicy

            // 4. Parent Capability API
            let internalApis =
                Capabilities.create
                    { CommitmentAggregate = commitmentApi
                      AssessmentAggregate = assessmentApi
                      HealthAggregate = healthApi }
            let apis = Capabilities.toPublicApi internalApis

            // 5. Background Workflows
            let wfDeps: CollaborateWithSuppliersWorkflowDependencies =
                { Subscribe = commitmentDeps.Subscribe
                  DispatchEnvelope = commitmentDeps.DispatchEnvelope
                  Apis = internalApis
                  DefaultSupplierId = defaultSupplierId
                  DefaultItemId = defaultItemId
                  DefaultScopeId = defaultScopeId
                  DefaultPeriodId = defaultPeriodId }

            let! (sub1: IDisposable) = Workflows.createCommitmentCollaborationWorkflow wfDeps CancellationToken.None
            let! (sub2: IDisposable) = Workflows.createHealthCadenceWorkflow wfDeps CancellationToken.None
            let! (sub3: IDisposable) = Workflows.createNotificationNodeWorkflow wfDeps CancellationToken.None

            let dispose () =
                commitmentQueryCtx.Dispose ()
                assessmentQueryCtx.Dispose ()
                healthQueryCtx.Dispose ()
                sub1.Dispose ()
                sub2.Dispose ()
                sub3.Dispose ()

            return
                { Commands = apis
                  CommitmentQueries = commitmentQueryCtx.QueryService
                  AssessmentQueries = assessmentQueryCtx.QueryService
                  HealthQueries = healthQueryCtx.QueryService
                  Dispose = dispose }
        }
