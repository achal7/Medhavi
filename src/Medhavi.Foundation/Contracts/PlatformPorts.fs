namespace Medhavi.Foundation.Contracts

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.ExecutionContext
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation

/// Never collapse failures into silent fallback values (true, 0.0m, [], None).
type PortFailure =
    | NotFound of entityType: string * entityId: string
    | Unavailable of dependency: string * message: string
    | Conflict of resource: string * message: string
    | InvalidData of field: string * message: string
    | Timeout of operation: string * message: string
    | Cancelled of operation: string * message: string
    | SerializationFailure of target: string * message: string

    member this.Message =
        match this with
        | NotFound(et, eid) -> $"{et} '{eid}' was not found."
        | Unavailable(dep, msg) -> $"Dependency '{dep}' unavailable: {msg}"
        | Conflict(res, msg) -> $"Conflict on '{res}': {msg}"
        | InvalidData(fld, msg) -> $"Invalid data for '{fld}': {msg}"
        | Timeout(op, msg) -> $"Timeout during '{op}': {msg}"
        | Cancelled(op, msg) -> $"Operation '{op}' was cancelled: {msg}"
        | SerializationFailure(tgt, msg) -> $"Serialization failure for '{tgt}': {msg}"

[<RequireQualifiedAccess>]
module PortFailure =
    /// Only transient unavailability and timeouts are eligible for automatic retry.
    let isRetryable (failure: PortFailure) : bool =
        match failure with
        | Unavailable _
        | Timeout _ -> true
        | NotFound _
        | Conflict _
        | InvalidData _
        | Cancelled _
        | SerializationFailure _ -> false

    /// Canonical conversion from PortFailure to ApplicationError (zero loss of NotFound/Conflict/Timeout/Cancelled).
    let toApplicationError (failure: PortFailure) : ApplicationError =
        match failure with
        | NotFound(et, eid) -> ApplicationError.Domain(DomainError.notFound(et, eid))
        | Conflict(_, msg) -> ApplicationError.Domain(DomainError.conflict msg)
        | InvalidData(fld, msg) -> ApplicationError.Validation [ (fld, msg) ]
        | Timeout(_, msg) -> ApplicationError.Infrastructure(InfrastructureError.Timeout msg)
        | Cancelled(_, msg) -> ApplicationError.Infrastructure(InfrastructureError.Cancelled msg)
        | SerializationFailure(tgt, msg) ->
            ApplicationError.Infrastructure(InfrastructureError.Serialization $"{tgt}: {msg}")
        | Unavailable(dep, msg) -> ApplicationError.Infrastructure(InfrastructureError.ExternalService(dep, msg))

/// Single canonical stream position shared by Foundation, Infrastructure, and hosted BCs (CN-003).
type Position =
    {
        GlobalPosition: int64 option
        StreamPosition: int64 option
        CommitPosition: int64 option
    }

    static member Default =
        {
            GlobalPosition = None
            StreamPosition = None
            CommitPosition = None
        }

/// Single canonical enveloped event paired with stream position (CN-003).
type EnvelopedEvent =
    {
        Envelope: Envelope
        Position: Position
        ReadFrom: string option
    }

/// Single canonical result metadata for a committed append (CN-003).
type AppendResult =
    {
        StreamName: string
        Position: Position option
        NextExpectedStreamRevision: int64 option
    }

/// Single canonical stream subscription target (CN-003).
type SubscriptionMode =
    | All
    | Stream of string

/// Handle for clean subscription teardown (CN-003).
type SubscriptionHandle = { Id: Guid; Unsubscribe: unit -> Task }

/// Expected concurrency token for event stream appends (CN-003).
type ExpectedRevision =
    | Any
    | NoStream
    | StreamRevision of int64

type PublishEventsPort =
    string -> Envelope list -> ExpectedRevision -> CancellationToken -> TaskResult<AppendResult, PortFailure>

type PublishAtomicOutboxPort =
    string
        -> Envelope list
        -> string
        -> Envelope list
        -> ExpectedRevision
        -> CancellationToken
        -> TaskResult<AppendResult, PortFailure>

type ReadStreamPort =
    string -> Position option -> int option -> CancellationToken -> TaskResult<EnvelopedEvent list, PortFailure>

type ReadAllPort = Position option -> int option -> CancellationToken -> TaskResult<EnvelopedEvent list, PortFailure>

type SubscribeEventsPort =
    string // Explicit consumer name for accurate DLQ & checkpoint provenance (CN-005 / CN-006)
        -> SubscriptionMode
        -> Position option
        -> (EnvelopedEvent -> ExecutionContext -> TaskResult<unit, PortFailure>)
        -> CancellationToken
        -> TaskResult<SubscriptionHandle, PortFailure>

/// Pure event-transport port implemented by Medhavi.Infrastructure (in-process or broker-backed).
type EventTransportOps =
    {
        Publish: PublishEventsPort
        PublishAtomicOutbox: PublishAtomicOutboxPort
        ReadStream: ReadStreamPort
        ReadAll: ReadAllPort
        Subscribe: SubscribeEventsPort
    }

