/// Opaque Bounded-Context Hosting Boundary for Medhavi.MasterData (Domain Code M, O2 ratified 2026-12-22).
/// Loads ReferenceCatalog.json via PlatformDeps.ReadOnlyDocs, enforces strict applicative validation
/// (BR-M-001..008, BA-M-001 SHA-256 fingerprint, BA-M-002 BOM acyclicity), publishes BN-M-001
/// (MasterDataCatalogPublishedNotification) on Start, and exposes read-only MasterDataModuleApi.
module Medhavi.MasterData.Module

open System
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.MasterData

type MasterDataConfig =
    { CatalogDocumentKey: string }

type private RawItem =
    { ItemId: string
      StandardCogs: decimal
      ListPrice: decimal
      ShelfLifeDays: int }

type private RawBomEdge =
    { ParentItem: string
      ComponentItem: string
      UsageQuantity: decimal
      ScrapFactor: decimal }

type private RawLocation = { LocationId: string }
type private RawResource = { ResourceId: string }
type private RawSupplier = { SupplierId: string }
type private RawCustomerRef = { CustomerId: string }

type private RawLane =
    { LaneId: string
      Origin: string
      Destination: string
      TransitLeadTimeDays: int
      TransitTimeHours: decimal }

type private RawCatalogDocument =
    { Items: RawItem list
      Boms: RawBomEdge list
      Locations: RawLocation list
      Resources: RawResource list
      Suppliers: RawSupplier list
      TransportationLanes: RawLane list
      CustomerProfiles: RawCustomerRef list
      PlanningScopes: string list
      SourceReliabilities: Map<string, decimal> }

let private findDuplicates (kind: string) (ids: string list) : string list =
    ids
    |> List.countBy id
    |> List.choose(fun (key, count) ->
        if count > 1 then Some $"Duplicate {kind} identifier '{key}' ({count} occurrences)."
        else None)

/// BA-M-002: Pure DFS cycle detection over BillOfMaterials parent -> component edges (BR-M-004).
let private detectBomCycles (edges: RawBomEdge list) : string list =
    let adj =
        edges
        |> List.groupBy(fun e -> e.ParentItem)
        |> List.map(fun (p, es) -> p, es |> List.map(fun e -> e.ComponentItem))
        |> Map.ofList

    let rec dfs (visiting: Set<string>) (visited: Set<string>) (node: string) : Set<string> * string list =
        if Set.contains node visiting then
            visited, [ $"BOM cycle detected involving item '{node}' (BR-M-004)." ]
        elif Set.contains node visited then
            visited, []
        else
            let nextVisiting = Set.add node visiting
            let children = Map.tryFind node adj |> Option.defaultValue []

            let finalVisited, errs =
                children
                |> List.fold
                    (fun (visAcc, errAcc) child ->
                        let v2, e2 = dfs nextVisiting visAcc child
                        v2, errAcc @ e2)
                    (visited, [])

            Set.add node finalVisited, errs

    adj
    |> Map.keys
    |> Seq.fold
        (fun (visAcc, errAcc) root ->
            let v2, e2 = dfs Set.empty visAcc root
            v2, errAcc @ e2)
        (Set.empty, [])
    |> snd
    |> List.distinct

