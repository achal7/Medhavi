/// Pure validation rules for typed CatalogData (BR-M-001..008, PO-M-001) plus shared applicative
module Medhavi.MasterData.Snapshot.Rules

open System
open Medhavi.Common.Validation
open Medhavi.SemanticModel
open Medhavi.MasterData
open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Policies

type CatalogValidationOutput =
    {
        Catalog: ValidatedCatalog
        Warnings: CatalogWarning list
    }

let internal err ruleId kind entityId field message : Validation<'T, CatalogValidationError> =
    Invalid [ CatalogValidationError.create ruleId kind entityId field message ]

let internal ofSemanticResult
    kind
    entityId
    field
    (res: Result<'T, SemanticValidationError>)
    : Validation<'T, CatalogValidationError> =
    match res with
    | Ok v -> Valid v
    | Error se -> err ArsIdentifiers.Rules.semanticInvariant.Id kind entityId field (sprintf "%A" se)

/// Tail-recursive error-accumulating traversal (safe for large catalogs, preserves error order).
let internal traverseV (f: 'a -> Validation<'b, 'e>) (items: 'a list) : Validation<'b list, 'e> =
    let rec loop okAcc errAcc remaining =
        match remaining with
        | [] -> if List.isEmpty errAcc then Valid(List.rev okAcc) else Invalid(List.rev errAcc)
        | head :: tail ->
            match f head with
            | Valid v -> loop (v :: okAcc) errAcc tail
            | Invalid errs -> loop okAcc (List.rev errs @ errAcc) tail

    loop [] [] items

let internal lift6 f a b c d e g = f <!> a <*> b <*> c <*> d <*> e <*> g
let internal lift7 f a b c d e g h = f <!> a <*> b <*> c <*> d <*> e <*> g <*> h

let internal requireRef
    kind
    entityId
    field
    (targetSet: Set<string>)
    targetKind
    rawRef
    : Validation<unit, CatalogValidationError> =
    if Set.contains rawRef targetSet then
        Valid()
    else
        err
            ArsIdentifiers.Rules.referentialIntegrity.Id
            kind
            entityId
            (Some field)
            $"References unknown {targetKind} '{rawRef}'."

let internal checkNonNegativeDecimal kind entityId field (value: decimal) : Validation<unit, CatalogValidationError> =
    if value < 0m then
        err ArsIdentifiers.Rules.semanticInvariant.Id kind entityId (Some field) $"{field} cannot be negative."
    else
        Valid()

let internal checkNonNegativeInt kind entityId field (value: int) : Validation<unit, CatalogValidationError> =
    if value < 0 then
        err ArsIdentifiers.Rules.semanticInvariant.Id kind entityId (Some field) $"{field} cannot be negative."
    else
        Valid()

let private findDuplicatesBy kind (keyFn: 'T -> string) (items: 'T list) : CatalogValidationError list =
    items
    |> List.countBy keyFn
    |> List.choose(fun (key, count) ->
        if count > 1 then
            Some(
                CatalogValidationError.create
                    ArsIdentifiers.Rules.uniqueIdentifier.Id
                    kind
                    key
                    (Some "Id")
                    $"Duplicate {kind} identifier '{key}' ({count} occurrences)."
            )
        else
            None)

let private checkSemantic kind id validateFn model =
    match validateFn model with
    | Ok() -> []
    | Error se ->
        [
            CatalogValidationError.create ArsIdentifiers.Rules.semanticInvariant.Id kind id None (sprintf "%A" se)
        ]

let private checkItemAttrErrors (vi: ValidatedItem) =
    let id = ItemId.value vi.Item.ItemIdentifier

    [
        if vi.StandardCogs < 0m then
            yield
                CatalogValidationError.create
                    ArsIdentifiers.Rules.semanticInvariant.Id
                    "Item"
                    id
                    (Some "StandardCogs")
                    "StandardCogs cannot be negative."
        if vi.ListPrice < 0m then
            yield
                CatalogValidationError.create
                    ArsIdentifiers.Rules.semanticInvariant.Id
                    "Item"
                    id
                    (Some "ListPrice")
                    "ListPrice cannot be negative."
        if vi.ShelfLifeDays < 0 then
            yield
                CatalogValidationError.create
                    ArsIdentifiers.Rules.semanticInvariant.Id
                    "Item"
                    id
                    (Some "ShelfLifeDays")
                    "ShelfLifeDays cannot be negative."
    ]

/// BR-M-001..005, BR-M-007, PO-M-001: Validates typed CatalogData in a single pure pass.
/// Produces either a private-constructor ValidatedCatalog (+ non-fatal warnings) or every error found.
let validateCatalog
    (policy: CatalogValidationPolicy)
    (d: CatalogData)
    : Result<CatalogValidationOutput, CatalogValidationError list> =
    let toStateMap idFn stateFn items = items |> List.map(fun x -> idFn x, stateFn x) |> Map.ofList

    let tzSet = d.TimeZones |> List.map(fun x -> TimeZoneId.value x.TimeZoneIdentifier) |> Set.ofList

    let uomStates =
        toStateMap
            (fun (x: UnitOfMeasure) -> UnitOfMeasureId.value x.UnitIdentifier)
            (fun x -> x.AdoptionState)
            d.UnitOfMeasures

    let vocabStates =
        toStateMap
            (fun (x: VocabularyEntry) -> VocabularyEntryId.value x.EntryIdentifier)
            (fun x -> x.LifecycleState)
            d.VocabularyEntries

    let calStates =
        toStateMap (fun (x: Calendar) -> CalendarId.value x.CalendarIdentifier) (fun x -> x.AdoptionState) d.Calendars

    let itemStates =
        toStateMap
            (fun (x: ValidatedItem) -> ItemId.value x.Item.ItemIdentifier)
            (fun x -> x.Item.LifecycleState)
            d.Items

    let locStates =
        toStateMap (fun (x: Location) -> LocationId.value x.LocationIdentifier) (fun x -> x.LifecycleState) d.Locations

    let rgStates =
        toStateMap
            (fun (x: ResourceGroup) -> ResourceGroupId.value x.ResourceGroupIdentifier)
            (fun x -> x.LifecycleState)
            d.ResourceGroups

    let srStates =
        toStateMap
            (fun (x: StandardResource) -> StandardResourceId.value x.StandardResourceIdentifier)
            (fun x -> x.LifecycleState)
            d.StandardResources

    let laneStates =
        toStateMap
            (fun (x: TransportationLane) -> TransportationLaneId.value x.LaneIdentifier)
            (fun x -> x.LifecycleState)
            d.TransportationLanes

    let checkRef isActive kind id field targetKind targetId (states: Map<string, 'S>) isRetired isDeprecated =
        match Map.tryFind targetId states with
        | None ->
            [
                CatalogValidationError.create
                    ArsIdentifiers.Rules.referentialIntegrity.Id
                    kind
                    id
                    (Some field)
                    $"References unknown {targetKind} '{targetId}'."
            ],
            []
        | Some st when isActive && policy.RejectRetiredReferencesFromActive && isRetired st ->
            [
                CatalogValidationError.create
                    ArsIdentifiers.Rules.referentialIntegrity.Id
                    kind
                    id
                    (Some field)
                    $"Active {kind} references retired/closed {targetKind} '{targetId}' (PO-M-001)."
            ],
            []
        | Some st when isActive && policy.WarnOnDeprecatedReferences && isDeprecated st ->
            [],
            [
                CatalogWarning.create
                    ArsIdentifiers.Policies.catalogValidationStrictness.Id
                    kind
                    id
                    (Some field)
                    $"Active {kind} references deprecated/superseded {targetKind} '{targetId}'."
            ]
        | Some _ -> [], []

    let checkTz kind id field tzId =
        if Set.contains tzId tzSet then
            [], []
        else
            [
                CatalogValidationError.create
                    ArsIdentifiers.Rules.referentialIntegrity.Id
                    kind
                    id
                    (Some field)
                    $"References unknown TimeZone '{tzId}'."
            ],
            []

    let never _ = false

    let chkUom act k id f t =
        checkRef act k id f "UnitOfMeasure" t uomStates ((=) AdoptionState.Retired) ((=) AdoptionState.Deprecated)

    let chkVoc act k id f t =
        checkRef
            act
            k
            id
            f
            "VocabularyEntry"
            t
            vocabStates
            ((=) GovernedCatalogState.Retired)
            ((=) GovernedCatalogState.Deprecated)

    let chkCal act k id f t =
        checkRef
            act
            k
            id
            f
            "Calendar"
            t
            calStates
            ((=) CalendarAdoptionState.Retired)
            ((=) CalendarAdoptionState.Superseded)

    let chkItem act k id f t = checkRef act k id f "Item" t itemStates ((=) ReferenceLifecycleState.Retired) never
    let chkLoc act k id f t = checkRef act k id f "Location" t locStates ((=) LocationLifecycleState.Closed) never
    let chkRg act k id f t = checkRef act k id f "ResourceGroup" t rgStates ((=) ReferenceLifecycleState.Retired) never

    let chkSr act k id f t =
        checkRef act k id f "StandardResource" t srStates ((=) ReferenceLifecycleState.Retired) never

    let chkLane act k id f t =
        checkRef act k id f "TransportationLane" t laneStates ((=) ReferenceLifecycleState.Retired) never

    let chkCap act k id prefix (c: Capacity) =
        [
            chkUom
                act
                k
                id
                $"{prefix}.UnitOfMeasureId"
                (UnitOfMeasureId.value(Quantity.unitOfMeasure(Capacity.outputQuantity c)))
            chkVoc act k id $"{prefix}.CapacityMeasureId" (VocabularyEntryId.value(Capacity.measure c))
        ]

    let duplicateErrors =
        [
            yield!
                findDuplicatesBy
                    "UnitOfMeasure"
                    (fun (x: UnitOfMeasure) -> UnitOfMeasureId.value x.UnitIdentifier)
                    d.UnitOfMeasures
            yield! findDuplicatesBy "TimeZone" (fun (x: TimeZone) -> TimeZoneId.value x.TimeZoneIdentifier) d.TimeZones
            yield!
                findDuplicatesBy
                    "VocabularyEntry"
                    (fun (x: VocabularyEntry) -> VocabularyEntryId.value x.EntryIdentifier)
                    d.VocabularyEntries
            yield! findDuplicatesBy "Calendar" (fun (x: Calendar) -> CalendarId.value x.CalendarIdentifier) d.Calendars
            yield!
                findDuplicatesBy
                    "PlanningPeriod"
                    (fun (x: PlanningPeriod) -> PlanningPeriodId.value x.PlanningPeriodIdentifier)
                    d.PlanningPeriods
            yield! findDuplicatesBy "Item" (fun (x: ValidatedItem) -> ItemId.value x.Item.ItemIdentifier) d.Items
            yield! findDuplicatesBy "Location" (fun (x: Location) -> LocationId.value x.LocationIdentifier) d.Locations
            yield! findDuplicatesBy "Customer" (fun (x: Customer) -> CustomerId.value x.Id) d.Customers
            yield! findDuplicatesBy "Supplier" (fun (x: Supplier) -> SupplierId.value x.SupplierIdentifier) d.Suppliers
            yield!
                findDuplicatesBy
                    "ResourceGroup"
                    (fun (x: ResourceGroup) -> ResourceGroupId.value x.ResourceGroupIdentifier)
                    d.ResourceGroups
            yield!
                findDuplicatesBy
                    "StandardResource"
                    (fun (x: StandardResource) -> StandardResourceId.value x.StandardResourceIdentifier)
                    d.StandardResources
            yield!
                findDuplicatesBy
                    "PhysicalResource"
                    (fun (x: PhysicalResource) -> PhysicalResourceId.value x.PhysicalResourceIdentifier)
                    d.Resources
            yield!
                findDuplicatesBy
                    "TransportationLane"
                    (fun (x: TransportationLane) -> TransportationLaneId.value x.LaneIdentifier)
                    d.TransportationLanes
            yield! findDuplicatesBy "Network" (fun (x: Network) -> NetworkId.value x.NetworkIdentifier) d.Networks
            yield!
                findDuplicatesBy
                    "PlanningScope"
                    (fun (x: PlanningScope) -> PlanningScopeId.value x.PlanningScopeIdentifier)
                    d.PlanningScopes
            yield!
                findDuplicatesBy
                    "BillOfMaterials"
                    (fun (x: BillOfMaterials) -> BomVersionId.value x.BomVersionIdentifier)
                    d.Boms
            for b in d.Boms do
                yield!
                    findDuplicatesBy
                        $"BomLine in '{BomVersionId.value b.BomVersionIdentifier}'"
                        (fun (l: BomLine) -> LineIdentifier.value l.LineIdentifier)
                        b.Lines
        ]

    let semanticErrors =
        [
            for u in d.UnitOfMeasures do
                yield! checkSemantic "UnitOfMeasure" (UnitOfMeasureId.value u.UnitIdentifier) UnitOfMeasure.validate u
            for t in d.TimeZones do
                yield! checkSemantic "TimeZone" (TimeZoneId.value t.TimeZoneIdentifier) TimeZone.validate t
            for v in d.VocabularyEntries do
                yield!
                    checkSemantic
                        "VocabularyEntry"
                        (VocabularyEntryId.value v.EntryIdentifier)
                        VocabularyEntry.validate
                        v
            for c in d.Calendars do
                yield! checkSemantic "Calendar" (CalendarId.value c.CalendarIdentifier) Calendar.validate c
            for p in d.PlanningPeriods do
                yield!
                    checkSemantic
                        "PlanningPeriod"
                        (PlanningPeriodId.value p.PlanningPeriodIdentifier)
                        PlanningPeriod.validate
                        p
            for vi in d.Items do
                yield! checkItemAttrErrors vi
                yield! checkSemantic "Item" (ItemId.value vi.Item.ItemIdentifier) Item.validate vi.Item
            for l in d.Locations do
                yield! checkSemantic "Location" (LocationId.value l.LocationIdentifier) Location.validate l
            for c in d.Customers do
                yield! checkSemantic "Customer" (CustomerId.value c.Id) Customer.validate c
            for s in d.Suppliers do
                yield! checkSemantic "Supplier" (SupplierId.value s.SupplierIdentifier) Supplier.validate s
            for rg in d.ResourceGroups do
                yield!
                    checkSemantic
                        "ResourceGroup"
                        (ResourceGroupId.value rg.ResourceGroupIdentifier)
                        ResourceGroup.validate
                        rg
            for sr in d.StandardResources do
                yield!
                    checkSemantic
                        "StandardResource"
                        (StandardResourceId.value sr.StandardResourceIdentifier)
                        StandardResource.validate
                        sr
            for r in d.Resources do
                yield!
                    checkSemantic
                        "PhysicalResource"
                        (PhysicalResourceId.value r.PhysicalResourceIdentifier)
                        PhysicalResource.validate
                        r
            for ln in d.TransportationLanes do
                yield!
                    checkSemantic
                        "TransportationLane"
                        (TransportationLaneId.value ln.LaneIdentifier)
                        TransportationLane.validate
                        ln
            for n in d.Networks do
                yield! checkSemantic "Network" (NetworkId.value n.NetworkIdentifier) Network.validate n
            for ps in d.PlanningScopes do
                yield!
                    checkSemantic
                        "PlanningScope"
                        (PlanningScopeId.value ps.PlanningScopeIdentifier)
                        PlanningScope.validate
                        ps
            for b in d.Boms do
                yield!
                    checkSemantic
                        "BillOfMaterials"
                        (BomVersionId.value b.BomVersionIdentifier)
                        BillOfMaterials.validate
                        b
        ]

    let refPairs =
        [
            for c in d.Calendars do
                yield
                    checkTz
                        "Calendar"
                        (CalendarId.value c.CalendarIdentifier)
                        "TimeZoneId"
                        (TimeZoneId.value c.TimeZone)
            for l in d.Locations do
                yield
                    checkTz
                        "Location"
                        (LocationId.value l.LocationIdentifier)
                        "TimeZoneId"
                        (TimeZoneId.value l.TimeZone)
            for vi in d.Items do
                let i = vi.Item
                let act, id = i.LifecycleState = ReferenceLifecycleState.Active, ItemId.value i.ItemIdentifier
                yield chkUom act "Item" id "UnitOfMeasureId" (UnitOfMeasureId.value i.UnitOfMeasure)

                match i.ItemType with
                | Some t -> yield chkVoc act "Item" id "ItemType" (VocabularyEntryId.value t)
                | None -> ()

                for role in i.ItemRoles do
                    yield chkVoc act "Item" id "ItemRoles" (VocabularyEntryId.value role)
            for rg in d.ResourceGroups do
                let act, id =
                    rg.LifecycleState = ReferenceLifecycleState.Active, ResourceGroupId.value rg.ResourceGroupIdentifier

                yield chkVoc act "ResourceGroup" id "ResourceGroupTypeId" (VocabularyEntryId.value rg.ResourceGroupType)
                yield chkCal act "ResourceGroup" id "CalendarId" (CalendarId.value rg.Calendar)
            for sr in d.StandardResources do
                let act, id =
                    sr.LifecycleState = ReferenceLifecycleState.Active,
                    StandardResourceId.value sr.StandardResourceIdentifier

                yield chkVoc act "StandardResource" id "ResourceTypeId" (VocabularyEntryId.value sr.ResourceType)
                yield chkCal act "StandardResource" id "CalendarId" (CalendarId.value sr.Calendar)
                yield! chkCap act "StandardResource" id "ReferenceCapacity" sr.ReferenceCapacity
            for r in d.Resources do
                let act, id =
                    r.LifecycleState = ReferenceLifecycleState.Active,
                    PhysicalResourceId.value r.PhysicalResourceIdentifier

                yield chkLoc act "PhysicalResource" id "LocationId" (LocationId.value r.Location)
                yield chkCal act "PhysicalResource" id "CalendarId" (CalendarId.value r.Calendar)

                match r.ResourceGroup with
                | Some g -> yield chkRg act "PhysicalResource" id "ResourceGroupId" (ResourceGroupId.value g)
                | None -> ()

                match r.StandardResource with
                | Some s -> yield chkSr act "PhysicalResource" id "StandardResourceId" (StandardResourceId.value s)
                | None -> ()

                yield! chkCap act "PhysicalResource" id "AssignedCapacity" r.AssignedCapacity
            for ln in d.TransportationLanes do
                let act, id =
                    ln.LifecycleState = ReferenceLifecycleState.Active, TransportationLaneId.value ln.LaneIdentifier

                yield chkLoc act "TransportationLane" id "OriginLocationId" (LocationId.value ln.Origin)
                yield chkLoc act "TransportationLane" id "DestinationLocationId" (LocationId.value ln.Destination)
            for n in d.Networks do
                let act, id = n.LifecycleState = ReferenceLifecycleState.Active, NetworkId.value n.NetworkIdentifier

                for l in n.ParticipatingLocations do
                    yield chkLoc act "Network" id "ParticipatingLocationIds" (LocationId.value l)

                for ln in n.TransportationLanes do
                    yield chkLane act "Network" id "TransportationLaneIds" (TransportationLaneId.value ln)
            for b in d.Boms do
                let actOrDraft =
                    b.LifecycleState = BomLifecycleState.Active || b.LifecycleState = BomLifecycleState.Draft

                let id = BomVersionId.value b.BomVersionIdentifier
                yield chkItem actOrDraft "BillOfMaterials" id "ParentItemId" (ItemId.value b.ParentItem)

                for l in b.Lines do
                    yield
                        chkItem
                            actOrDraft
                            "BillOfMaterials"
                            id
                            $"Lines[{LineIdentifier.value l.LineIdentifier}].ComponentItemId"
                            (ItemId.value l.ComponentItem)
        ]

    let refErrors = refPairs |> List.collect fst
    let warnings = refPairs |> List.collect snd

    let sourceErrors =
        findDuplicatesBy "DataSource" (fun (ds: ValidatedDataSource) -> ds.SourceSystemId) d.DataSources
        @ (d.DataSources
           |> List.collect(fun ds ->
               [
                   if String.IsNullOrWhiteSpace ds.SourceSystemId then
                       yield
                           CatalogValidationError.create
                               ArsIdentifiers.Rules.sourceReliabilityRange.Id
                               "DataSource"
                               ds.SourceSystemId
                               (Some "SourceSystemId")
                               "DataSource identifier cannot be empty."
                   if String.IsNullOrWhiteSpace ds.Provenance then
                       yield
                           CatalogValidationError.create
                               ArsIdentifiers.Rules.sourceReliabilityRange.Id
                               "DataSource"
                               ds.SourceSystemId
                               (Some "Provenance")
                               $"DataSource '{ds.SourceSystemId}' provenance cannot be empty (PO-M-001)."
                   if ds.Reliability < 0m || ds.Reliability > 1m then
                       yield
                           CatalogValidationError.create
                               ArsIdentifiers.Rules.sourceReliabilityRange.Id
                               "DataSource"
                               ds.SourceSystemId
                               (Some "Reliability")
                               $"DataSource '{ds.SourceSystemId}' reliability {ds.Reliability} must be in [0, 1]."
               ]))

    let cycleErrors = Algorithms.detectBomCycles d.Boms
    let allErrors = duplicateErrors @ semanticErrors @ refErrors @ sourceErrors @ cycleErrors

    if List.isEmpty allErrors then
        Ok
            {
                Catalog = ValidatedCatalog.createUnsafe d
                Warnings = warnings
            }
    else
        Error allErrors
