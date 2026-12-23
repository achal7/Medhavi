namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// Tier 1 UnitOfMeasure snapshot carried inside BN-M-001 v2 (SE-C-032).
type MasterDataUoMSnapshot =
    {
        UnitId: string
        UnitName: string
        UnitClassification: string
        AdoptionState: string
    }

/// Tier 1 TimeZone snapshot carried inside BN-M-001 v2 (SE-C-031).
type MasterDataTimeZoneSnapshot =
    {
        TimeZoneId: string
        DisplayName: string
        UtcOffset: string
    }

/// Tier 1 Enterprise Governed Vocabulary entry snapshot carried inside BN-M-001 v2 (SE-C-037).
type MasterDataVocabularyEntrySnapshot =
    {
        CategoryId: string
        EntryId: string
        EntryName: string
        LifecycleState: string
    }

/// Tier 1 Calendar snapshot carried inside BN-M-001 v2 (SE-C-033).
type MasterDataCalendarSnapshot =
    {
        CalendarId: string
        CalendarName: string
        TimeZoneId: string
        CalendarDefinitionReference: string
        VersionNumber: int
        AdoptionState: string
    }

/// Tier 1 PlanningPeriod snapshot carried inside BN-M-001 v2 (SE-C-034).
type MasterDataPlanningPeriodSnapshot =
    {
        PlanningPeriodId: string
        DisplayName: string
        AdoptionState: string
    }

/// Tier 2 structural Item snapshot (SE-C-001) + ratified ERP reference baselines (StandardCogs, ListPrice, ShelfLifeDays).
type MasterDataItemSnapshot =
    {
        ItemId: string
        ItemName: string
        UnitOfMeasureId: string
        LifecycleState: string
        StandardCogs: decimal
        ListPrice: decimal
        ShelfLifeDays: int
    }

/// Tier 2 structural Location snapshot (SE-C-002).
type MasterDataLocationSnapshot =
    {
        LocationId: string
        LocationName: string
        LocationType: string
        TimeZoneId: string
        LifecycleState: string
    }

/// Tier 2 structural Customer snapshot (SE-C-003).
type MasterDataCustomerSnapshot =
    {
        CustomerId: string
        CustomerName: string
        CustomerClass: string
        LifecycleState: string
    }

/// Tier 2 structural Supplier snapshot (SE-C-004).
type MasterDataSupplierSnapshot =
    {
        SupplierId: string
        SupplierName: string
        LifecycleState: string
    }

/// Tier 2 structural ResourceGroup snapshot (SE-C-005).
type MasterDataResourceGroupSnapshot =
    {
        ResourceGroupId: string
        ResourceGroupName: string
        ResourceGroupTypeId: string
        CalendarId: string
        LifecycleState: string
    }

/// Tier 2 structural Capacity reference embedded in Standard/Physical resources.
type MasterDataCapacityRefSnapshot =
    {
        CapacityMeasureId: string
        OutputQuantity: decimal
        UnitOfMeasureId: string
        TimePeriodMinutes: decimal
    }

/// Tier 2 structural StandardResource snapshot (SE-C-006).
type MasterDataStandardResourceSnapshot =
    {
        StandardResourceId: string
        StandardResourceName: string
        CapabilityDescription: string
        ResourceTypeId: string
        ReferenceCapacity: MasterDataCapacityRefSnapshot
        CalendarId: string
        LifecycleState: string
    }

/// Tier 2 structural PhysicalResource snapshot (SE-C-007).
type MasterDataPhysicalResourceSnapshot =
    {
        ResourceId: string
        ResourceName: string
        LocationId: string
        ResourceGroupId: string option
        StandardResourceId: string option
        CalendarId: string
        AssignedCapacity: MasterDataCapacityRefSnapshot
        LifecycleState: string
    }

/// Tier 2 structural TransportationLane snapshot (SE-C-008). Operational transit/cost/capacity live in BC Tier 3 files.
type MasterDataLaneSnapshot =
    {
        LaneId: string
        LaneName: string option
        Origin: string
        Destination: string
        LifecycleState: string
    }

/// Tier 2 structural Network snapshot (SE-C-009).
type MasterDataNetworkSnapshot =
    {
        NetworkId: string
        NetworkName: string
        ParticipatingLocations: string list
        TransportationLanes: string list
        LifecycleState: string
    }

/// Tier 2 structural PlanningScope snapshot (SE-C-010).
type MasterDataPlanningScopeSnapshot =
    {
        PlanningScopeId: string
        ScopeName: string
        BoundaryStatement: string option
        LifecycleState: string
    }

/// Tier 2 structural BillOfMaterials line snapshot (SE-C-018). ScrapFactor & lead times live in BC Tier 3 files.
type MasterDataBomLineSnapshot =
    {
        LineId: string
        SequenceNumber: int option
        ComponentItem: string
        QuantityPerParent: decimal
    }

/// Tier 2 structural BillOfMaterials version snapshot (SE-C-018).
type MasterDataBomSnapshot =
    {
        BomVersionId: string
        ParentItem: string
        VersionNumber: int
        EffectiveDate: Timestamp option
        EndDate: Timestamp option
        Lines: MasterDataBomLineSnapshot list
        LifecycleState: string
    }

/// BN-M-001 v2: Master Data Catalog Snapshot Published Notification (CA-M-003, EV-M-005).
/// Strictly Tier 1 + Tier 2 structural entities (plus ratified ERP ref attributes on Item) + CA-M-004 trust registry.
type MasterDataCatalogPublishedNotification =
    {
        CatalogVersion: int
        ContentFingerprint: string
        PublishedAt: Timestamp
        UnitOfMeasures: MasterDataUoMSnapshot list
        TimeZones: MasterDataTimeZoneSnapshot list
        VocabularyEntries: MasterDataVocabularyEntrySnapshot list
        Calendars: MasterDataCalendarSnapshot list
        PlanningPeriods: MasterDataPlanningPeriodSnapshot list
        Items: MasterDataItemSnapshot list
        Locations: MasterDataLocationSnapshot list
        Customers: MasterDataCustomerSnapshot list
        Suppliers: MasterDataSupplierSnapshot list
        ResourceGroups: MasterDataResourceGroupSnapshot list
        StandardResources: MasterDataStandardResourceSnapshot list
        Resources: MasterDataPhysicalResourceSnapshot list
        Lanes: MasterDataLaneSnapshot list
        Networks: MasterDataNetworkSnapshot list
        PlanningScopes: MasterDataPlanningScopeSnapshot list
        Boms: MasterDataBomSnapshot list
        SourceReliabilities: Map<string, decimal>
    }

/// ARS §14 contract registry for MasterData-owned Business Notifications (O2 ratified, v2 SemanticModel-aligned).
module MasterDataNotificationContracts =
    let catalogPublished: NotificationContract =
        {
            NotificationId = "BN-M-001"
            ReferencedEventIds = [ "EV-M-005" ]
            OwnerCapabilityId = "CA-M-003"
            SchemaVersion = 2
            Delivery = AtLeastOnce
            Ordering = PerEntity
            Timeliness = NearRealTime
        }
