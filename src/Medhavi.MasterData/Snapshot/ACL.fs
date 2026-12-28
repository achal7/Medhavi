module Medhavi.MasterData.Snapshot.ACL

open System
open System.Globalization
open Medhavi.Common.Validation
open Medhavi.SemanticModel
open Medhavi.MasterData
open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Rules

let private parseUtcOffset (entityId: string) (raw: string) : Validation<TimeSpan, CatalogValidationError> =
    let fail msg = err ArsIdentifiers.Rules.semanticInvariant.Id "TimeZone" entityId (Some "UtcOffset") msg

    if String.IsNullOrWhiteSpace raw then
        fail "UtcOffset cannot be empty."
    else
        let trimmed = raw.Trim()

        let sign, body =
            if trimmed.StartsWith "+" then 1, trimmed.Substring 1
            elif trimmed.StartsWith "-" then -1, trimmed.Substring 1
            else 0, trimmed

        if sign = 0 then
            fail $"Invalid UtcOffset '{raw}' (must start with '+' or '-', e.g. '+01:00')."
        else
            match TimeSpan.TryParseExact(body, @"hh\:mm", CultureInfo.InvariantCulture) with
            | true, ts -> Valid(if sign < 0 then ts.Negate() else ts)
            | false, _ -> fail $"Invalid UtcOffset '{raw}' (expected strict '±hh:mm', e.g. '+01:00')."

let private parseOptionalTimestamp kind id field (opt: DateTimeOffset option) =
    match opt with
    | None -> Valid None
    | Some dto -> Timestamp.create dto |> Result.map Some |> ofSemanticResult kind id (Some field)

let private parseCapacity
    kind
    id
    prefix
    (cap: Medhavi.Contracts.SemanticModel.Capacity)
    (uomSet: Set<string>)
    (vocabSet: Set<string>)
    : Validation<Capacity, CatalogValidationError> =
    let uomCheck = requireRef kind id $"{prefix}.UnitOfMeasureId" uomSet "UnitOfMeasure" cap.UnitOfMeasureId
    let measCheck = requireRef kind id $"{prefix}.CapacityMeasureId" vocabSet "VocabularyEntry" cap.CapacityMeasureId
    let uomV = UnitOfMeasureId.create cap.UnitOfMeasureId |> ofSemanticResult kind id (Some $"{prefix}.UnitOfMeasureId")

    let qtyV =
        match uomV with
        | Valid uomId ->
            Quantity.createWithUoM cap.OutputQuantity uomId
            |> ofSemanticResult kind id (Some $"{prefix}.OutputQuantity")
        | Invalid errs -> Invalid errs

    let durV =
        match Duration.fromMinutes cap.TimePeriodMinutes with
        | Ok d -> Valid d
        | Error de ->
            err ArsIdentifiers.Rules.semanticInvariant.Id kind id (Some $"{prefix}.TimePeriodMinutes") (sprintf "%A" de)

    let measV =
        VocabularyEntryId.create cap.CapacityMeasureId |> ofSemanticResult kind id (Some $"{prefix}.CapacityMeasureId")

    uomCheck
    *> measCheck
    *> lift3
        (fun q d m ->
            {
                CapacityMeasure = m
                OutputQuantity = q
                TimePeriod = d
            })
        qtyV
        durV
        measV

