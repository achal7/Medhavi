namespace Medhavi.Demand.ClassifyDemand.DemandBehaviorAssignment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Model
open Policies

type Capabilities =
    { Classify: ClassifyDemandBehaviorReq -> Task<Result<DemandBehaviorAssignment, ApplicationError>>
      Override: OverrideDemandBehaviorReq -> Task<Result<DemandBehaviorAssignment, ApplicationError>> }

module Capabilities =
    let private liftValidation validationResult =
        validationResult
        |> Validation.toResult
        |> Result.mapError(fun errs ->
            let domainErrs = errs |> List.map(fun e -> ("", $"{e}"))
            ApplicationError.Validation domainErrs)

    let create
        (repo: Repository<DemandBehaviorAssignment, DemandBehaviorAssignmentId, DemandBehaviorEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<ClassificationPolicy>)
        (getOverridePolicy: unit -> Task<ClassificationOverridePolicy>)
        (deps: EnvelopeStoreDependencies<DemandBehaviorEvent>)
        : Capabilities =

        let classify (req: ClassifyDemandBehaviorReq) : Task<Result<DemandBehaviorAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toClassifyCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! policy = protect(getPolicy ())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: ClassifyDemandBehaviorCmd) -> c.AssignmentId)
                        (Behaviors.classifyDemandBehavior policy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        let overrideClassification
            (req: OverrideDemandBehaviorReq)
            : Task<Result<DemandBehaviorAssignment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toOverrideCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! overridePolicy = protect(getOverridePolicy ())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: OverrideDemandBehaviorCmd) -> c.AssignmentId)
                        (Behaviors.overrideDemandBehavior overridePolicy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Classify = classify
          Override = overrideClassification }
