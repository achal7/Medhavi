/// Host-level platform dependency composition.
/// Medhavi.Nexus (or any standalone microservice host) calls this instead of assembling stores manually.
module Medhavi.Infrastructure.PlatformComposition

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.Infrastructure.Retry
open Medhavi.Infrastructure.Stores.EnvelopeStore
open Medhavi.Infrastructure.Stores.EnvelopeStoreMem

type PlatformConfig =
    {
        DataRoot: string
        PolicyStorageRoot: string
        DeadLetterMaxEntries: int
        RetryConfig: RetryConfig
    }

type PlatformHost =
    {
        Deps: PlatformDeps
        Store: EnvelopeStoreOps
        Stop: CancellationToken -> Task<unit>
    }

/// Constructs a coherent PlatformDeps graph with a single retry owner (PlatformAdapters),
/// monotonic CheckpointStore, thread-safe DeadLetterQueue, IdempotencyStore, scoped file stores,
/// and managed async Stop shutdown.
let buildInMemoryPlatform
    (config: PlatformConfig)
    (logger: ILogger)
    (knowledge: KnowledgeRepresentation)
    (telemetry: TelemetryEvent -> unit)
    (clock: unit -> DateTimeOffset)
    : PlatformHost =
    let dlq = PlatformAdapters.createDeadLetterAdapter config.DeadLetterMaxEntries
    let checkpointStore, stopCheckpoints = PlatformAdapters.createInMemoryCheckpointStoreManaged()

    let onInternalStoreFailure (ev: EnvelopedEvent) (attempts: int) (reason: string) : Task<unit> =
        task {
            let recd: DeadLetterRecord<Envelope> =
                {
                    Id = Guid.NewGuid()
                    EventKey = EventId.toString ev.Envelope.EventId
                    Payload = ev.Envelope
                    FailureReason = reason
                    FailureTimestampUtc = clock()
                    RetryCount = attempts
                    ConsumerName = ev.Envelope.CapabilityId
                    ProcessingStage = "EnvelopeStoreMem.Deliver"
                    Metadata = Map [ ("EventType", ev.Envelope.EventType) ]
                }

            let! dlqRes = dlq.Enqueue recd CancellationToken.None

            let message =
                match dlqRes with
                | Ok() ->
                    $"Internal store delivery failed for '{ev.Envelope.EventType}' after {attempts} attempt(s) (DLQ recorded): {reason}"
                | Error dlqErr ->
                    $"Internal store delivery failed for '{ev.Envelope.EventType}' after {attempts} attempt(s) AND DLQ enqueue failed ({dlqErr.Message}): {reason}"

            telemetry
                {
                    EventId = EventId.value ev.Envelope.EventId
                    Severity = TelemetrySeverity.Critical
                    Message = message
                    CausationId = ev.Envelope.CausationId
                    CorrelationId = ev.Envelope.CorrelationId
                    TraceId = None
                    SpanId = None
                    Properties = Map [ "EventType", box ev.Envelope.EventType; "Attempts", box attempts ]
                    Timestamp = clock()
                }
        }

    // Disable internal retry inside EnvelopeStoreMem so PlatformAdapters.createEventTransport is the sole retry owner.
    let store, stopStore = createEnvelopeStoreMemWithOptions None onInternalStoreFailure
    let transport = PlatformAdapters.createEventTransport store checkpointStore dlq config.RetryConfig clock telemetry
    let idempotency = PlatformAdapters.createIdempotencyAdapter store logger
    let readOnlyDocs = PlatformAdapters.createFileReadOnlyDocs config.DataRoot
    let policyStorage = PlatformAdapters.createFilePolicyStorage config.PolicyStorageRoot

    let deps: PlatformDeps =
        {
            EventTransport = transport
            CheckpointStore = checkpointStore
            IdempotencyStore = idempotency
            DeadLetterQueue = dlq
            ReadOnlyDocs = readOnlyDocs
            PolicyStorage = policyStorage
            Knowledge = knowledge
            Telemetry = telemetry
            Clock = clock
        }

    let stop (ct: CancellationToken) : Task<unit> =
        task {
            do! stopStore ct
            do! stopCheckpoints ct
        }

    {
        Deps = deps
        Store = store
        Stop = stop
    }