/// Parses external MasterDataCatalog into typed CatalogData, accumulating syntax, attribute, and
/// missing-FK errors in a single pass so downstream Rules.fs receives pure SemanticModel records.
let parseCatalog
    (doc: Medhavi.Contracts.SemanticModel.MasterDataCatalog)
    : Result<CatalogData, CatalogValidationError list> =
    let uomSet = doc.UnitOfMeasures |> List.map(fun x -> x.Id) |> Set.ofList
    let tzSet = doc.TimeZones |> List.map(fun x -> x.Id) |> Set.ofList
    let vocabSet = doc.VocabularyEntries |> List.map(fun x -> x.Id) |> Set.ofList
    let calSet = doc.Calendars |> List.map(fun x -> x.Id) |> Set.ofList
    let itemSet = doc.Items |> List.map(fun x -> x.Id) |> Set.ofList
    let locSet = doc.Locations |> List.map(fun x -> x.Id) |> Set.ofList
    let rgSet = doc.ResourceGroups |> List.map(fun x -> x.Id) |> Set.ofList
    let srSet = doc.StandardResources |> List.map(fun x -> x.Id) |> Set.ofList
    let laneSet = doc.TransportationLanes |> List.map(fun x -> x.Id) |> Set.ofList

    let uomsV =
        doc.UnitOfMeasures
        |> traverseV(fun u ->
            lift2
                (fun uid st ->
                    {
                        UnitIdentifier = uid
                        UnitName = u.Name
                        UnitClassification = u.UnitClassification
                        AdoptionState = st
                    })
                (UnitOfMeasureId.create u.Id |> ofSemanticResult "UnitOfMeasure" u.Id (Some "Id"))
                (AdoptionState.fromString u.State |> ofSemanticResult "UnitOfMeasure" u.Id (Some "State")))

    let tzsV =
        doc.TimeZones
        |> traverseV(fun t ->
            lift2
                (fun tid off ->
                    {
                        TimeZoneIdentifier = tid
                        DisplayName = t.DisplayName
                        UtcOffset = off
                    })
                (TimeZoneId.create t.Id |> ofSemanticResult "TimeZone" t.Id (Some "Id"))
                (parseUtcOffset t.Id t.UtcOffset))

    let vocabV =
        doc.VocabularyEntries
        |> traverseV(fun v ->
            lift3
                (fun catId eid st ->
                    {
                        VocabularyCategoryIdentifier = catId
                        EntryIdentifier = eid
                        EntryName = v.Name
                        LifecycleState = st
                    })
                (VocabularyEntryId.create v.CategoryId |> ofSemanticResult "VocabularyEntry" v.Id (Some "CategoryId"))
                (VocabularyEntryId.create v.Id |> ofSemanticResult "VocabularyEntry" v.Id (Some "Id"))
                (GovernedCatalogState.fromString v.State |> ofSemanticResult "VocabularyEntry" v.Id (Some "State")))

    let calsV =
        doc.Calendars
        |> traverseV(fun c ->
            requireRef "Calendar" c.Id "TimeZoneId" tzSet "TimeZone" c.TimeZoneId
            *> lift3
                (fun cid tid st ->
                    {
                        CalendarIdentifier = cid
                        CalendarName = c.Name
                        TimeZone = tid
                        CalendarDefinitionReference = c.CalendarDefinitionReference
                        VersionNumber = c.VersionNumber
                        AdoptionState = st
                    })
                (CalendarId.create c.Id |> ofSemanticResult "Calendar" c.Id (Some "Id"))
                (TimeZoneId.create c.TimeZoneId |> ofSemanticResult "Calendar" c.Id (Some "TimeZoneId"))
                (CalendarAdoptionState.fromString c.State |> ofSemanticResult "Calendar" c.Id (Some "State")))

    let ppsV =
        doc.PlanningPeriods
        |> traverseV(fun p ->
            lift2
                (fun pid st ->
                    {
                        PlanningPeriodIdentifier = pid
                        DisplayName = p.Name
                        AdoptionState = st
                    })
                (PlanningPeriodId.create p.Id |> ofSemanticResult "PlanningPeriod" p.Id (Some "Id"))
                (AdoptionState.fromString p.State |> ofSemanticResult "PlanningPeriod" p.Id (Some "State")))

    let itemsV =
        doc.Items
        |> traverseV(fun i ->
            let typeV =
                match i.ItemType with
                | None -> Valid None
                | Some t ->
                    requireRef "Item" i.Id "ItemType" vocabSet "VocabularyEntry" t
                    *> (VocabularyEntryId.create t |> Result.map Some |> ofSemanticResult "Item" i.Id (Some "ItemType"))

            let rolesV =
                i.ItemRoles
                |> traverseV(fun r ->
                    requireRef "Item" i.Id "ItemRoles" vocabSet "VocabularyEntry" r
                    *> (VocabularyEntryId.create r |> ofSemanticResult "Item" i.Id (Some "ItemRoles")))

            checkNonNegativeDecimal "Item" i.Id "StandardCogs" i.StandardCogs
            *> checkNonNegativeDecimal "Item" i.Id "ListPrice" i.ListPrice
            *> checkNonNegativeInt "Item" i.Id "ShelfLifeDays" i.ShelfLifeDays
            *> requireRef "Item" i.Id "UnitOfMeasureId" uomSet "UnitOfMeasure" i.UnitOfMeasureId
            *> lift5
                (fun iid uomId tOpt roles st ->
                    {
                        Item =
                            {
                                ItemIdentifier = iid
                                EnterpriseBusinessIdentifier = i.EnterpriseBusinessIdentifier
                                ItemName = i.Name
                                ItemType = tOpt
                                ItemRoles = roles
                                UnitOfMeasure = uomId
                                LifecycleState = st
                            }
                        StandardCogs = i.StandardCogs
                        ListPrice = i.ListPrice
                        ShelfLifeDays = i.ShelfLifeDays
                    })
                (ItemId.create i.Id |> ofSemanticResult "Item" i.Id (Some "Id"))
                (UnitOfMeasureId.create i.UnitOfMeasureId |> ofSemanticResult "Item" i.Id (Some "UnitOfMeasureId"))
                typeV
                rolesV
                (ReferenceLifecycle.fromString i.State |> ofSemanticResult "Item" i.Id (Some "State")))

    let locsV =
        doc.Locations
        |> traverseV(fun l ->
            requireRef "Location" l.Id "TimeZoneId" tzSet "TimeZone" l.TimeZoneId
            *> lift4
                (fun lid tid lt st ->
                    {
                        LocationIdentifier = lid
                        LocationName = l.Name
                        LocationType = lt
                        TimeZone = tid
                        LifecycleState = st
                    })
                (LocationId.create l.Id |> ofSemanticResult "Location" l.Id (Some "Id"))
                (TimeZoneId.create l.TimeZoneId |> ofSemanticResult "Location" l.Id (Some "TimeZoneId"))
                (LocationType.fromString l.LocationType |> ofSemanticResult "Location" l.Id (Some "LocationType"))
                (LocationLifecycleState.fromString l.State |> ofSemanticResult "Location" l.Id (Some "State")))

    let custsV =
        doc.Customers
        |> traverseV(fun c ->
            lift3
                (fun cid cls st ->
                    {
                        Id = cid
                        Name = c.Name
                        CustomerClass = cls
                        State = st
                    })
                (CustomerId.create c.Id |> ofSemanticResult "Customer" c.Id (Some "Id"))
                (CustomerClass.fromString c.CustomerClass |> ofSemanticResult "Customer" c.Id (Some "CustomerClass"))
                (ReferenceLifecycle.fromString c.State |> ofSemanticResult "Customer" c.Id (Some "State")))

    let supsV =
        doc.Suppliers
        |> traverseV(fun s ->
            lift2
                (fun sid st ->
                    {
                        SupplierIdentifier = sid
                        SupplierName = s.Name
                        LifecycleState = st
                    })
                (SupplierId.create s.Id |> ofSemanticResult "Supplier" s.Id (Some "Id"))
                (ReferenceLifecycle.fromString s.State |> ofSemanticResult "Supplier" s.Id (Some "State")))

    let rgsV =
        doc.ResourceGroups
        |> traverseV(fun rg ->
            requireRef "ResourceGroup" rg.Id "ResourceGroupTypeId" vocabSet "VocabularyEntry" rg.ResourceGroupTypeId
            *> requireRef "ResourceGroup" rg.Id "CalendarId" calSet "Calendar" rg.CalendarId
            *> lift4
                (fun id vId cId st ->
                    {
                        ResourceGroupIdentifier = id
                        ResourceGroupName = rg.Name
                        ResourceGroupType = vId
                        Calendar = cId
                        LifecycleState = st
                    })
                (ResourceGroupId.create rg.Id |> ofSemanticResult "ResourceGroup" rg.Id (Some "Id"))
                (VocabularyEntryId.create rg.ResourceGroupTypeId
                 |> ofSemanticResult "ResourceGroup" rg.Id (Some "ResourceGroupTypeId"))
                (CalendarId.create rg.CalendarId |> ofSemanticResult "ResourceGroup" rg.Id (Some "CalendarId"))
                (ReferenceLifecycle.fromString rg.State |> ofSemanticResult "ResourceGroup" rg.Id (Some "State")))

    let srsV =
        doc.StandardResources
        |> traverseV(fun sr ->
            requireRef "StandardResource" sr.Id "ResourceTypeId" vocabSet "VocabularyEntry" sr.ResourceTypeId
            *> requireRef "StandardResource" sr.Id "CalendarId" calSet "Calendar" sr.CalendarId
            *> lift5
                (fun id vId cId cap st ->
                    {
                        StandardResourceIdentifier = id
                        StandardResourceName = sr.Name
                        CapabilityDescription = sr.CapabilityDescription
                        ResourceType = vId
                        ReferenceCapacity = cap
                        Calendar = cId
                        LifecycleState = st
                    })
                (StandardResourceId.create sr.Id |> ofSemanticResult "StandardResource" sr.Id (Some "Id"))
                (VocabularyEntryId.create sr.ResourceTypeId
                 |> ofSemanticResult "StandardResource" sr.Id (Some "ResourceTypeId"))
                (CalendarId.create sr.CalendarId |> ofSemanticResult "StandardResource" sr.Id (Some "CalendarId"))
                (parseCapacity "StandardResource" sr.Id "ReferenceCapacity" sr.ReferenceCapacity uomSet vocabSet)
                (ReferenceLifecycle.fromString sr.State |> ofSemanticResult "StandardResource" sr.Id (Some "State")))

    let ressV =
        doc.Resources
        |> traverseV(fun r ->
            let rgOptV =
                match r.ResourceGroupId with
                | None -> Valid None
                | Some g ->
                    requireRef "PhysicalResource" r.Id "ResourceGroupId" rgSet "ResourceGroup" g
                    *> (ResourceGroupId.create g
                        |> Result.map Some
                        |> ofSemanticResult "PhysicalResource" r.Id (Some "ResourceGroupId"))

            let srOptV =
                match r.StandardResourceId with
                | None -> Valid None
                | Some s ->
                    requireRef "PhysicalResource" r.Id "StandardResourceId" srSet "StandardResource" s
                    *> (StandardResourceId.create s
                        |> Result.map Some
                        |> ofSemanticResult "PhysicalResource" r.Id (Some "StandardResourceId"))

            requireRef "PhysicalResource" r.Id "LocationId" locSet "Location" r.LocationId
            *> requireRef "PhysicalResource" r.Id "CalendarId" calSet "Calendar" r.CalendarId
            *> lift7
                (fun id locId rgOpt srOpt calId cap st ->
                    {
                        PhysicalResourceIdentifier = id
                        PhysicalResourceName = r.Name
                        Location = locId
                        ResourceGroup = rgOpt
                        StandardResource = srOpt
                        Calendar = calId
                        AssignedCapacity = cap
                        LifecycleState = st
                    })
                (PhysicalResourceId.create r.Id |> ofSemanticResult "PhysicalResource" r.Id (Some "Id"))
                (LocationId.create r.LocationId |> ofSemanticResult "PhysicalResource" r.Id (Some "LocationId"))
                rgOptV
                srOptV
                (CalendarId.create r.CalendarId |> ofSemanticResult "PhysicalResource" r.Id (Some "CalendarId"))
                (parseCapacity "PhysicalResource" r.Id "AssignedCapacity" r.AssignedCapacity uomSet vocabSet)
                (ReferenceLifecycle.fromString r.State |> ofSemanticResult "PhysicalResource" r.Id (Some "State")))

    let lanesV =
        doc.TransportationLanes
        |> traverseV(fun ln ->
            requireRef "TransportationLane" ln.Id "OriginLocationId" locSet "Location" ln.OriginLocationId
            *> requireRef "TransportationLane" ln.Id "DestinationLocationId" locSet "Location" ln.DestinationLocationId
            *> lift4
                (fun id orig dest st ->
                    {
                        LaneIdentifier = id
                        LaneName = ln.Name
                        Origin = orig
                        Destination = dest
                        LifecycleState = st
                    })
                (TransportationLaneId.create ln.Id |> ofSemanticResult "TransportationLane" ln.Id (Some "Id"))
                (LocationId.create ln.OriginLocationId
                 |> ofSemanticResult "TransportationLane" ln.Id (Some "OriginLocationId"))
                (LocationId.create ln.DestinationLocationId
                 |> ofSemanticResult "TransportationLane" ln.Id (Some "DestinationLocationId"))
                (ReferenceLifecycle.fromString ln.State |> ofSemanticResult "TransportationLane" ln.Id (Some "State")))

    let netsV =
        doc.Networks
        |> traverseV(fun n ->
            let locsNV =
                n.ParticipatingLocationIds
                |> traverseV(fun l ->
                    requireRef "Network" n.Id "ParticipatingLocationIds" locSet "Location" l
                    *> (LocationId.create l |> ofSemanticResult "Network" n.Id (Some "ParticipatingLocationIds")))

            let lanesNV =
                n.TransportationLaneIds
                |> traverseV(fun ln ->
                    requireRef "Network" n.Id "TransportationLaneIds" laneSet "TransportationLane" ln
                    *> (TransportationLaneId.create ln
                        |> ofSemanticResult "Network" n.Id (Some "TransportationLaneIds")))

            lift4
                (fun nid ls lns st ->
                    {
                        NetworkIdentifier = nid
                        NetworkName = n.Name
                        ParticipatingLocations = ls
                        TransportationLanes = lns
                        LifecycleState = st
                    })
                (NetworkId.create n.Id |> ofSemanticResult "Network" n.Id (Some "Id"))
                locsNV
                lanesNV
                (ReferenceLifecycle.fromString n.State |> ofSemanticResult "Network" n.Id (Some "State")))

    let scopesV =
        doc.PlanningScopes
        |> traverseV(fun ps ->
            lift2
                (fun id st ->
                    {
                        PlanningScopeIdentifier = id
                        ScopeName = ps.Name
                        BoundaryStatement = ps.BoundaryStatement
                        BoundaryRules = []
                        LifecycleState = st
                    })
                (PlanningScopeId.create ps.Id |> ofSemanticResult "PlanningScope" ps.Id (Some "Id"))
                (ReferenceLifecycle.fromString ps.State |> ofSemanticResult "PlanningScope" ps.Id (Some "State")))

    let bomsV =
        doc.Boms
        |> traverseV(fun b ->
            let linesV =
                b.Lines
                |> traverseV(fun l ->
                    requireRef
                        "BillOfMaterials"
                        b.Id
                        $"Lines[{l.LineId}].ComponentItemId"
                        itemSet
                        "Item"
                        l.ComponentItemId
                    *> lift3
                        (fun lid cid qty ->
                            {
                                LineIdentifier = lid
                                SequenceNumber = l.SequenceNumber
                                ComponentItem = cid
                                QuantityPerParent = qty
                            })
                        (LineIdentifier.create l.LineId |> ofSemanticResult "BomLine" l.LineId (Some "LineId"))
                        (ItemId.create l.ComponentItemId
                         |> ofSemanticResult "BomLine" l.LineId (Some "ComponentItemId"))
                        (Quantity.create l.QuantityPerParent
                         |> ofSemanticResult "BomLine" l.LineId (Some "QuantityPerParent")))

            requireRef "BillOfMaterials" b.Id "ParentItemId" itemSet "Item" b.ParentItemId
            *> lift6
                (fun bid pid st effTs endTs ls ->
                    {
                        BomVersionIdentifier = bid
                        ParentItem = pid
                        VersionNumber = b.VersionNumber
                        EffectiveDate = effTs
                        EndDate = endTs
                        Lines = ls
                        LifecycleState = st
                    })
                (BomVersionId.create b.Id |> ofSemanticResult "BillOfMaterials" b.Id (Some "Id"))
                (ItemId.create b.ParentItemId |> ofSemanticResult "BillOfMaterials" b.Id (Some "ParentItemId"))
                (BomLifecycleState.fromString b.State |> ofSemanticResult "BillOfMaterials" b.Id (Some "State"))
                (parseOptionalTimestamp "BillOfMaterials" b.Id "EffectiveDate" b.EffectiveDate)
                (parseOptionalTimestamp "BillOfMaterials" b.Id "EndDate" b.EndDate)
                linesV)

    let part1 =
        (fun a b c d e f g h -> a, b, c, d, e, f, g, h) <!> uomsV
        <*> tzsV
        <*> vocabV
        <*> calsV
        <*> ppsV
        <*> itemsV
        <*> locsV
        <*> custsV

    let part2 =
        (fun a b c d e f g h -> a, b, c, d, e, f, g, h) <!> supsV
        <*> rgsV
        <*> srsV
        <*> ressV
        <*> lanesV
        <*> netsV
        <*> scopesV
        <*> bomsV

    let parseDataSource (ds: Medhavi.Contracts.SemanticModel.DataSourceRegistration) : Validation<ValidatedDataSource, CatalogValidationError> =
        let srcId = if isNull ds.SourceSystemId then "" else ds.SourceSystemId.Trim()
        let prov = if isNull ds.Provenance then "" else ds.Provenance.Trim()

        let idV =
            if String.IsNullOrWhiteSpace srcId then
                err ArsIdentifiers.Rules.sourceReliabilityRange.Id "DataSource" "" (Some "SourceSystemId") "DataSource SourceSystemId cannot be empty."
            else
                Valid srcId

        let provV =
            if String.IsNullOrWhiteSpace prov then
                err ArsIdentifiers.Rules.sourceReliabilityRange.Id "DataSource" srcId (Some "Provenance") "DataSource Provenance cannot be empty (PO-M-001)."
            else
                Valid prov

        let stateV =
            match DataSourceState.fromString ds.State with
            | Ok s -> Valid s
            | Error msg -> err ArsIdentifiers.Rules.semanticInvariant.Id "DataSource" srcId (Some "State") msg

        (fun id provenance state ->
            {
                SourceSystemId = id
                Reliability = ds.Reliability
                Provenance = provenance
                State = state
            })
        <!> idV
        <*> provV
        <*> stateV

    let dataSourcesV =
        if isNull(box doc.DataSources) then
            err ArsIdentifiers.Rules.semanticInvariant.Id "Catalog" "root" (Some "DataSources") "DataSources collection cannot be null."
        else
            traverseV parseDataSource doc.DataSources

    let part2WithSources =
        lift2 (fun p2 ds -> (p2, ds)) part2 dataSourcesV

    lift2
        (fun (uoms, tzs, vocab, cals, pps, items, locs, custs) ((sups, rgs, srs, ress, lanes, nets, scopes, boms), dataSources) ->
            {
                UnitOfMeasures = uoms
                TimeZones = tzs
                VocabularyEntries = vocab
                Calendars = cals
                PlanningPeriods = pps
                Items = items
                Locations = locs
                Customers = custs
                Suppliers = sups
                ResourceGroups = rgs
                StandardResources = srs
                Resources = ress
                TransportationLanes = lanes
                Networks = nets
                PlanningScopes = scopes
                Boms = boms
                DataSources = dataSources
            })
        part1
        part2WithSources
    |> toResult
