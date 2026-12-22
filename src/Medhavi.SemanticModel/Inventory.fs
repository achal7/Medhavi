namespace Medhavi.SemanticModel

type BatchIdentifier = private BatchIdentifier of string

module BatchIdentifier =
    let create (id: string) = Invariants.createStringId BatchIdentifier "BatchIdentifier" id
    let value (BatchIdentifier id) = id

/// Inventory is identified by Item + Location + Batch Identifier.
/// This is a composite identity, not a surrogate ID.
type InventoryId =
    { Item: ItemId
      Location: LocationId
      Batch: BatchIdentifier }

module InventoryId =
    let create
        (item: ItemId)
        (location: LocationId)
        (batch: BatchIdentifier)
        : Result<InventoryId, SemanticValidationError> =

        if System.String.IsNullOrWhiteSpace(BatchIdentifier.value batch) then
            Error(InvalidCompositeIdentity "InventoryIdentity requires a non-empty BatchIdentifier.")
        else
            Ok
                { Item = item
                  Location = location
                  Batch = batch }

    let item (identity: InventoryId) = identity.Item
    let location (identity: InventoryId) = identity.Location
    let batch (identity: InventoryId) = identity.Batch

    let parse (identityRef: string) =
        let parts = identityRef.Split('-')

        if parts.Length <> 3 then
            Error(InvalidCompositeIdentity "InventoryIdentity requires a non-empty BatchIdentifier.")
        else
            ItemId.create parts.[0]
            |> Result.bind(fun item ->
                LocationId.create parts.[1]
                |> Result.bind(fun location ->
                    BatchIdentifier.create parts.[2] |> Result.bind(fun batch -> create item location batch)))

    let toString (inventoryIdentity: InventoryId) =
        sprintf
            "%s-%s-%s"
            (inventoryIdentity.Item |> ItemId.value)
            (inventoryIdentity.Location |> LocationId.value)
            (inventoryIdentity.Batch |> BatchIdentifier.value)

/// SE-C-015 Inventory
type Inventory =
    { Identity: InventoryId
      OnHandQuantity: Quantity
      ObservationTime: Timestamp }

module Inventory =
    let validate (inventory: Inventory) : Result<unit, SemanticValidationError> =
        Invariants.firstError
            [ Invariants.nonEmptyIdentifier "InventoryIdentity.Batch" (BatchIdentifier.value inventory.Identity.Batch)
              Quantity.nonNegativeQuantity "Inventory.OnHandQuantity" inventory.OnHandQuantity ]
