namespace Medhavi.Promise.AssessPromiseRisk.PromiseRiskAssessment

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Model
open Policies

/// CA-P-007 Assess Promise Risk and Resilience — Aggregate Capabilities
type Capabilities =
    { Assess: AssessCommitmentRiskReq -> Task<Result<PromiseRiskAssessment, ApplicationError>>
      Escalate: EscalateRiskBreachReq -> Task<Result<PromiseRiskAssessment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<PromiseRiskAssessment, PromiseRiskAssessmentId, PromiseRiskEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (policy: PromiseRiskAssessmentPolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<PromiseRiskEvent>)
        (ports: PromisePorts)
        (defaultScopeId: PlanningScopeId)
        : Capabilities =

        let assess (req: AssessCommitmentRiskReq) : Task<Result<PromiseRiskAssessment, ApplicationError>> =
            taskResult {
                let! cmd: AssessCommitmentRiskCmd = liftValidation (ACL.toAssessCmd req)

                let! itemExists = ports.ItemExists cmd.Item
                let! (commitmentOpt: CommitmentSummaryFact option) = ports.GetCommitmentSummary cmd.CommitmentId

                let! disruptionSignals = ports.GetActiveDisruptionSignals defaultScopeId

                let committedDeliveryDate =
                    commitmentOpt
                    |> Option.map (fun c -> c.CommittedDeliveryDate)
                    |> Option.defaultValue cmd.AssessmentTime

                let relevantLocations =
                    match commitmentOpt with
                    | Some c -> c.DestinationLocation :: c.OriginLocations |> Set.ofList
                    | None -> Set.empty

                let decideFn =
                    Behaviors.assess
                        policy
                        commitmentOpt.IsSome
                        itemExists
                        committedDeliveryDate
                        relevantLocations
                        disruptionSignals
                let pipeline = CommandPipeline.create repo (fun (c: AssessCommitmentRiskCmd) -> c.AssessmentId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        let escalate (req: EscalateRiskBreachReq) : Task<Result<PromiseRiskAssessment, ApplicationError>> =
            taskResult {
                let! cmd: EscalateRiskBreachCmd = liftValidation (ACL.toEscalateCmd req)
                let decideFn = Behaviors.escalate policy
                let pipeline = CommandPipeline.create repo (fun (c: EscalateRiskBreachCmd) -> c.AssessmentId) decideFn deps
                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Assess = assess
          Escalate = escalate }

