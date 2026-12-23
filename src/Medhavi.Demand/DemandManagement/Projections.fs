namespace Medhavi.Demand.DemandManagement

open Medhavi.SemanticModel
open Medhavi.Contracts.SemanticModel
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Model
open Medhavi.Common
open Medhavi.Demand

type Projection = Map<DemandId, DemandDto>

type DemandQueries =
    {
        BaseQueries: QueryService<DemandDto, DemandId>
        GetAll: string list -> TaskResult<DemandDto list, ApplicationError>
        BaseLine: GetBaseline
        TotalSeriesCount: GetTotalSeriesCount
    }

module Projection =
    let mapToDto (d: Demand) : DemandDto =
        {
            Id = DemandId.value d.Id
            Item = ItemId.value d.Item
            Location = LocationId.value d.Location
            Customer = d.Customer |> Option.map CustomerId.value
            Quantity = Quantity.value d.Quantity
            NeedWindowLatest = Timestamp.value d.NeedWindow.LatestAcceptable
            NeedWindowEarliest = d.NeedWindow.EarliestAcceptable |> Option.map Timestamp.value
            NeedWindowPreferred = d.NeedWindow.Preferred |> Option.map Timestamp.value
            DemandOrigin = $"%A{d.DemandOrigin}"
            ParentDemand = d.ParentDemand |> Option.map DemandId.value
            LifecycleState = $"%A{d.LifecycleState}"
        }

    let initial: Projection = Map.empty

    let apply (state: Projection) (event: DemandEvent) : Projection =
        match event with
        | DemandRecorded d -> state |> Map.add d.Id (mapToDto d)
        | DemandSatisfied(demandId, _) ->
            state
            |> Map.change
                demandId
                (Option.map(fun dto ->
                    { dto with
                        LifecycleState = "Satisfied"
                    }))
        | DemandCancelled(demandId, _, _) ->
            state
            |> Map.change
                demandId
                (Option.map(fun dto ->
                    { dto with
                        LifecycleState = "Cancelled"
                    }))

    let seedFromAggregates (aggregates: Demand list) : Projection =
        aggregates |> List.fold (fun s a -> Map.add a.Id (mapToDto a) s) initial

    let getTotalSeriesCount
        (queries: QueryService<DemandDto, DemandId>)
        (pubDemands: GetPublishedDemands)
        (scopeId: PlanningScopeId)
        : TaskResult<int, ApplicationError> =
        taskResult {
            let! _, facts = pubDemands scopeId
            let! demands = queries.GetAll()
            let demandIds = facts |> List.map DemandId.value |> Set.ofList

            let matchingDemands = demands |> List.filter(fun d -> Set.contains d.Id demandIds)

            return matchingDemands |> List.map(fun d -> d.Item, d.Location) |> List.distinct |> List.length
        }

    let getBaseline
        (queries: QueryService<DemandDto, DemandId>)
        (pubDemands: GetPublishedDemands)
        (scopeId: PlanningScopeId option)
        (itemId: ItemId)
        (locId: LocationId)
        : TaskResult<(decimal * decimal) option, ApplicationError> =
        taskResult {
            let scope = scopeId |> Option.defaultValue PlanningScopeId.defaultScopeId
            let! _, pubDemandIds = pubDemands scope
            let demandIds = pubDemandIds |> List.map DemandId.value |> Set.ofList

            let! demands: list<DemandDto> =
                queries.Filter(fun d -> d.Item = ItemId.value itemId && d.Location = LocationId.value locId)

            let matchingDemands: DemandDto list = demands |> List.filter(fun d -> Set.contains d.Id demandIds)

            if List.isEmpty matchingDemands then
                return None
            else
                return
                    matchingDemands
                    |> List.map(fun d -> d.Quantity)
                    |> DemandStatistics.compute
                    |> Option.map(fun stats -> stats.AverageDemand, stats.DemandStdDev)
        }

    let createProjection
        (createQueryService: CreateQueryService<DemandEvent, DemandDto, DemandId>)
        (ports: DemandPorts)
        (aggregates: list<Demand>)
        =
        taskResult {

            let state = seedFromAggregates aggregates

            let validEventTypes =
                [
                    ArsIdentifiers.EnterpriseEvents.demandRecorded.Id
                    ArsIdentifiers.EnterpriseEvents.demandSatisfied.Id
                    ArsIdentifiers.EnterpriseEvents.demandCancelled.Id
                ]
                |> EnvelopeFilter.EventTypes

            let! queryCtx: ProjectionContext<DemandDto, DemandId> = createQueryService apply validEventTypes state "Demand"
            let queries = queryCtx.QueryService

            let getAll (ids: string list) =
                taskResult {
                    let demandIds = ids |> Set.ofList
                    return! TaskResult.ofTaskValue(queries.Filter(fun d -> Set.contains d.Id demandIds))
                }

            return
                {
                    BaseQueries = queryCtx.QueryService
                    BaseLine = getBaseline queries ports.GetPublishedDemands None
                    TotalSeriesCount = getTotalSeriesCount queries ports.GetPublishedDemands
                    GetAll = getAll
                },
                queryCtx.Dispose

        }
