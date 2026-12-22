module Medhavi.Core.EnterprisePictureManagement.Projection

open Medhavi
open Medhavi.Common
open Medhavi.Contracts.Core
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Core
open Model

type EnterprisePictureDto = Contracts.Core.EnterprisePicture
type ProjectionQueries = QueryService<EnterprisePictureDto, SemanticModel.PlanningScopeId>

let mapVersion (v: PictureVersion) : Contracts.Core.PictureVersion =
    {
        VersionNumber = PictureVersionId.value v.VersionNumber
        DemandReferences = v.DemandReferences |> List.map DemandId.value
        SupplyReferences = v.SupplyReferences |> List.map SupplyId.value
        InventoryReferences = v.InventoryReferences |> List.map InventoryId.toString
        PublicationTime = v.PublicationTime |> Option.map Timestamp.value
        LifecycleState = v.LifecycleState.ToString()
    }

/// Map domain aggregate to contract DTO
let mapToDto (aggregate: EnterprisePicture) : Contracts.Core.EnterprisePicture =
    let currentPublished =
        aggregate.Versions
        |> List.tryFind(fun v -> v.LifecycleState = PictureVersionLifecycleState.Published)
        |> Option.map(fun v -> PictureVersionId.value v.VersionNumber)

    {
        PlanningScopeId = PlanningScopeId.value aggregate.PlanningScopeIdentifier
        Versions = aggregate.Versions |> List.map mapVersion
        CurrentPublishedVersion = currentPublished
    }

/// Projection agent state type
type State = Map<PlanningScopeId, Contracts.Core.EnterprisePicture>
let initial: State = Map.empty

/// Evolve projection based on events
let evolveProjection
    (state: Map<PlanningScopeId, Contracts.Core.EnterprisePicture>)
    (evt: EnterprisePictureEvent)
    : Map<PlanningScopeId, Contracts.Core.EnterprisePicture> =
    match evt with
    | PictureVersionComposed(scopeId, version, _) ->
        let scopeKey = PlanningScopeId.value scopeId
        let versionDto = mapVersion version

        state
        |> Map.change scopeId (fun existing ->
            match existing with
            | Some dto ->
                Some
                    { dto with
                        Versions = versionDto :: dto.Versions
                    }
            | None ->
                Some
                    {
                        PlanningScopeId = scopeKey
                        Versions = [ versionDto ]
                        CurrentPublishedVersion = None
                    })

    | PictureVersionPublished(scopeId, versionNumber, publicationTime) ->
        let versionNum = PictureVersionId.value versionNumber

        state
        |> Map.change scopeId (fun existing ->
            match existing with
            | Some dto ->
                let updatedVersions =
                    dto.Versions
                    |> List.map(fun v ->
                        if v.VersionNumber = versionNum then
                            { v with
                                LifecycleState = PictureVersionLifecycleState.Published.ToString()
                                PublicationTime = Some(Timestamp.value publicationTime)
                            }
                        elif v.LifecycleState = PictureVersionLifecycleState.Published.ToString() then
                            { v with
                                LifecycleState = PictureVersionLifecycleState.Superseded.ToString()
                            }
                        else
                            v)

                Some
                    { dto with
                        Versions = updatedVersions
                        CurrentPublishedVersion = Some versionNum
                    }
            | None -> None)

/// Seed the projection from existing aggregates
let seedFromAggregates (aggregates: EnterprisePicture list) : Map<PlanningScopeId, Contracts.Core.EnterprisePicture> =
    aggregates
    |> List.fold
        (fun state agg ->
            let dto = mapToDto agg
            Map.add agg.PlanningScopeIdentifier dto state)
        initial

let getPublishedDemands
    (baseQueries: QueryService<EnterprisePictureDto, SemanticModel.PlanningScopeId>)
    : GetPublishedDemands =
    fun (scopeId: PlanningScopeId) ->
        taskResult {
            let! pictureOpt = baseQueries.GetById scopeId

            match pictureOpt with
            | None -> return (0, [])
            | Some pic ->
                let publishedVersionOpt = pic.Versions |> List.tryFind(fun v -> v.LifecycleState = "Published")

                match publishedVersionOpt with
                | None -> return (0, [])
                | Some pubVer ->
                    let! demandIds =
                        pubVer.DemandReferences
                        |> List.map DemandId.create
                        |> Result.sequenceOfResultList
                        |> Result.mapError mapSemanticValidationToApplicationError

                    return pubVer.VersionNumber, demandIds
        }

/// Returns distinct DemandIds referenced across the most recent `periods` Published/Superseded versions.
let getHistoricalDemandData (epCtx: ProjectionQueries) (scopeId: PlanningScopeId) (periods: int) =
    taskResult {
        if periods <= 0 then
            return []
        else
            let! pictureOpt = epCtx.GetById scopeId

            match pictureOpt with
            | None -> return []
            | Some pic ->
                let rawIds =
                    pic.Versions
                    |> List.filter(fun v -> v.LifecycleState = "Published" || v.LifecycleState = "Superseded")
                    |> List.sortByDescending(fun v -> v.VersionNumber)
                    |> List.truncate periods
                    |> List.collect(fun v -> v.DemandReferences)
                    |> List.distinct

                let! demandIds =
                    rawIds
                    |> List.map DemandId.create
                    |> Result.sequenceOfResultList
                    |> Result.mapError mapSemanticValidationToApplicationError

                return demandIds
    }

let getPublishedSupplies (epCtx: ProjectionQueries) (scopeId: PlanningScopeId) =
    taskResult {
        let! pictureOpt = epCtx.GetById scopeId

        match pictureOpt with
        | None -> return 0, [], []
        | Some pic ->
            match pic.Versions |> List.tryFind(fun v -> v.LifecycleState = "Published") with
            | None -> return 0, [], []
            | Some pubVer ->
                let! supplyIds =
                    pubVer.SupplyReferences
                    |> List.map SupplyId.create
                    |> Result.sequenceOfResultList
                    |> Result.mapError mapSemanticValidationToApplicationError

                let! invIds =
                    pubVer.InventoryReferences
                    |> List.map InventoryId.parse
                    |> Result.sequenceOfResultList
                    |> Result.mapError mapSemanticValidationToApplicationError

                return (pubVer.VersionNumber, supplyIds, invIds)
    }

type Projection =
    {
        BaseQueries: ProjectionQueries
        GetPublishedDemands: GetPublishedDemands
        GetHistoricalDemands: GetHistoricalDemands
        GetPublishedSupplies: GetPublishedSupplies
    }

let createProjection
    (createQueryService: CreateQueryService<EnterprisePictureEvent, EnterprisePictureDto, SemanticModel.PlanningScopeId>)
    (aggregates: list<SemanticModel.EnterprisePicture>)
    =
    taskResult {

        let state = seedFromAggregates aggregates

        let validEventTypes =
            [
                Medhavi.Core.ArsIdentifiers.EnterpriseEvents.pictureVersionComposed.Id
                Medhavi.Core.ArsIdentifiers.EnterpriseEvents.pictureVersionPublished.Id
            ]
            |> EnvelopeFilter.EventTypes

        let! queryCtx = createQueryService evolveProjection validEventTypes state "EnterprisePicture"

        return
            {
                BaseQueries = queryCtx.QueryService
                GetPublishedDemands = getPublishedDemands queryCtx.QueryService
                GetHistoricalDemands = getHistoricalDemandData queryCtx.QueryService
                GetPublishedSupplies = getPublishedSupplies queryCtx.QueryService
            },
            queryCtx.Dispose
    }
