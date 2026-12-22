module Medhavi.Client.Supply.Pegging.PeggingFeature

open System
open Medhavi.Contracts.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Client

let store =
    DataStore.create PeggingScheduler.storeId (fun ctx ->
        async {
            let! demands = ctx.Domain.Core.DemandManagement.Queries.GetAll() |> Async.AwaitTask
            let! supplyRecords = ctx.Domain.Supply.UnderstandSupply.SupplyDataRecordQueries.GetAll() |> Async.AwaitTask
            let! plans = ctx.Domain.Supply.PlanSupply.SupplyPlanQueries.GetAll() |> Async.AwaitTask

            let plannedOrders =
                plans |> List.choose(fun p -> p.CurrentVersion) |> List.collect(fun v -> v.PlannedOrders)

            let demandRows =
                demands
                |> List.map(fun d ->
                    PeggingScheduler.createRowEnriched
                        d.Id
                        $"Demand: {d.Id} ({d.Item} · {d.Quantity} EA)"
                        d.NeedWindowLatest
                        (d.NeedWindowLatest.AddHours 8.0)
                        "Demand"
                        d.Quantity
                        d.Item
                        d.LifecycleState
                        (Some d.Location)
                        None
                        None)

            let operationalSupplyRows =
                supplyRecords
                |> List.map(fun r ->
                    let dueDate = r.ExpectedDeliveryDate |> Option.defaultValue r.BusinessTime
                    let startDate = r.BusinessTime

                    let streamType =
                        match r.SupplyType with
                        | "PurchaseOrder" -> "PO"
                        | "ProductionOrder" -> "WO"
                        | "Inventory" -> "Inv"
                        | "Transfer" -> "Xfer"
                        | other -> other

                    PeggingScheduler.createRowEnriched
                        r.RecordId
                        $"Supply: {r.RecordId} ({r.Item} · {r.Quantity} {r.UnitOfMeasure})"
                        startDate
                        dueDate
                        "PlannedSupply"
                        r.Quantity
                        r.Item
                        "Committed"
                        (Some r.Location)
                        None
                        (Some streamType))

            let plannedSupplyRows =
                plannedOrders
                |> List.map(fun o ->
                    let streamType =
                        match o.SupplyType with
                        | PlannedSupplyType.Procurement -> "PO"
                        | PlannedSupplyType.Production -> "WO"
                        | PlannedSupplyType.Transfer -> "Xfer"

                    PeggingScheduler.createRowEnriched
                        o.OrderId
                        $"Supply: {o.OrderId} ({o.Item} · {o.Quantity} {o.UnitOfMeasure})"
                        o.ReleaseDate
                        o.DueDate
                        "PlannedSupply"
                        o.Quantity
                        o.Item
                        "Planned"
                        (Some o.Location)
                        None
                        (Some streamType))

            return demandRows @ operationalSupplyRows @ plannedSupplyRows
        })

let manifest: FeatureManifest =
    {
        Stores = [ (store.Id, store) ]
        Actions = PeggingSchedulerActions.all
        Components = [ PeggingScheduler.registration ]
    }
