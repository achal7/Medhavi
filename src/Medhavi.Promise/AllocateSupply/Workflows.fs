/// CA-P-002 Allocate Supply and Manage Priority Workflows.
/// Single-writer AllocationPool quota owner in Promise; emits BN-P-006/BN-P-007 after EV-P-010/011,
/// and reacts to BN-S-020 physical inventory position deterioration by raising BN-P-016 compensation alerts.
/// Traces to: BW-P-004, BW-P-005, BN-P-005, BN-P-006, BN-P-007, BN-P-016
module Medhavi.Promise.AllocateSupply.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Contracts.Promise
open Medhavi.Promise
open Medhavi.Promise.ArsIdentifiers
open Medhavi.Promise.AllocateSupply.AllocationPool.Model
open Capabilities

type AllocateSupplyWorkflowDependencies =
    {
        PoolCodec: Codec<AllocationPoolDto>
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
        DispatchEnvelope: Envelope -> Task<unit>
        Apis: AllocateSupplyApis
        GetAllPools: unit -> Task<AllocationPoolDto list>
        DefaultScopeId: string
    }

/// Local ACL read model shape for incoming Supply BN-S-020 notification (zero Medhavi.Contracts.Supply dependency).
type private IncomingInventoryPositionChanged =
    {
        ItemId: string
        LocationId: string
        HealthStatus: string
        RiskLevel: string
        CoverageStatus: string
        ChangeTimestamp: DateTimeOffset
        ReasonCode: string
    }

type private ShortfallCompensationAlert =
    {
        PoolId: string
        ItemId: string
        LocationId: string
        TotalConsumedQuantity: decimal
        TotalPlannedSupply: decimal
        SupplyHealthStatus: string
        SupplyCoverageStatus: string
        SupplyRiskLevel: string
        DetectedAt: DateTimeOffset
        Reason: string
    }

let dispatchNotification
    (dispatch: Envelope -> Task<unit>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err -> Infrastructure(Serialization(sprintf "Notification encoding failed: %A" err)))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "P", aggregateType, aggregateId, 1L, capabilityId, json)

        do!
            dispatch env
            |> TaskResult.ofTaskValue
            |> TaskResult.mapError(fun ex -> Infrastructure(EventStore(sprintf "Notification dispatch failed: %A" ex)))
    }

let private requireDispatch (label: string) (res: TaskResult<unit, ApplicationError>) : Task<unit> =
    task {
        match! res with
        | Ok() -> return ()
        | Error err ->
            return raise(InvalidOperationException($"[Promise.AllocateSupply] {label} failed: {err.Message}"))
    }

let createAllocationWorkflow
    (deps: AllocateSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    task {
        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                if
                    envelope.EventType = ArsIdentifiers.EnterpriseEvents.allocationQuotaConsumed.Id
                    || envelope.EventType = ArsIdentifiers.EnterpriseEvents.allocationBucketsRebalanced.Id
                then
                    match Medhavi.Foundation.Codec.json<AllocationPoolEvent>.Decode envelope.DataJson with
                    | Ok(AllocationQuotaConsumed(poolId, bucketId, orderLineId, consumedQty, remainingQty, _)) ->
                        if Quantity.value remainingQty <= 0m then
                            let payload =
                                {|
                                    PoolId = AllocationPoolId.value poolId
                                    BucketId = AllocationBucketId.value bucketId
                                    OrderLineId = OrderLineId.value orderLineId
                                    ConsumedQuantity = Quantity.value consumedQty
                                    RemainingQuantity = Quantity.value remainingQty
                                    OccurredAt = envelope.CreatedUtc
                                |}

                            do!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.allocationQuotaDepleted.Id
                                    ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                                    ArsIdentifiers.SemanticObjects.allocationPool.Id
                                    (AllocationPoolId.value poolId)
                                    payload
                                |> requireDispatch "BN-P-006 dispatch"
                    | Ok(AllocationBucketsRebalanced(srcPool, srcBucket, tgtPool, tgtBucket, transferQty, reason, _)) ->
                        let payload =
                            {|
                                SourcePoolId = AllocationPoolId.value srcPool
                                SourceBucketId = AllocationBucketId.value srcBucket
                                TargetPoolId = tgtPool |> Option.map AllocationPoolId.value
                                TargetBucketId = tgtBucket |> Option.map AllocationBucketId.value
                                TransferQuantity = Quantity.value transferQty
                                Reason = reason
                                OccurredAt = envelope.CreatedUtc
                            |}

                        do!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.allocationRebalanced.Id
                                ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                                ArsIdentifiers.SemanticObjects.allocationPool.Id
                                (AllocationPoolId.value srcPool)
                                payload
                            |> requireDispatch "BN-P-007 dispatch"
                    | Ok _ -> ()
                    | Error err ->
                        return
                            raise(
                                InvalidOperationException(
                                    $"[Promise.AllocateSupply] Event decode failed for '{envelope.EventId}': {err}"
                                )
                            )
            }

        let filter =
            [
                ArsIdentifiers.EnterpriseEvents.allocationBucketInitialized.Id
                ArsIdentifiers.EnterpriseEvents.allocationQuotaConsumed.Id
                ArsIdentifiers.EnterpriseEvents.allocationBucketsRebalanced.Id
            ]
            |> EnvelopeFilter.EventTypes

        try
            let! sub = deps.Subscribe filter processEnvelope ct
            return Ok sub
        with ex ->
            return Error(Infrastructure(EventStore($"Failed to subscribe allocation workflow: {ex.Message}")))
    }

