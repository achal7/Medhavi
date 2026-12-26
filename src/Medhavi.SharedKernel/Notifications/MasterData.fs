namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.Contracts.SemanticModel
open Medhavi.SemanticModel

/// BN-M-001 v3: Master Data Catalog Snapshot Published Notification (CA-M-003, EV-M-005).
/// Carries the canonical Medhavi.Contracts.SemanticModel.MasterDataCatalog
/// (Tier 1 + Tier 2 structural entities, Item ERP ref attributes, and CA-M-004 trust registry).
type MasterDataCatalogPublishedNotification =
    {
        CatalogVersion: int
        ContentFingerprint: string
        PublishedAt: Timestamp
        Catalog: MasterDataCatalog
    }

/// ARS §14 contract registry for MasterData-owned Business Notifications (O2 ratified, v3 unified Contracts.SemanticModel).
module MasterDataNotificationContracts =
    let catalogPublished: NotificationContract =
        {
            NotificationId = "BN-M-001"
            ReferencedEventIds = [ "EV-M-005" ]
            OwnerCapabilityId = "CA-M-003"
            SchemaVersion = 3
            Delivery = AtLeastOnce
            Ordering = PerEntity
            Timeliness = NearRealTime
        }
