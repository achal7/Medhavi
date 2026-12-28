namespace Medhavi.Demand.ModelDemandInterventions.DemandInterventionImpact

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

/// SE-D-018 Demand Intervention Impact Child Aggregate Capabilities API
type Capabilities =
    {
        AssessImpact: AssessInterventionImpactReq -> Task<Result<DemandInterventionImpact, ApplicationError>>
        PublishImpact: PublishInterventionImpactReq -> Task<Result<DemandInterventionImpact, ApplicationError>>
        GetById: DemandInterventionImpactId -> Task<Result<DemandInterventionImpact option, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<DemandInterventionImpact, DemandInterventionImpactId, DemandInterventionImpactEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<InterventionModelingGovernancePolicy>)
        (deps: AggregateStages.EnvelopeStoreDependencies<DemandInterventionImpactEvent>)
        (ports: DemandPorts)
        : Capabilities =

        let assessImpact (req: AssessInterventionImpactReq) : TaskResult<DemandInterventionImpact, ApplicationError> =
            taskResult {
                // Step 1: Lift applicative validation
                let! cmd: AssessInterventionImpactCmd = liftValidation(ACL.toAssessImpactCmd (Timestamp.now()) req)
                let! policy = protect(getPolicy())

                // Step 2: Ensure Item, Location exist and Intervention is active
                do! requireEntityExists ports.IsItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExists ports.IsLocationExists cmd.Location "Location" LocationId.value

                let! isActive = ports.IsScenarioAdjustmentActive cmd.InterventionReference

                if not isActive then
                    return!
                        TaskResult.fail(
                            ApplicationError.fromDomainError(
                                DomainError.rule(
                                    "Scenario adjustment '"
                                    + (ScenarioAdjustmentId.value cmd.InterventionReference)
                                    + "' is not active per BR-D-415",
                                    rule = ArsIdentifiers.Rules.interventionReferenceValidity.Id
                                )
                            )
                        )
                else
                    // Enrich missing baseline and analog item fallback via DemandPorts (BA-D-016)
                    let! baselineOpt =
                        match cmd.BaselineDemand with
                        | Some b -> TaskResult.return'(Some b)
                        | None -> ports.GetBaseline cmd.Item cmd.Location |> TaskResult.map(Option.map fst)

                    let! analogItemOpt = ports.GetAnalogItem cmd.Item

                    let! analogBaselineOpt =
                        match analogItemOpt with
                        | Some analogItem -> ports.GetBaseline analogItem cmd.Location |> TaskResult.map(Option.map fst)
                        | None -> TaskResult.return' None

                    let enrichedCmd =
                        { cmd with
                            BaselineDemand = baselineOpt
                            AnalogBaselineDemand = analogBaselineOpt
                        }

                    // Step 3: Execute pipeline
                    let pipeline =
                        CommandPipeline.create
                            repo
                            (fun (c: AssessInterventionImpactCmd) -> c.ImpactId)
                            (Behaviors.assessInterventionImpact policy)
                            deps

                    return! runPipeline pipeline publishKnowledge id enrichedCmd
            }

        let publishImpact
            (req: PublishInterventionImpactReq)
            : Task<Result<DemandInterventionImpact, ApplicationError>> =
            taskResult {
                // Step 1: Lift applicative validation
                let! cmd: PublishInterventionImpactCmd = liftValidation(ACL.toPublishImpactCmd (Timestamp.now()) req)
                let! policy = protect(getPolicy())

                // Step 2: Retrieve existing Draft
                let! (existingOpt: DemandInterventionImpact option) =
                    repo.Get cmd.ImpactId |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                match existingOpt with
                | None ->
                    return!
                        TaskResult.fail(
                            ApplicationError.fromDomainError(
                                DomainError.notFound(
                                    "DemandInterventionImpact",
                                    DemandInterventionImpactId.value cmd.ImpactId
                                )
                            )
                        )
                | Some draftImpact ->
                    let! isActive = ports.IsScenarioAdjustmentActive draftImpact.InterventionReference

                    // Search for any existing published version to supersede
                    let! (allImpacts: DemandInterventionImpact list) =
                        repo.GetAll() |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

                    let previousPublishedOpt =
                        allImpacts
                        |> List.tryFind(fun (imp: DemandInterventionImpact) ->
                            imp.InterventionReference = draftImpact.InterventionReference
                            && imp.Item = draftImpact.Item
                            && imp.Location = draftImpact.Location
                            && imp.LifecycleState = Published
                            && imp.ImpactId <> draftImpact.ImpactId)

                    let prevIdOpt = previousPublishedOpt |> Option.map(fun imp -> imp.ImpactId)

                    let pipeline =
                        CommandPipeline.create
                            repo
                            (fun (c: PublishInterventionImpactCmd) -> c.ImpactId)
                            (Behaviors.publishInterventionImpact policy isActive prevIdOpt)
                            deps

                    return! runPipeline pipeline publishKnowledge id cmd
            }

        let getById (id: DemandInterventionImpactId) : Task<Result<DemandInterventionImpact option, ApplicationError>> =
            repo.Get id |> TaskResult.mapError Repository.mapRepositoryErrorToApplicationError

        {
            AssessImpact = assessImpact
            PublishImpact = publishImpact
            GetById = getById
        }
