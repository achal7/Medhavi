namespace Medhavi.Supply.PlanSupply.SupplyPlan

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Execution.CommandCapabilities
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Supply
open Model
open Policies
open Algorithms

/// CA-S-002 — Supply Plan command capabilities (FS-S-010 Generate, FS-S-011 Evaluate, FS-S-012 Publish).
type Capabilities =
    {
        Generate: GenerateSupplyPlanReq -> Task<Result<SupplyPlan, ApplicationError>>
        Evaluate: EvaluateSupplyPlanReq -> Task<Result<SupplyPlan, ApplicationError>>
        Publish: PublishSupplyPlanReq -> Task<Result<SupplyPlan, ApplicationError>>
    }

module Capabilities =
    let create
        (repo: Repository<SupplyPlan, SupplyPlanId, SupplyPlanEvent>)
        (publishKnowledge: KnowledgeRepresentation)
        (relaxationPolicy: ConstraintRelaxationPolicy)
        (acceptancePolicy: SupplyPlanAcceptancePolicy)
        (cadencePolicy: SupplyPlanPublicationCadencePolicy)
        (deps: AggregateStages.EnvelopeStoreDependencies<SupplyPlanEvent>)
        (ports: SupplyPorts)
        : Capabilities =

        let buildPlanId (scope: PlanningScopeId) (horizon: ForecastHorizonId) = SupplyPlanId.ofScopeAndHorizon scope horizon

        /// FS-S-010 — Balance Supply and Demand (Generate Supply Plan)
        let generate (req: GenerateSupplyPlanReq) : Task<Result<SupplyPlan, ApplicationError>> =
            taskResult {
                let! cmd: GeneratePlanCmd = liftValidation(ACL.toGenerateCmd req)

                do! requireEntityExists ports.PlanningScopeExists cmd.PlanningScopeId "PlanningScope" PlanningScopeId.value

                do!
                    requireEntityExists
                        ports.ForecastHorizonExists
                        cmd.ForecastHorizonId
                        "ForecastHorizon"
                        ForecastHorizonId.value

                let! (forecastFacts: DemandForecastFact list) =
                    ports.GetDemandForecast cmd.PlanningScopeId cmd.ForecastHorizonId

                let! (pictureFacts: PictureSupplyFacts) = ports.GetPictureSupplyFacts cmd.PlanningScopeId

                // Transitively collate BOMs and sourcing vectors for all reachable items (with cycle guard)
                let rec collateItems
                    (pending: ItemId list)
                    (visited: Set<ItemId>)
                    (bomAcc: BomComponentFact list)
                    (sourcingAcc: SourcingAllocationFact list)
                    (leadAcc: (ItemId * int) list)
                    : TaskResult<BomComponentFact list * SourcingAllocationFact list * Map<ItemId, int> * Set<ItemId>, ApplicationError> =
                    match pending with
                    | [] ->
                        TaskResult.return'(bomAcc, sourcingAcc, Map.ofList leadAcc, visited)
                    | item :: rest when Set.contains item visited ->
                        collateItems rest visited bomAcc sourcingAcc leadAcc
                    | item :: rest ->
                        taskResult {
                            let! (boms: BomComponentFact list) = ports.GetBomComponents item
                            let! (sourcing: SourcingAllocationFact list) = ports.GetSourcingAllocations item
                            let! (leadDays: int) = ports.GetLeadTimeDays item
                            let childItems = boms |> List.map(fun b -> b.ComponentItem)

                            return!
                                collateItems
                                    (childItems @ rest)
                                    (Set.add item visited)
                                    (boms @ bomAcc)
                                    (sourcing @ sourcingAcc)
                                    ((item, leadDays) :: leadAcc)
                        }

                let demandItems = forecastFacts |> List.map(fun f -> f.Item) |> List.distinct

                let! (allBoms, allSourcing, itemLeadTimeDays, reachableItems) =
                    collateItems demandItems Set.empty [] [] []

                let! itemResourceRoutings = ports.GetItemResourceRoutings()
                let! networkLanes = ports.GetNetworkLanes()

                let initialOnHand =
                    pictureFacts.SupplyFacts
                    |> List.filter(fun f -> f.SupplyType = SupplyType.Inventory)
                    |> List.groupBy(fun f -> (f.Item, f.Location))
                    |> List.map(fun (k, facts) -> (k, facts |> List.sumBy(fun f -> Quantity.value f.Quantity)))
                    |> Map.ofList

                let itemLocationKeys =
                    let locations = forecastFacts |> List.map(fun f -> f.Location) |> List.distinct

                    [
                        for f in forecastFacts -> (f.Item, f.Location)
                        for item in reachableItems do
                            for loc in locations -> (item, loc)
                    ]
                    |> List.distinct

                let! safetyEntryResults =
                    itemLocationKeys
                    |> List.map(fun (item, loc) ->
                        taskResult {
                            let! (buf: decimal) = ports.GetSafetyStockBuffer item loc
                            return ((item, loc), buf)
                        })
                    |> Task.WhenAll
                    |> TaskResult.ofTaskValue

                let! safetyEntries =
                    safetyEntryResults
                    |> Array.fold
                        (fun accRes itemRes ->
                            match accRes, itemRes with
                            | Error e, _ -> Error e
                            | Ok _, Error e -> Error e
                            | Ok acc, Ok entry -> Ok(entry :: acc))
                        (Ok [])
                    |> Result.map List.rev
                    |> TaskResult.ofResult

                let safetyStockBuffers = safetyEntries |> List.filter(fun (_, v) -> v > 0m) |> Map.ofList

                let! scopeResources = ports.GetScopeResources cmd.PlanningScopeId

                let distinctBuckets =
                    forecastFacts |> List.collect(fun f -> [ f.PeriodBucket; max 1 (f.PeriodBucket - 1) ]) |> List.distinct

                let! capacityEntryResults =
                    [
                        for resId in scopeResources do
                            for bucket in distinctBuckets -> (resId, bucket)
                    ]
                    |> List.map(fun (resId, bucket) ->
                        taskResult {
                            let! (cap: decimal) = ports.GetResourceCapacity resId bucket
                            return ((resId, bucket), cap)
                        })
                    |> Task.WhenAll
                    |> TaskResult.ofTaskValue

                let! capacityEntries =
                    capacityEntryResults
                    |> Array.fold
                        (fun accRes itemRes ->
                            match accRes, itemRes with
                            | Error e, _ -> Error e
                            | Ok _, Error e -> Error e
                            | Ok acc, Ok entry -> Ok(entry :: acc))
                        (Ok [])
                    |> Result.map List.rev
                    |> TaskResult.ofResult

                let resourceCapacities = capacityEntries |> Map.ofList

                let defaultUom = UnitOfMeasureId.defaultUoM()

                let balancingInputProvider _ _ : BalancingInput =
                    {
                        DemandForecast = forecastFacts
                        InitialInventory = initialOnHand
                        SafetyStockBuffers = safetyStockBuffers
                        BillOfMaterials = allBoms
                        SourcingAllocations = allSourcing
                        ItemResourceRoutings = itemResourceRoutings
                        NetworkLanes = networkLanes
                        ItemLeadTimeDays = itemLeadTimeDays
                        ResourceCapacities = resourceCapacities
                        DefaultUnitOfMeasure = defaultUom
                        CurrentTimestamp = cmd.Timestamp
                    }

                let decide = Behaviors.generate relaxationPolicy balancingInputProvider

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: GeneratePlanCmd) -> buildPlanId c.PlanningScopeId c.ForecastHorizonId)
                        decide
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        /// FS-S-011 — Evaluate Supply Plan
        let evaluate (req: EvaluateSupplyPlanReq) : Task<Result<SupplyPlan, ApplicationError>> =
            taskResult {
                let! cmd: EvaluatePlanCmd = liftValidation(ACL.toEvaluateCmd req)

                let decide = Behaviors.evaluate acceptancePolicy

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: EvaluatePlanCmd) -> buildPlanId c.PlanningScopeId c.ForecastHorizonId)
                        decide
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        /// FS-S-012 — Publish Supply Plan
        let publish (req: PublishSupplyPlanReq) : Task<Result<SupplyPlan, ApplicationError>> =
            taskResult {
                let! cmd: PublishPlanCmd = liftValidation(ACL.toPublishCmd req)

                let decide = Behaviors.publish cadencePolicy

                let pipeline =
                    CommandPipeline.create
                        repo
                        (fun (c: PublishPlanCmd) -> buildPlanId c.PlanningScopeId c.ForecastHorizonId)
                        decide
                        deps

                return! runPipeline pipeline publishKnowledge id cmd
            }

        {
            Generate = generate
            Evaluate = evaluate
            Publish = publish
        }
