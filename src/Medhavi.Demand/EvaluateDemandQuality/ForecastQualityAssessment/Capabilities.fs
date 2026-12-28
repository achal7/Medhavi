namespace Medhavi.Demand.EvaluateDemandQuality.ForecastQualityAssessment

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
    { Evaluate: EvaluateForecastQualityReq -> Task<Result<ForecastQualityAssessment, ApplicationError>>
      Publish: PublishForecastQualityAssessmentReq -> Task<Result<ForecastQualityAssessment, ApplicationError>> }

module Capabilities =
    let private liftValidation validationResult =
        validationResult
        |> Validation.toResult
        |> Result.mapError(fun errs ->
            let domainErrs = errs |> List.map(fun e -> ("", $"{e}"))
            ApplicationError.Validation domainErrs)

    let create
        (repo: Repository<ForecastQualityAssessment, ForecastQualityAssessmentId, ForecastQualityEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getPolicy: unit -> Task<ForecastMeasurementPolicy>)
        (deps: EnvelopeStoreDependencies<ForecastQualityEvent>)
        : Capabilities =

        let evaluate (req: EvaluateForecastQualityReq) : Task<Result<ForecastQualityAssessment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toEvaluateCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! policy = protect(getPolicy ())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: EvaluateForecastQualityCmd) -> c.AssessmentId)
                        (Behaviors.evaluateForecastQuality policy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        let publish (req: PublishForecastQualityAssessmentReq) : Task<Result<ForecastQualityAssessment, ApplicationError>> =
            taskResult {
                let! cmd = liftValidation(ACL.toPublishCmd (Medhavi.SemanticModel.Timestamp.now()) req)
                let! policy = protect(getPolicy ())

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishForecastQualityAssessmentCmd) -> c.AssessmentId)
                        (Behaviors.publishForecastQualityAssessment policy)
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Evaluate = evaluate
          Publish = publish }
