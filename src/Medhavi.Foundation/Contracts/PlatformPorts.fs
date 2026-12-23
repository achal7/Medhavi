namespace Medhavi.Foundation.Contracts

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.ExecutionContext
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation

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
    string -> Envelope list -> ExpectedRevision -> CancellationToken -> TaskResult<AppendResult, ApplicationError>

type PublishAtomicOutboxPort =
    string
        -> Envelope list
        -> string
        -> Envelope list
        -> ExpectedRevision
        -> CancellationToken
        -> TaskResult<AppendResult, ApplicationError>

type ReadStreamPort =
    string -> Position option -> int option -> CancellationToken -> TaskResult<EnvelopedEvent list, ApplicationError>

type ReadAllPort = Position option -> int option -> CancellationToken -> TaskResult<EnvelopedEvent list, ApplicationError>

type SubscribeEventsPort =
    string // Explicit consumer name for accurate DLQ & checkpoint provenance (CN-005 / CN-006)
        -> SubscriptionMode
        -> Position option
        -> (EnvelopedEvent -> ExecutionContext -> TaskResult<unit, ApplicationError>)
        -> CancellationToken
        -> TaskResult<SubscriptionHandle, ApplicationError>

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

type LoadCheckpointPort = string -> CancellationToken -> TaskResult<CheckpointRecord option, ApplicationError>
type SaveCheckpointPort = CheckpointRecord -> CancellationToken -> TaskResult<unit, ApplicationError>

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

type EnqueueDeadLetterPort<'T> = DeadLetterRecord<'T> -> CancellationToken -> TaskResult<unit, ApplicationError>
type ListDeadLettersPort<'T> = CancellationToken -> TaskResult<DeadLetterRecord<'T> list, ApplicationError>

/// Pure dead-letter persistence port.
type DeadLetterOps<'T> =
    {
        Enqueue: EnqueueDeadLetterPort<'T>
        ListAll: ListDeadLettersPort<'T>
    }

type ReadPolicyDocumentPort = string -> CancellationToken -> TaskResult<string option, ApplicationError>
type WritePolicyDocumentPort = string -> string -> CancellationToken -> TaskResult<unit, ApplicationError>
type DocumentExistsPort = string -> CancellationToken -> TaskResult<bool, ApplicationError>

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
                -> TaskResult<IdempotencyReservation, ApplicationError>
        Complete:
            string
                -> string
                -> Guid
                -> IdempotencyStatus
                -> string option
                -> Position option
                -> CancellationToken
                -> TaskResult<unit, ApplicationError>
        TryGet: string -> string -> CancellationToken -> TaskResult<IdempotencyRecord option, ApplicationError>
    }

/// Structured startup error returned by a bounded context's opaque bootstrap function.
type StartupError =
    | InvalidConfiguration of moduleName: string * details: string
    | InvalidPolicy of moduleName: string * details: string
    | InvalidReferenceData of moduleName: string * details: string list
    | InfrastructureFailure of moduleName: string * failure: ApplicationError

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
