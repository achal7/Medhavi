namespace Medhavi.Demand.SegmentDemand.PlanningClassificationAssignment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Model
open Policies

type Capabilities =
    {
        Classify: ClassifyPlanningEntityReq -> Task<Result<PlanningClassificationAssignment, ApplicationError>>
        Override: OverridePlanningClassificationReq -> Task<Result<PlanningClassificationAssignment, ApplicationError>>
    }

module Capabilities =
    let private liftValidation validationResult =
        validationResult
        |> Validation.toResult
        |> Result.mapError(fun errs ->
            let domainErrs = errs |> List.map(fun e -> ("", $"{e}"))
            ApplicationError.Validation domainErrs)

    let create
        (repo: Repository<PlanningClassificationAssignment, PlanningClassificationAssignmentId, PlanningClassificationEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<SegmentationPolicy>)
        (getOverridePolicy: unit -> Task<SegmentationOverridePolicy>)
        (deps: EnvelopeStoreDependencies<PlanningClassificationEvent>)
        (ports: DemandPorts)
        : Capabilities =

        let classify (req: ClassifyPlanningEntityReq) : Task<Result<PlanningClassificationAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toClassifyCmd (Timestamp.now()) req)
                let! policy = protect(getPolicy())

                // If analog item is not explicitly provided in request for an Item entity, attempt lookup via port
                let! effectiveCmd =
                    match cmd.EntityType, cmd.AnalogItemId with
                    | Item, None ->
                        match ItemId.create cmd.EntityId with
                        | Ok itemId ->
                            taskResult {
                                let! analogOpt = ports.GetAnalogItem itemId
                                return { cmd with AnalogItemId = analogOpt }
                            }
                        | Error err ->
                            TaskResult.FromResult(Error(Domain(Helpers.mapSemanticValidationToDomainError err)))
                    | _ -> TaskResult.FromResult(Ok cmd)

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: ClassifyPlanningEntityCmd) -> c.AssignmentId)
                        (Behaviors.classifyPlanningEntity policy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id effectiveCmd
            }

        let overrideClassification
            (req: OverridePlanningClassificationReq)
            : Task<Result<PlanningClassificationAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toOverrideCmd (Timestamp.now()) req)
                let! overridePolicy = protect(getOverridePolicy())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: OverridePlanningClassificationCmd) -> c.AssignmentId)
                        (Behaviors.overrideClassification overridePolicy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        {
            Classify = classify
            Override = overrideClassification
        }