/// Durable consumer checkpoint record (Blueprint §4.5.1).
type CheckpointRecord =
    {
        ConsumerName: string
        LastGlobalPosition: int64
        LastEventId: Guid
        UpdatedUtc: DateTimeOffset
    }

type LoadCheckpointPort = string -> CancellationToken -> TaskResult<CheckpointRecord option, PortFailure>
type SaveCheckpointPort = CheckpointRecord -> CancellationToken -> TaskResult<unit, PortFailure>

/// Pure checkpoint persistence port.
type CheckpointStoreOps =
    {
        Load: LoadCheckpointPort
        Save: SaveCheckpointPort
    }

/// Dead-letter entry for unrecoverable subscriber/projection failures.
type DeadLetterRecord<'T> =
    {
        Id: Guid
        EventKey: string
        Payload: 'T
        FailureReason: string
        FailureTimestampUtc: DateTimeOffset
        RetryCount: int
        ConsumerName: string
        ProcessingStage: string
        Metadata: Map<string, string>
    }

type EnqueueDeadLetterPort<'T> = DeadLetterRecord<'T> -> CancellationToken -> TaskResult<unit, PortFailure>
type ListDeadLettersPort<'T> = CancellationToken -> TaskResult<DeadLetterRecord<'T> list, PortFailure>

/// Pure dead-letter persistence port.
type DeadLetterOps<'T> =
    {
        Enqueue: EnqueueDeadLetterPort<'T>
        ListAll: ListDeadLettersPort<'T>
    }

type ReadPolicyDocumentPort = string -> CancellationToken -> TaskResult<string option, PortFailure>
type WritePolicyDocumentPort = string -> string -> CancellationToken -> TaskResult<unit, PortFailure>
type DocumentExistsPort = string -> CancellationToken -> TaskResult<bool, PortFailure>

/// Opaque read-only document access port (e.g., MasterData reference data) separate from writable policy storage.
type ReadOnlyDocStoreOps =
    {
        ReadDocument: ReadPolicyDocumentPort
        Exists: DocumentExistsPort
    }

/// Opaque configuration/policy document storage port so Nexus never parses BC policy schemas.
type PolicyStorageOps =
    {
        ReadDocument: ReadPolicyDocumentPort
        WriteDocument: WritePolicyDocumentPort
    }

[<RequireQualifiedAccess>]
type IdempotencyStatus =
    | InProgress
    | Completed
    | Failed

type IdempotencyRecord =
    {
        Key: string
        Token: Guid
        CreatedUtc: DateTimeOffset
        ExpireAtUtc: DateTimeOffset option
        Status: IdempotencyStatus
        ResponseJson: string option
        OriginPosition: Position option
        Attempts: int
    }

[<RequireQualifiedAccess>]
type IdempotencyReservation =
    | Reserved of token: Guid * position: Position
    | AlreadyExists of token: Guid * record: IdempotencyRecord

type IdempotencyStoreOps =
    {
        Reserve:
            string
                -> string
                -> DateTimeOffset option
                -> CancellationToken
                -> TaskResult<IdempotencyReservation, PortFailure>
        Complete:
            string
                -> string
                -> Guid
                -> IdempotencyStatus
                -> string option
                -> Position option
                -> CancellationToken
                -> TaskResult<unit, PortFailure>
        TryGet: string -> string -> CancellationToken -> TaskResult<IdempotencyRecord option, PortFailure>
    }

/// Structured startup error returned by a bounded context's opaque bootstrap function.
type StartupError =
    | InvalidConfiguration of moduleName: string * details: string
    | InvalidPolicy of moduleName: string * details: string
    | InvalidReferenceData of moduleName: string * details: string list
    | InfrastructureFailure of moduleName: string * failure: PortFailure

    member this.Message =
        match this with
        | InvalidConfiguration(m, d) -> $"[{m}] Invalid configuration: {d}"
        | InvalidPolicy(m, d) -> $"[{m}] Invalid policy: {d}"
        | InvalidReferenceData(m, errs) -> sprintf "[%s] Invalid reference data: %s" m (String.concat "; " errs)
        | InfrastructureFailure(m, f) -> $"[{m}] Infrastructure failure: {f.Message}"

/// Platform infrastructure dependencies supplied by a host (Medhavi.Nexus or standalone microservice host)
/// to each opaque bounded-context Module.bootstrap function.
type PlatformDeps =
    {
        EventTransport: EventTransportOps
        CheckpointStore: CheckpointStoreOps
        IdempotencyStore: IdempotencyStoreOps
        DeadLetterQueue: DeadLetterOps<Envelope>
        ReadOnlyDocs: ReadOnlyDocStoreOps
        PolicyStorage: PolicyStorageOps
        Knowledge: KnowledgeRepresentation
        Telemetry: TelemetryEvent -> unit
        Clock: unit -> DateTimeOffset
    }

type HostedModule<'Api> =
    {
        Name: string
        Api: 'Api
        Start: CancellationToken -> TaskResult<unit, StartupError>
        Health: unit -> Task<ComponentHealth>
        Stop: CancellationToken -> Task<unit>
    }
