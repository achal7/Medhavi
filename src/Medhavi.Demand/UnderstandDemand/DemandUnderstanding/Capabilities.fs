namespace Medhavi.Demand.UnderstandDemand.DemandUnderstanding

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
open Medhavi.Demand.UnderstandDemand.DemandUnderstanding
open Model
open Policies

/// CA-D-001 — Demand Understanding command capabilities (FS-D-003 Revise, FS-D-004 Publish).
type Capabilities =
    {
        Revise: ReviseDemandUnderstandingReq -> Task<Result<DemandUnderstandingDto, ApplicationError>>
        Publish: PublishDemandUnderstandingReq -> Task<Result<DemandUnderstandingDto, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<DemandUnderstanding, PlanningScopeId, DemandUnderstandingEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (getMaterialityPolicy: unit -> Task<MaterialityPolicy>)
        (getCadencePolicy: unit -> Task<CadencePolicy>)
        (deps: AggregateStages.EnvelopeStoreDependencies<DemandUnderstandingEvent>)
        (ports: DemandPorts)
        : Capabilities =

        /// FS-D-003 — Revise Demand Understanding.
        let revise (req: ReviseDemandUnderstandingReq) : Task<Result<DemandUnderstandingDto, ApplicationError>> =
            taskResult {
                // Step 1: Lift validation
                let! cmd: ReviseCmd = liftValidation(ACL.toReviseCmd (Timestamp.now()) req)

                // Step 2: Ensure the Planning Scope exists (BR-D-002)
                do!
                    requireEntityExists
                        ports.IsPlanningScopeExists
                        cmd.PlanningScopeId
                        "PlanningScope"
                        PlanningScopeId.value

                // Step 3: Load the latest Published Enterprise Picture demand facts (BR-D-400, FS-D-003)
                let! (facts: PictureFacts) = ports.GetPictureDemandFacts cmd.PlanningScopeId
                let! materialityPolicy = protect(getMaterialityPolicy())

                let enrichedCmd: ReviseCmd = { cmd with PictureFacts = facts }

                // Step 4: Execute the pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: ReviseCmd) -> c.PlanningScopeId)
                        (Behaviors.revise materialityPolicy)
                        deps

                return! runPipeline pipeline publishKnowledge Projection.mapToDto enrichedCmd
            }

        /// FS-D-004 — Publish Demand Understanding.
        let publish (req: PublishDemandUnderstandingReq) : Task<Result<DemandUnderstandingDto, ApplicationError>> =
            taskResult {
                // Step 1: Lift validation
                let! cmd: PublishCmd = liftValidation(ACL.toPublishCmd (Timestamp.now()) req)
                let! materialityPolicy = protect(getMaterialityPolicy())
                let! cadencePolicy = protect(getCadencePolicy())

                // Step 2: Execute the pipeline
                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishCmd) -> c.PlanningScopeId)
                        (Behaviors.publish materialityPolicy cadencePolicy (System.Guid.NewGuid().ToString()))
                        deps

                return! runPipeline pipeline publishKnowledge Projection.mapToDto cmd
            }

        { Revise = revise; Publish = publish }