/// BA-M-001: Deterministic SHA-256 content fingerprint independent of JSON whitespace.
let private computeFingerprint (doc: RawCatalogDocument) : string =
    let sb = StringBuilder()

    for i in doc.Items |> List.sortBy(fun x -> x.ItemId) do
        sb.Append($"I:{i.ItemId}|{i.StandardCogs}|{i.ListPrice}|{i.ShelfLifeDays}\n") |> ignore

    for b in doc.Boms |> List.sortBy(fun x -> x.ParentItem, x.ComponentItem) do
        sb.Append($"B:{b.ParentItem}>{b.ComponentItem}|{b.UsageQuantity}|{b.ScrapFactor}\n") |> ignore

    for l in doc.Locations |> List.sortBy(fun x -> x.LocationId) do
        sb.Append($"L:{l.LocationId}\n") |> ignore

    for r in doc.Resources |> List.sortBy(fun x -> x.ResourceId) do
        sb.Append($"R:{r.ResourceId}\n") |> ignore

    for s in doc.Suppliers |> List.sortBy(fun x -> x.SupplierId) do
        sb.Append($"S:{s.SupplierId}\n") |> ignore

    for c in doc.CustomerProfiles |> List.sortBy(fun x -> x.CustomerId) do
        sb.Append($"C:{c.CustomerId}\n") |> ignore

    for ps in doc.PlanningScopes |> List.sort do
        sb.Append($"P:{ps}\n") |> ignore

    for ln in doc.TransportationLanes |> List.sortBy(fun x -> x.LaneId) do
        sb.Append($"T:{ln.LaneId}|{ln.Origin}>{ln.Destination}|{ln.TransitLeadTimeDays}|{ln.TransitTimeHours}\n") |> ignore

    for (srcKey, score) in doc.SourceReliabilities |> Map.toList |> List.sortBy fst do
        sb.Append($"D:{srcKey}|{score}\n") |> ignore

    use sha = SHA256.Create()
    let bytes = Encoding.UTF8.GetBytes(sb.ToString())
    sha.ComputeHash bytes |> Convert.ToHexString

let private validateCatalog (doc: RawCatalogDocument) : Result<unit, string list> =
    let itemIds = doc.Items |> List.map(fun x -> x.ItemId)
    let itemSet = Set.ofList itemIds
    let locIds = doc.Locations |> List.map(fun x -> x.LocationId)
    let locSet = Set.ofList locIds
    let resIds = doc.Resources |> List.map(fun x -> x.ResourceId)
    let supIds = doc.Suppliers |> List.map(fun x -> x.SupplierId)
    let custIds = doc.CustomerProfiles |> List.map(fun x -> x.CustomerId)
    let scopeIds = doc.PlanningScopes
    let laneIds = doc.TransportationLanes |> List.map(fun x -> x.LaneId)

    let duplicateErrors =
        [ yield! findDuplicates "Item" itemIds
          yield! findDuplicates "Location" locIds
          yield! findDuplicates "PhysicalResource" resIds
          yield! findDuplicates "Supplier" supIds
          yield! findDuplicates "Customer" custIds
          yield! findDuplicates "PlanningScope" scopeIds
          yield! findDuplicates "TransportationLane" laneIds ]

    let itemErrors =
        doc.Items
        |> List.collect(fun i ->
            [ if String.IsNullOrWhiteSpace i.ItemId then yield "ItemId cannot be empty (BR-M-001)."
              if i.StandardCogs < 0m then yield $"Item '{i.ItemId}' StandardCogs cannot be negative."
              if i.ListPrice < 0m then yield $"Item '{i.ItemId}' ListPrice cannot be negative." ])

    let bomErrors =
        doc.Boms
        |> List.collect(fun b ->
            [ if not(Set.contains b.ParentItem itemSet) then
                  yield $"BOM parent item '{b.ParentItem}' not found in Items (BR-M-003)."
              if not(Set.contains b.ComponentItem itemSet) then
                  yield $"BOM component item '{b.ComponentItem}' not found in Items (BR-M-003)."
              if b.UsageQuantity <= 0m then
                  yield $"BOM edge '{b.ParentItem}->{b.ComponentItem}' UsageQuantity must be > 0 (BR-M-004)." ])

    let laneErrors =
        doc.TransportationLanes
        |> List.collect(fun ln ->
            [ if not(Set.contains ln.Origin locSet) then
                  yield $"Lane '{ln.LaneId}' origin '{ln.Origin}' not found in Locations (BR-M-003)."
              if not(Set.contains ln.Destination locSet) then
                  yield $"Lane '{ln.LaneId}' destination '{ln.Destination}' not found in Locations (BR-M-003)."
              if ln.Origin = ln.Destination then
                  yield $"Lane '{ln.LaneId}' origin and destination must differ (BR-M-005)."
              if ln.TransitLeadTimeDays < 1 || ln.TransitTimeHours <= 0m || ln.TransitTimeHours > decimal(ln.TransitLeadTimeDays * 24) then
                  yield $"Lane '{ln.LaneId}' inconsistent transit time ({ln.TransitTimeHours}h vs {ln.TransitLeadTimeDays}d)." ])

    let sourceErrors =
        doc.SourceReliabilities
        |> Map.toList
        |> List.collect(fun (src, score) ->
            [ if String.IsNullOrWhiteSpace src then yield "DataSource identifier cannot be empty (BR-M-007)."
              if score < 0m || score > 1m then yield $"DataSource '{src}' reliability {score} must be in [0, 1] (BR-M-007)." ])

    let cycleErrors = detectBomCycles doc.Boms
    let allErrors = duplicateErrors @ itemErrors @ bomErrors @ laneErrors @ sourceErrors @ cycleErrors
    if List.isEmpty allErrors then Ok() else Error allErrors

