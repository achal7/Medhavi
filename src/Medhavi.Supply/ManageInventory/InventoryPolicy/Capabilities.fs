namespace Medhavi.Supply.ManageInventory.InventoryPolicy

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Model
open Policies
open Decisions

/// SE-S-031 — Inventory Policy Command Capabilities
/// Traces to: FS-S-021 (Maintain Inventory Policies)
type Capabilities =
    { Update: UpdateInventoryPolicyReq -> Task<Result<InventoryPolicyAssignment, ApplicationError>> }

module Capabilities =
    let create
        (repo: Repository<InventoryPolicyAssignment, ItemLocationId, InventoryPolicyEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (governancePolicy: InventoryPolicyGovernancePolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<InventoryPolicyEvent>)
        (ports: SupplyPorts)
        : Capabilities =

        let update (req: UpdateInventoryPolicyReq) : Task<Result<InventoryPolicyAssignment, ApplicationError>> =
            taskResult {
                let! cmd: UpdateInventoryPolicyCmd = liftValidation (ACL.toUpdateCmd req)

                do! requireEntityExistsOfTask ports.ItemExists cmd.Item "Item" ItemId.value
                do! requireEntityExistsOfTask ports.LocationExists cmd.Location "Location" LocationId.value

                let! demandFacts: DemandStatisticsFact = ports.GetDemandStatistics cmd.Item cmd.Location
                let! leadTimeFacts: LeadTimeStatisticsFact = ports.GetLeadTimeStatistics cmd.Item cmd.Location

                let inputProvider _ _ (slOpt: decimal option) (overrideOpt: InventoryPolicyParameters option) : PolicyDeterminationInput =
                    { DemandHistoryPeriods = demandFacts.ObservationCount
                      AverageDemand = demandFacts.AverageDemand
                      DemandStdDev = demandFacts.DemandStdDev
                      LeadTimeDays = leadTimeFacts.LeadTimeDays
                      LeadTimeStdDevDays = leadTimeFacts.LeadTimeStdDevDays
                      TargetServiceLevel = slOpt |> Option.defaultValue governancePolicy.DefaultServiceLevelTarget
                      ManualOverride = overrideOpt }

                let evidenceProvider _ _ : string list = [ "DemandStatistics"; "LeadTimeStatistics" ]

                let decide = Behaviors.update governancePolicy inputProvider evidenceProvider

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: UpdateInventoryPolicyCmd) -> ItemLocationId.ofItemAndLocation c.Item c.Location)
                        decide
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        { Update = update }
