namespace Medhavi.Foundation.Contracts

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Failure

/// Error types for repository operations
type RepositoryError =
    | ConcurrencyConflict of string
    | NotFound of string
    | StorageError of string

/// Pluggable Repository port defined as a record-of-functions.
type Repository<'Aggregate, 'Id, 'Event> =
    {
        Get: 'Id -> TaskResult<'Aggregate option, RepositoryError>
        GetWithVersion: 'Id -> TaskResult<('Aggregate option * int option), RepositoryError>
        Save: 'Id * int option * 'Aggregate * 'Event list -> TaskResult<unit, RepositoryError>
        SaveBatch: ('Id * 'Aggregate * 'Event list) list -> TaskResult<unit, RepositoryError>
        Delete: 'Id -> TaskResult<unit, RepositoryError>
        GetEvents: 'Id -> TaskResult<'Event list, RepositoryError>
        GetEventsByType: ('Event -> bool) -> TaskResult<'Event list, RepositoryError>
        GetAll: unit -> TaskResult<'Aggregate list, RepositoryError>
    }

module Repository =
    let mapRepositoryErrorToApplicationError (e: RepositoryError) : ApplicationError =
        match e with
        | ConcurrencyConflict msg
        | NotFound msg
        | StorageError msg -> Infrastructure(Database msg)

/// Durable consumer checkpoint record (Blueprint §4.5.1).
type CheckpointRecord =
    {
        ConsumerName: string
        LastGlobalPosition: int64
        LastEventId: Guid
        UpdatedUtc: DateTimeOffset
    }

type LoadCheckpointPort = string -> CancellationToken -> TaskResult<CheckpointRecord option, InfrastructureError>
type SaveCheckpointPort = CheckpointRecord -> CancellationToken -> TaskResult<unit, InfrastructureError>

/// Pure checkpoint persistence port.
type CheckpointStoreOps =
    {
        Load: LoadCheckpointPort
        Save: SaveCheckpointPort
    }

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

type EnvelopedEventHandler = EnvelopedEvent -> TaskResult<unit, ApplicationError>

type EnvelopeHandler = Envelope -> TaskResult<unit, ApplicationError>

/// Expected concurrency token for event stream appends (CN-003).
type ExpectedRevision =
    | Any
    | NoStream
    | StreamRevision of int64

type EnvelopeStoreOps =
    {

        /// Append domain events (as Envelopes) to stream `streamName`.
        /// expectedRevision: pass Some(lastRevision) for optimistic concurrency, or None for NoStream.
        Publish:
            string
                -> Envelope list
                -> ExpectedRevision
                -> System.Threading.CancellationToken
                -> TaskResult<AppendResult, InfrastructureError>
        PublishSingle:
            string
                -> Envelope
                -> ExpectedRevision
                -> Threading.CancellationToken
                -> TaskResult<AppendResult, InfrastructureError>
        PublishAtomicOutbox:
            string
                -> Envelope list
                -> string
                -> Envelope list
                -> ExpectedRevision
                -> Threading.CancellationToken
                -> TaskResult<AppendResult, InfrastructureError>

        /// Read events from a named stream strictly after an optional stream revision (exclusive).
        ReadStream:
            string
                -> Position option
                -> int option
                -> Threading.CancellationToken
                -> TaskResult<EnvelopedEvent list, InfrastructureError>

        /// Read all events from global position
        ReadAll:
            Position option
                -> int option
                -> Threading.CancellationToken
                -> TaskResult<EnvelopedEvent list, InfrastructureError>

        ReadLast:
            string
                -> int64 option
                -> Threading.CancellationToken
                -> TaskResult<EnvelopedEvent list, InfrastructureError>
        GetLastRevision: string -> Threading.CancellationToken -> TaskResult<Position option, InfrastructureError>

        /// Subscribe to a stream or all-stream; handler receives each Envelope (positions populated).
        /// consumerName: Some uniqueName isolates durable checkpoints per BC+replica; None = non-durable replay-only.
        Subscribe:
            string option
                -> SubscriptionMode
                -> Position option
                -> EnvelopedEventHandler
                -> Threading.CancellationToken
                -> TaskResult<SubscriptionHandle, InfrastructureError>

        ClearStream: string -> Threading.CancellationToken -> TaskResult<unit, InfrastructureError>
    }

type StreamType =
    | Category
    | ByCategory
    | ByEvent
    | Global
    | System
    | Regular

    static member Get(stream: string) =
        match stream with
        // Special system streams
        | s when s.StartsWith("$ce-") -> StreamType.Category
        | "$all" -> StreamType.Global
        | s when s.StartsWith("$by_category") -> StreamType.ByCategory
        | s when s.StartsWith("$by_event_type") -> StreamType.ByEvent
        | s when s.StartsWith("$") -> StreamType.System
        | _ -> StreamType.Regular

module EnvelopeStore =
    let posToLong =
        function
        | None -> Int64.MinValue
        | Some v -> v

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

type EnqueueDeadLetterPort<'T> = DeadLetterRecord<'T> -> CancellationToken -> TaskResult<unit, InfrastructureError>
type ListDeadLettersPort<'T> = CancellationToken -> TaskResult<DeadLetterRecord<'T> list, InfrastructureError>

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
