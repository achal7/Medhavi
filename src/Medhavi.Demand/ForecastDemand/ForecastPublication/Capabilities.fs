namespace Medhavi.Demand.ForecastDemand.ForecastPublication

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

/// SE-D-003 Forecast Publication Child Aggregate Capabilities API
type Capabilities =
    {
        InitiateCycle: InitiateForecastCycleReq -> Task<Result<ForecastPublication, ApplicationError>>
        SelectChampionModel: SelectChampionModelReq -> Task<Result<ForecastPublication, ApplicationError>>
        ProduceProjection: ProduceForecastProjectionReq -> Task<Result<ForecastPublication, ApplicationError>>
        ApplyOverride: ApplyPlannerOverrideReq -> Task<Result<ForecastPublication, ApplicationError>>
        Publish: PublishForecastPublicationReq -> Task<Result<ForecastPublication, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<ForecastPublication, ForecastPublicationId, ForecastPublicationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getModelGovernancePolicy: unit -> Task<ForecastModelGovernancePolicy>)
        (getUnforecastablePolicy: unit -> Task<UnforecastableSeriesPolicy>)
        (getPublicationGovernancePolicy: unit -> Task<ForecastPublicationGovernancePolicy>)
        (getOverridePolicy: unit -> Task<ForecastOverrideAuthorizationPolicy>)
        (getModelParamsPolicy: unit -> Task<ForecastModelParametersPolicy>)
        (deps: AggregateStages.EnvelopeStoreDependencies<ForecastPublicationEvent>)
        (demandQueries: DemandManagement.DemandQueries)
        (ports: DemandPorts)
        : Capabilities =

        let runPublicationCmd getId behavior cmd =
            let pipeline = CommandPipeline.create repo getId behavior deps
            runPipeline pipeline publishKnowledge id cmd

        let loadPublication (rawPubId: string) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! pubId =
                    ForecastPublicationId.create rawPubId
                    |> Result.mapError ApplicationError.fromDomainError
                    |> TaskResult.ofResult

                return!
                    repo.Get pubId
                    |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError
                    |> TaskResult.ofOption(
                        ApplicationError.fromDomainError(DomainError.notFound("ForecastPublication", rawPubId))
                    )
            }

        let initiateCycle (req: InitiateForecastCycleReq) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! cmd: InitiateForecastCycleCmd = liftValidation(ACL.toInitiateCycleCmd (Timestamp.now()) req)
                do! requireEntityExists ports.IsPlanningScopeExists cmd.PlanningScope "PlanningScope" PlanningScopeId.value
                return! runPublicationCmd (fun (c: InitiateForecastCycleCmd) -> c.PublicationId) Behaviors.initiateCycle cmd
            }

        let selectChampionModel (req: SelectChampionModelReq) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! pub = loadPublication req.PublicationId
                let! cmd: SelectChampionModelCmd = ACL.toSelectChampionCmd ports demandQueries pub req
                let! modelGovernancePolicy = protect(getModelGovernancePolicy())
                let! modelParamsPolicy = protect(getModelParamsPolicy())

                return!
                    runPublicationCmd
                        (fun (c: SelectChampionModelCmd) -> c.PublicationId)
                        (Behaviors.selectChampionModel modelGovernancePolicy modelParamsPolicy)
                        cmd
            }

        let produceProjection (req: ProduceForecastProjectionReq) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! pub = loadPublication req.PublicationId
                let! cmd: ProduceForecastProjectionCmd = ACL.toProduceProjectionCmd ports demandQueries pub req
                let! unforecastablePolicy = protect(getUnforecastablePolicy())
                let! modelParamsPolicy = protect(getModelParamsPolicy())

                return!
                    runPublicationCmd
                        (fun (c: ProduceForecastProjectionCmd) -> c.PublicationId)
                        (Behaviors.produceProjection unforecastablePolicy modelParamsPolicy)
                        cmd
            }

        let applyOverride (req: ApplyPlannerOverrideReq) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! cmd: ApplyPlannerOverrideCmd = liftValidation(ACL.toApplyOverrideCmd (Timestamp.now()) req)

                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value
                let! overridePolicy = protect(getOverridePolicy())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: ApplyPlannerOverrideCmd) -> c.PublicationId)
                        (Behaviors.applyPlannerOverride overridePolicy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        let rec supersedePriors
            (supersededById: ForecastPublicationId)
            (supersessionTime: Timestamp)
            (priors: ForecastPublication list)
            : Task<Result<unit, ApplicationError>> =
            taskResult {
                match priors with
                | [] -> return ()
                | prior :: rest ->
                    let supCmd: SupersedeForecastPublicationCmd =
                        {
                            PublicationId = prior.PublicationId
                            SupersededByPublicationId = supersededById
                            SupersessionTime = supersessionTime
                        }

                    let! (_: ForecastPublication) =
                        runPublicationCmd
                            (fun (c: SupersedeForecastPublicationCmd) -> c.PublicationId)
                            Behaviors.supersedePublication
                            supCmd

                    return! supersedePriors supersededById supersessionTime rest
            }

        let publish (req: PublishForecastPublicationReq) : Task<Result<ForecastPublication, ApplicationError>> =
            taskResult {
                let! cmd: PublishForecastPublicationCmd = liftValidation(ACL.toPublishCmd (Timestamp.now()) req)
                let! publicationGovernancePolicy = protect(getPublicationGovernancePolicy())

                let! (resultPub: ForecastPublication) =
                    runPublicationCmd
                        (fun (c: PublishForecastPublicationCmd) -> c.PublicationId)
                        (Behaviors.publishPublication publicationGovernancePolicy)
                        cmd

                // BR-D-107: Atomically supersede any prior Published publication within the same Planning Scope
                do!
                    if resultPub.CurrentState = Published then
                        taskResult {
                            let! (allPubs: ForecastPublication list) =
                                repo.GetAll()
                                |> TaskResult.ofTask
                                |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                            let priorPublished =
                                allPubs
                                |> List.filter(fun (p: ForecastPublication) ->
                                    p.PlanningScope = resultPub.PlanningScope
                                    && p.PublicationId <> resultPub.PublicationId
                                    && p.CurrentState = Published)

                            return! supersedePriors resultPub.PublicationId cmd.PublicationTime priorPublished
                        }
                    else
                        TaskResult.return'()

                return resultPub
            }

        {
            InitiateCycle = initiateCycle
            SelectChampionModel = selectChampionModel
            ProduceProjection = produceProjection
            ApplyOverride = applyOverride
            Publish = publish
        }
