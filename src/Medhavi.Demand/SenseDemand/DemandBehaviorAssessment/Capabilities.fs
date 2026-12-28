namespace Medhavi.Demand.SenseDemand.DemandBehaviorAssessment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Model
open Policies

/// SE-D-004 Demand Behavior Assessment Child Aggregate Capabilities API
type Capabilities =
    {
        InitializeBaseline: InitializeBaselineReq -> Task<Result<DemandBehaviorAssessment, ApplicationError>>
        RefreshBaseline: RefreshBaselineReq -> Task<Result<DemandBehaviorAssessment, ApplicationError>>
        EvaluateSignal: EvaluateDemandSignalReq -> Task<Result<DemandBehaviorAssessment, ApplicationError>>
        EvaluateForecastRefresh:
            EvaluateForecastRefreshReq -> Task<Result<ForecastRefreshDecisionDto, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<DemandBehaviorAssessment, DemandBehaviorAssessmentId, DemandBehaviorEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getSensingPolicy: unit -> Task<DemandSensingPolicy>)
        (getTriggerPolicy: unit -> Task<ForecastRefreshTriggerPolicy>)
        (deps: AggregateStages.EnvelopeStoreDependencies<DemandBehaviorEvent>)
        (ports: DemandPorts)
        : Capabilities =

        let runAssessmentCmd getId behavior cmd =
            let pipeline = CommandPipeline.create repo getId behavior deps
            runPipeline pipeline publishKnowledge id cmd

        let initializeBaseline (req: InitializeBaselineReq) : Task<Result<DemandBehaviorAssessment, ApplicationError>> =
            taskResult {
                let! cmd: InitializeBaselineCmd = liftValidation(ACL.toInitializeBaselineCmd req)
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value
                return! runAssessmentCmd (fun (c: InitializeBaselineCmd) -> c.AssessmentId) Behaviors.initializeBaseline cmd
            }

        let refreshBaseline (req: RefreshBaselineReq) : Task<Result<DemandBehaviorAssessment, ApplicationError>> =
            taskResult {
                let! cmd: RefreshBaselineCmd = liftValidation(ACL.toRefreshBaselineCmd req)
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value
                return! runAssessmentCmd (fun (c: RefreshBaselineCmd) -> c.AssessmentId) Behaviors.refreshBaseline cmd
            }

        let evaluateSignal (req: EvaluateDemandSignalReq) : Task<Result<DemandBehaviorAssessment, ApplicationError>> =
            taskResult {
                // Step 1: Lift applicative validation
                let! cmd: EvaluateSignalCmd = liftValidation(ACL.toEvaluateSignalCmd req)

                // Step 2: Ensure Item and Location exist
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value

                // Step 3: Ensure aggregate baseline is established (FS-D-009 Step 1 & PO-D-031)
                let! existingOpt: DemandBehaviorAssessment option =
                    repo.Get cmd.AssessmentId |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                do!
                    match existingOpt with
                    | Some _ -> TaskResult.return'()
                    | None ->
                        taskResult {
                            let! baselineOpt = ports.GetBaseline cmd.Item cmd.Location

                            match baselineOpt with
                            | Some(mean, stdDev) ->
                                let initCmd: InitializeBaselineCmd =
                                    {
                                        AssessmentId = cmd.AssessmentId
                                        Item = cmd.Item
                                        Location = cmd.Location
                                        BaselineMean = mean
                                        BaselineStdDev = stdDev
                                    }

                                let initPipeline =
                                    CommandPipeline.create
                                        repo
                                        (fun (c: InitializeBaselineCmd) -> c.AssessmentId)
                                        Behaviors.initializeBaseline
                                        deps

                                let! _: DemandBehaviorAssessmentDto =
                                    runPipeline initPipeline publishKnowledge Projection.mapToDto initCmd

                                return ()
                            | None ->
                                return!
                                    TaskResult.fail(
                                        ApplicationError.fromDomainError(
                                            DomainError.notFound(
                                                "Baseline",
                                                (DemandBehaviorAssessmentId.value cmd.AssessmentId)
                                            )
                                        )
                                    )
                        }

                // Step 4: Enrich high-priority flag from port if needed
                let! isPriority = ports.IsHighPriority cmd.Item

                let enrichedCmd =
                    { cmd with
                        IsHighPriority = cmd.IsHighPriority || isPriority
                    }

                // Step 5: Execute evaluate pipeline
                let! sensingPolicy = protect(getSensingPolicy())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: EvaluateSignalCmd) -> c.AssessmentId)
                        (Behaviors.evaluateSignal sensingPolicy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id enrichedCmd
            }

        let evaluateForecastRefresh
            (req: EvaluateForecastRefreshReq)
            : Task<Result<ForecastRefreshDecisionDto, ApplicationError>> =
            taskResult {
                // Step 1: Lift applicative validation
                let! cmd: EvaluateForecastRefreshCmd = liftValidation(ACL.toEvaluateForecastRefreshCmd req)

                // Step 2: Ensure Item and Location exist
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value

                // Step 3: Fetch existing aggregate
                let! existingOpt =
                    repo.Get cmd.AssessmentId |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                match existingOpt with
                | None ->
                    return!
                        TaskResult.fail(
                            ApplicationError.fromDomainError(
                                DomainError.notFound(
                                    "DemandBehaviorAssessment",
                                    (DemandBehaviorAssessmentId.value cmd.AssessmentId)
                                )
                            )
                        )
                | Some current ->
                    // Resolve Forecast Publication age (SE-D-003) and refresh WAPE benefit when omitted
                    let! forecastAgeOpt =
                        match cmd.ForecastAgeHours with
                        | Some hours -> TaskResult.return'(Some hours)
                        | None -> ports.TryGetLatestForecastAgeHours cmd.Item cmd.Location (Timestamp.now())

                    let! wapeOpt =
                        match cmd.ExpectedAccuracyImprovementWape with
                        | Some wape -> TaskResult.return'(Some wape)
                        | None -> ports.TryEstimateRefreshWapeImprovement cmd.Item cmd.Location

                    let! isPriority = ports.IsHighPriority cmd.Item

                    let enrichedCmd =
                        { cmd with
                            ForecastAgeHours = forecastAgeOpt
                            ExpectedAccuracyImprovementWape = wapeOpt
                            IsCriticalItem = isPriority
                        }

                    let! triggerPolicy = protect(getTriggerPolicy())

                    let! decision, (outcome: Decisions.ForecastRefreshDecision) =
                        Behaviors.evaluateForecastRefreshOutcome triggerPolicy enrichedCmd (Some current)
                        |> Result.mapError ApplicationError.fromDomainError
                        |> TaskResult.ofResult

                    decision.Trace
                    |> Option.iter(fun trace ->
                        publishKnowledge(ArchitecturalKnowledge.ofDecisionTrace(trace.DecisionId, trace)))

                    let selected =
                        match outcome.SelectedAlternative with
                        | Decisions.TriggerRefresh -> "TriggerRefresh"
                        | Decisions.DeferToNextScheduledCycle -> "DeferToNextScheduledCycle"
                        | Decisions.NotApplicable -> "NotApplicable"

                    let traceId = decision.Trace |> Option.map(fun t -> t.DecisionId) |> Option.defaultValue ""

                    let dto: ForecastRefreshDecisionDto =
                        {
                            SelectedAlternative = selected
                            Rationale = outcome.Rationale
                            DecisionTraceId = traceId
                        }

                    return dto
            }

        {
            InitializeBaseline = initializeBaseline
            RefreshBaseline = refreshBaseline
            EvaluateSignal = evaluateSignal
            EvaluateForecastRefresh = evaluateForecastRefresh
        }
