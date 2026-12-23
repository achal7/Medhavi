namespace Medhavi.Supply.ManageCapacity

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
open Medhavi.Supply.ManageCapacity.CapacityHealth.Model
open Medhavi.Supply.ManageCapacity.CapacityHealth.Policies
open Medhavi.Supply.ManageCapacity.CapacityPosition.Model
open Medhavi.Supply.ManageCapacity.CapacityPosition.Policies

type Context =
    { Commands: ManageCapacityApis
      PositionQueries: QueryService<CapacityPositionAssessmentDto, PhysicalResourceId>
      HealthQueries: QueryService<CapacityHealthAssessmentDto, CapacityHealthAssessmentId>
      Dispose: unit -> unit }

/// CA-S-004 Manage Capacity Composition Root
module Context =

    let create
        (positionRepo: Repository<CapacityPositionAssessment, PhysicalResourceId, CapacityPositionEvent>)
        (positionDeps: EnvelopeStoreDependencies<CapacityPositionEvent>)
        (positionQueryService: CreateQueryService<CapacityPositionEvent, CapacityPositionAssessmentDto, PhysicalResourceId>)
        (healthRepo: Repository<CapacityHealthAssessment, CapacityHealthAssessmentId, CapacityHealthEvent>)
        (healthDeps: EnvelopeStoreDependencies<CapacityHealthEvent>)
        (healthQueryService: CreateQueryService<CapacityHealthEvent, CapacityHealthAssessmentDto, CapacityHealthAssessmentId>)
        (positionPolicy: CapacityManagementPolicy)
        (healthPolicy: CapacityHealthPolicy)
        (publishKnowledge: KnowledgeRepresentation)
        (ports: SupplyPorts)
        (defaultResourceId: string)
        (defaultScopeId: string)
        (defaultPeriodId: string)
        : TaskResult<Context, ApplicationError> =
        taskResult {

            // 1. Projections
            let! posAggs: CapacityPositionAssessment list =
                positionRepo.GetAll ()
                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let posInitial = CapacityPosition.Projection.seedFromAggregates posAggs
            let posFilter = [ ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id ] |> EnvelopeFilter.EventTypes
            let! posQueryCtx: ProjectionContext<CapacityPositionAssessmentDto, PhysicalResourceId> =
                positionQueryService CapacityPosition.Projection.apply posFilter posInitial "CapacityPosition"

            let! healthAggs: CapacityHealthAssessment list =
                healthRepo.GetAll ()
                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

            let healthInitial = CapacityHealth.Projection.seedFromAggregates healthAggs
            let healthFilter = [ ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id ] |> EnvelopeFilter.EventTypes
            let! healthQueryCtx: ProjectionContext<CapacityHealthAssessmentDto, CapacityHealthAssessmentId> =
                healthQueryService CapacityHealth.Projection.apply healthFilter healthInitial "CapacityHealth"

            // 2. Scope Positions Provider for Health synthesis
            let scopePositionsProvider: CapacityHealth.ScopePositionsTaskProvider =
                fun scopeId ->
                    taskResult {
                        let! resourceIds = ports.GetScopeResources scopeId

                        let! (assessments: Result<CapacityPositionAssessment option, RepositoryError> array) =
                            resourceIds
                            |> List.map(fun rid -> positionRepo.Get rid)
                            |> Task.WhenAll
                            |> TaskResult.ofTaskValue

                        let! (facts: CapacityPositionFact list) =
                            assessments
                            |> Array.fold
                                (fun accRes res ->
                                    match accRes, res with
                                    | Error e, _ -> Error e
                                    | Ok _, Error repoErr ->
                                        Error(
                                            ApplicationError.Infrastructure(
                                                InfrastructureError.Database $"CapacityPositionAssessment.Get: %A{repoErr}"
                                            )
                                        )
                                    | Ok acc, Ok None -> Ok acc
                                    | Ok acc, Ok(Some a) ->
                                        Ok(
                                            {
                                                ResourceId = a.ResourceId
                                                EffectiveUtilization = a.EffectiveUtilization
                                                UtilizationStatus = a.UtilizationStatus
                                                ConstraintStatus = a.ConstraintStatus
                                                BottleneckStatus = a.BottleneckStatus
                                                HasSinglePointOfFailureRisk = a.HasSinglePointOfFailureRisk
                                                ChangeEventsCount = a.ChangeHistory.Length
                                                AvailableCapacityHours = a.AvailableCapacityHours
                                                CurrentCommittedHours = a.CurrentCommittedHours
                                                ProjectedPlannedHours = a.ProjectedPlannedHours
                                            }
                                            :: acc
                                        ))
                                (Ok [])
                            |> Result.map List.rev
                            |> TaskResult.ofResult

                        return facts
                    }

            // 3. Child Aggregate APIs
            let posApi = CapacityPosition.Capabilities.create positionRepo publishKnowledge positionDeps ports positionPolicy
            let healthApi = CapacityHealth.Capabilities.create healthRepo publishKnowledge healthPolicy healthDeps ports scopePositionsProvider

            // 4. Parent Capability API
            let internalApis = Capabilities.create posApi healthApi
            let apis = Capabilities.toPublicApi internalApis

            // 5. Background Workflows
            let wfDeps: ManageCapacityWorkflowDependencies =
                { Subscribe = positionDeps.Subscribe
                  DispatchEnvelope = positionDeps.DispatchEnvelope
                  Apis = internalApis
                  DefaultResourceId = defaultResourceId
                  DefaultScopeId = defaultScopeId
                  DefaultPeriodId = defaultPeriodId }

            // Position update workflow detached (Q6b Option A): no-op subscription tracked in Documents/Unratified_Dependencies_And_Backlog.md.
            let! (sub2: IDisposable) = Workflows.createHealthAssessmentWorkflow wfDeps CancellationToken.None
            let! (sub3: IDisposable) = Workflows.createNotificationNodeWorkflow wfDeps CancellationToken.None

            let dispose () =
                posQueryCtx.Dispose ()
                healthQueryCtx.Dispose ()
                sub2.Dispose ()
                sub3.Dispose ()

            return
                { Commands = apis
                  PositionQueries = posQueryCtx.QueryService
                  HealthQueries = healthQueryCtx.QueryService
                  Dispose = dispose }
        }
