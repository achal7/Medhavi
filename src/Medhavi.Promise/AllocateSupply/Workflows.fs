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
open Medhavi.Promise.AllocateSupply.AllocationPool.Model

type AllocateSupplyWorkflowDependencies =
    {
        PoolCodec: Codec<AllocationPoolDto>
        Subscribe: EnvelopeFilter -> (Envelope -> TaskResult<unit, ApplicationError>) -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
        DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
        Apis: Capabilities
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
    (dispatch: Envelope -> TaskResult<unit, ApplicationError>)
    (notificationId: string)
    (capabilityId: string)
    (aggregateType: string)
    (aggregateId: string)
    (payload: 'T)
    : TaskResult<unit, ApplicationError> =
    taskResult {
        let! json =
            Medhavi.Foundation.Codec.json.Encode payload
            |> Result.mapError(fun err -> ApplicationError.Infrastructure(InfrastructureError.Serialization $"{notificationId}: %A{err}"))
            |> TaskResult.ofResult

        let env = Envelope.Create(notificationId, "P", aggregateType, aggregateId, 1L, capabilityId, json)
        return! dispatch env
    }

let createAllocationWorkflow
    (deps: AllocateSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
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

                        return!
                            dispatchNotification
                                deps.DispatchEnvelope
                                ArsIdentifiers.BusinessNotifications.allocationQuotaDepleted.Id
                                ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                                ArsIdentifiers.SemanticObjects.allocationPool.Id
                                (AllocationPoolId.value poolId)
                                payload
                    else
                        return Ok()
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

                    return!
                        dispatchNotification
                            deps.DispatchEnvelope
                            ArsIdentifiers.BusinessNotifications.allocationRebalanced.Id
                            ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                            ArsIdentifiers.SemanticObjects.allocationPool.Id
                            (AllocationPoolId.value srcPool)
                            payload
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(InfrastructureError.Serialization $"Promise.AllocateSupply:{envelope.EventId}: {err}")
                        )
            else
                return Ok()
        }

    let filter =
        [
            ArsIdentifiers.EnterpriseEvents.allocationBucketInitialized.Id
            ArsIdentifiers.EnterpriseEvents.allocationQuotaConsumed.Id
            ArsIdentifiers.EnterpriseEvents.allocationBucketsRebalanced.Id
        ]
        |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct

/// A4 Option 1 Compensation Consumer: subscribes to Supply BN-S-020 (inventoryPositionAssessmentChanged).
/// When Supply signals shortage/critical coverage on an (Item, Location) carrying active AllocationPools,
/// emits BN-P-016 (promiseExceptionDetected) referencing each affected pool so re-promise/rebalance executes explicitly.
/// NOTE: Quantitative auto-drawdown requires adding numeric AvailableQuantity to BN-S-020 in Supply.
let createInventoryShortfallWorkflow
    (deps: AllocateSupplyWorkflowDependencies)
    (ct: CancellationToken)
    : TaskResult<IDisposable, ApplicationError> =
    let isDeteriorated (s: string) =
        let n = s.Trim().ToLowerInvariant()

        n.Contains "shortage"
        || n.Contains "critical"
        || n.Contains "deficit"
        || n.Contains "stockout"
        || n.Contains "understock"
        || n.Contains "high"

    let rec dispatchAlerts (notif: IncomingInventoryPositionChanged) (remaining: AllocationPoolDto list) : TaskResult<unit, ApplicationError> =
        task {
            match remaining with
            | [] -> return Ok()
            | pool :: rest ->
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

                match!
                    dispatchNotification
                        deps.DispatchEnvelope
                        ArsIdentifiers.BusinessNotifications.promiseExceptionDetected.Id
                        ArsIdentifiers.Capabilities.allocateSupplyAndManagePriority.Id
                        ArsIdentifiers.SemanticObjects.allocationPool.Id
                        pool.PoolId
                        alert
                with
                | Ok() -> return! dispatchAlerts notif rest
                | Error pf -> return Error pf
        }

    let processEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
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

                    return! dispatchAlerts notif affected
                else
                    return Ok()
            | Error err ->
                return
                    Error(
                        ApplicationError.Infrastructure(InfrastructureError.Serialization $"Promise.AllocateSupply.BN-S-020:{envelope.EventId}: {err}")
                    )
        }

    let filter = [ "BN-S-020" ] |> EnvelopeFilter.EventTypes

    deps.Subscribe filter processEnvelope ct