/// A4 Option 1 Compensation Consumer: subscribes to Supply BN-S-020 (inventoryPositionAssessmentChanged).
/// When Supply signals shortage/critical coverage on an (Item, Location) carrying active AllocationPools,
/// emits BN-P-016 (promiseExceptionDetected) referencing each affected pool so re-promise/rebalance executes explicitly.
/// NOTE: Quantitative auto-drawdown requires adding numeric AvailableQuantity to BN-S-020 in Supply.
let createInventoryShortfallWorkflow
    (deps: AllocateSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    task {
        let isDeteriorated (s: string) =
            let n = s.Trim().ToLowerInvariant()

            n.Contains "shortage"
            || n.Contains "critical"
            || n.Contains "deficit"
            || n.Contains "stockout"
            || n.Contains "understock"
            || n.Contains "high"

        let processEnvelope (envelope: Envelope) : Task<unit> =
            task {
                match Medhavi.Foundation.Codec.json<IncomingInventoryPositionChanged>.Decode envelope.DataJson with
                | Ok notif ->
                    if
                        isDeteriorated notif.HealthStatus
                        || isDeteriorated notif.CoverageStatus
                        || isDeteriorated notif.RiskLevel
                    then
                        let! pools = deps.GetAllPools()

                        let affected =
                            pools
                            |> List.filter(fun p ->
                                p.Item = notif.ItemId && p.Location = notif.LocationId && p.LifecycleState <> "Closed")

                        for pool in affected do
                            let consumed = pool.Buckets |> List.sumBy(fun b -> b.ConsumedQuantity)

                            let alert: ShortfallCompensationAlert =
                                {
                                    PoolId = pool.PoolId
                                    ItemId = pool.Item
                                    LocationId = pool.Location
                                    TotalConsumedQuantity = consumed
                                    TotalPlannedSupply = pool.TotalPlannedSupply
                                    SupplyHealthStatus = notif.HealthStatus
                                    SupplyCoverageStatus = notif.CoverageStatus
                                    SupplyRiskLevel = notif.RiskLevel
                                    DetectedAt = notif.ChangeTimestamp
                                    Reason =
                                        "Supply BN-S-020 reported deteriorated inventory position affecting active AllocationPool"
                                }

                            do!
                                dispatchNotification
                                    deps.DispatchEnvelope
                                    ArsIdentifiers.BusinessNotifications.promiseExceptionDetected.Id
                                    ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                                    ArsIdentifiers.SemanticObjects.allocationPool.Id
                                    pool.PoolId
                                    alert
                                |> requireDispatch "BN-P-016 shortfall compensation dispatch"
                | Error err ->
                    return
                        raise(
                            InvalidOperationException(
                                $"[Promise.AllocateSupply] BN-S-020 decode failed for '{envelope.EventId}': {err}"
                            )
                        )
            }

        let filter = [ "BN-S-020" ] |> EnvelopeFilter.EventTypes

        try
            let! sub = deps.Subscribe filter processEnvelope ct
            return Ok sub
        with ex ->
            return
                Error(
                    Infrastructure(
                        EventStore($"Failed to subscribe BN-S-020 shortfall compensation workflow: {ex.Message}")
                    )
                )
    }
