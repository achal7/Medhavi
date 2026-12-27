namespace Medhavi.SharedKernel.BusinessNotifications

open System
open Medhavi.SemanticModel

/// Single item-location quantity line carried on InventoryAllocationSnapshot.
type InventoryAllocationLine =
    {
        Item: ItemId
        Location: LocationId
        Quantity: Quantity
    }

/// Snapshot of active committed/reserved inventory quantities for one Promise aggregate instance.
/// Published on category-InventoryAllocationSnapshot whenever OrderCommitment (SE-P-010) or
/// TemporaryReservation (SE-P-030) transitions lifecycle state; empty Lines clears prior allocation.
/// Prevents double-counting: only Committed/Revised commitments and Active holds carry non-empty Lines.
type InventoryAllocationSnapshot =
    {
        SourceKind: string
        SourceId: string
        OccurrenceNumber: int64
        EventTimestamp: DateTimeOffset
        Lines: InventoryAllocationLine list
    }

/// Stream contract constants for InventoryAllocationSnapshot (not a BN-P-* notification ID).
module InventoryAllocationSnapshotContract =
    let eventType = "InventoryAllocationSnapshot"
    let streamName = "category-InventoryAllocationSnapshot"
    let schemaVersion = 1
    let sourceOrderCommitment = "OrderCommitment"
    let sourceTemporaryReservation = "TemporaryReservation"
