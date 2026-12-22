namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// Structural Item reference attribute snapshot carried inside BN-M-001 (O2 ratified 2026-12-22).
type MasterDataItemSnapshot =
    { ItemId: string
      StandardCogs: decimal
      ListPrice: decimal
      ShelfLifeDays: int }

/// Bill-of-Materials edge snapshot carried inside BN-M-001 (O2 ratified 2026-12-22).
type MasterDataBomEdgeSnapshot =
    { ParentItem: string
      ComponentItem: string
      UsageQuantity: decimal
      ScrapFactor: decimal }

/// Transportation lane snapshot carried inside BN-M-001 (O2 ratified 2026-12-22).
type MasterDataLaneSnapshot =
    { LaneId: string
      Origin: string
      Destination: string
      TransitLeadTimeDays: int
      TransitTimeHours: decimal }

/// BN-M-001: Master Data Catalog Snapshot Published Notification (CA-M-003, EV-M-005).
/// Consumed by Core, Demand, Supply, and Promise to maintain autonomous local replicated read models.
type MasterDataCatalogPublishedNotification =
    { CatalogVersion: int
      ContentFingerprint: string
      PublishedAt: Timestamp
      Items: MasterDataItemSnapshot list
      Boms: MasterDataBomEdgeSnapshot list
      Locations: string list
      Resources: string list
      Suppliers: string list
      Customers: string list
      PlanningScopes: string list
      Lanes: MasterDataLaneSnapshot list
      SourceReliabilities: Map<string, decimal> }

/// ARS §14 contract registry for MasterData-owned Business Notifications (O2 ratified).
module MasterDataNotificationContracts =
    let catalogPublished: NotificationContract =
        { NotificationId = "BN-M-001"
          ReferencedEventIds = [ "EV-M-005" ]
          OwnerCapabilityId = "CA-M-003"
          SchemaVersion = 1
          Delivery = AtLeastOnce
          Ordering = PerEntity
          Timeliness = NearRealTime }