let bootstrap
    (config: MasterDataConfig)
    (platform: PlatformDeps)
    : TaskResult<HostedModule<MasterDataModuleApi>, StartupError> =
    taskResult {
        if String.IsNullOrWhiteSpace config.CatalogDocumentKey then
            return! TaskResult.fail(StartupError.InvalidConfiguration("MasterData", "CatalogDocumentKey cannot be empty."))
        else
            let! (rawOpt: string option) =
                platform.ReadOnlyDocs.ReadDocument config.CatalogDocumentKey CancellationToken.None
                |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure("MasterData", pf))

            let! (rawJson: string) =
                match rawOpt with
                | Some json -> TaskResult.return' json
                | None ->
                    TaskResult.fail(StartupError.InvalidReferenceData("MasterData", [ $"Required reference document '{config.CatalogDocumentKey}' was not found (BR-M-008)." ]))

            let! (doc: RawCatalogDocument) =
                match Medhavi.Foundation.Codec.json<RawCatalogDocument>.Decode rawJson with
                | Error decErr ->
                    TaskResult.fail(StartupError.InvalidReferenceData("MasterData", [ $"Invalid JSON in '{config.CatalogDocumentKey}': {decErr}" ]))
                | Ok parsed when isNull(box parsed) ->
                    TaskResult.fail(StartupError.InvalidReferenceData("MasterData", [ $"Document '{config.CatalogDocumentKey}' deserialized to null." ]))
                | Ok parsed ->
                    match validateCatalog parsed with
                    | Ok() -> TaskResult.return' parsed
                    | Error errs -> TaskResult.fail(StartupError.InvalidReferenceData("MasterData", errs))

            let fingerprint = computeFingerprint doc
            let loadedAt = platform.Clock()

            let! (publishedTs: Timestamp) =
                Timestamp.create loadedAt
                |> Result.mapError(fun e -> StartupError.InvalidReferenceData("MasterData", [ $"Invalid clock timestamp: {e}" ]))
                |> TaskResult.ofResult

            let summary: MasterDataCatalogSummaryDto =
                { CatalogVersion = 1
                  ContentFingerprint = fingerprint
                  ItemCount = doc.Items.Length
                  BomEdgeCount = doc.Boms.Length
                  LocationCount = doc.Locations.Length
                  ResourceCount = doc.Resources.Length
                  SupplierCount = doc.Suppliers.Length
                  LaneCount = doc.TransportationLanes.Length
                  DataSourceCount = doc.SourceReliabilities.Count
                  PublishedAt = loadedAt }

            let notification: MasterDataCatalogPublishedNotification =
                { CatalogVersion = summary.CatalogVersion
                  ContentFingerprint = fingerprint
                  PublishedAt = publishedTs
                  Items =
                    doc.Items
                    |> List.map(fun i ->
                        { ItemId = i.ItemId
                          StandardCogs = i.StandardCogs
                          ListPrice = i.ListPrice
                          ShelfLifeDays = i.ShelfLifeDays })
                  Boms =
                    doc.Boms
                    |> List.map(fun b ->
                        { ParentItem = b.ParentItem
                          ComponentItem = b.ComponentItem
                          UsageQuantity = b.UsageQuantity
                          ScrapFactor = b.ScrapFactor })
                  Locations = doc.Locations |> List.map(fun l -> l.LocationId)
                  Resources = doc.Resources |> List.map(fun r -> r.ResourceId)
                  Suppliers = doc.Suppliers |> List.map(fun s -> s.SupplierId)
                  Customers = doc.CustomerProfiles |> List.map(fun c -> c.CustomerId)
                  PlanningScopes = doc.PlanningScopes
                  Lanes =
                    doc.TransportationLanes
                    |> List.map(fun ln ->
                        { LaneId = ln.LaneId
                          Origin = ln.Origin
                          Destination = ln.Destination
                          TransitLeadTimeDays = ln.TransitLeadTimeDays
                          TransitTimeHours = ln.TransitTimeHours })
                  SourceReliabilities = doc.SourceReliabilities }

            let itemsDto: MasterDataItemRefDto list =
                doc.Items
                |> List.map(fun i ->
                    { ItemId = i.ItemId
                      StandardCogs = i.StandardCogs
                      ListPrice = i.ListPrice
                      ShelfLifeDays = i.ShelfLifeDays })

            let bomsDto: MasterDataBomEdgeDto list =
                doc.Boms
                |> List.map(fun b ->
                    { ParentItem = b.ParentItem
                      ComponentItem = b.ComponentItem
                      UsageQuantity = b.UsageQuantity
                      ScrapFactor = b.ScrapFactor })

            let lanesDto: MasterDataLaneRefDto list =
                doc.TransportationLanes
                |> List.map(fun ln ->
                    { LaneId = ln.LaneId
                      Origin = ln.Origin
                      Destination = ln.Destination
                      TransitLeadTimeDays = ln.TransitLeadTimeDays
                      TransitTimeHours = ln.TransitTimeHours })

            let api: MasterDataModuleApi =
                { GetSummary = fun () -> Task.FromResult summary
                  GetItems = fun () -> Task.FromResult itemsDto
                  GetBomEdges = fun () -> Task.FromResult bomsDto
                  GetLanes = fun () -> Task.FromResult lanesDto
                  GetSourceReliability =
                    fun source ->
                        match Lookups.trySourceReliability doc.SourceReliabilities source with
                        | Ok score -> Task.FromResult(Ok score)
                        | Error _ -> Task.FromResult(Error(ApiError.notFound "DataSource" source)) }

            let start (ct: CancellationToken) : TaskResult<unit, StartupError> =
                task {
                    match Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>.Encode notification with
                    | Error encErr ->
                        return
                            Error(
                                StartupError.InfrastructureFailure(
                                    "MasterData",
                                    Medhavi.Foundation.Failure.ApplicationError.Infrastructure(
                                        Medhavi.Foundation.Failure.InfrastructureError.Serialization
                                            $"BN-M-001: {encErr}"
                                    )
                                )
                            )
                    | Ok json ->
                        let env =
                            Envelope.Create(
                                eventType = MasterDataNotificationContracts.catalogPublished.NotificationId,
                                domainCode = "M",
                                aggregateType = "MasterDataCatalogSnapshot",
                                aggregateId = $"catalog-v{summary.CatalogVersion}",
                                occurrenceNumber = int64 summary.CatalogVersion,
                                capabilityId = MasterDataNotificationContracts.catalogPublished.OwnerCapabilityId,
                                dataJson = json
                            )

                        match! platform.EventTransport.Publish "category-MasterDataCatalogSnapshot" [ env ] ExpectedRevision.Any ct with
                        | Ok _ -> return Ok()
                        | Error pf -> return Error(StartupError.InfrastructureFailure("MasterData", pf))
                }

            let health () : Task<ComponentHealth> =
                Task.FromResult(
                    { ComponentName = "MasterData"
                      Status = Healthy
                      LastChecked = platform.Clock()
                      ResponseTime = None
                      Details = Map [ "CatalogVersion", box summary.CatalogVersion; "Fingerprint", box summary.ContentFingerprint ] }
                )

            let stop (_ct: CancellationToken) : Task<unit> = task { return () }

            return
                { Name = "MasterData"
                  Api = api
                  Start = start
                  Health = health
                  Stop = stop }
    }
