namespace Medhavi.Infrastructure.Stores.EnvelopeStore

open System
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts

// Re-export single canonical transport types from Medhavi.Foundation.Contracts (CN-003 — zero duplicate types).
type Position = Medhavi.Foundation.Contracts.Position
type EnvelopedEvent = Medhavi.Foundation.Contracts.EnvelopedEvent
type AppendResult = Medhavi.Foundation.Contracts.AppendResult
type SubscriptionMode = Medhavi.Foundation.Contracts.SubscriptionMode
type SubscriptionHandle = Medhavi.Foundation.Contracts.SubscriptionHandle
type ExpectedRevision = Medhavi.Foundation.Contracts.ExpectedRevision

type EnvelopeStoreError =
    | ReadError of string
    | WriteError of string
    | TransientError of string
    | ConcurrencyError of string
    | UnknownError of string
    | Cancelled

/// Functional abstraction for event store operations.
/// All operations return TaskResult for better composability with Medhavi.Common patterns.
type EnvelopeStoreOps =
    {

        /// Append domain events (as Envelopes) to stream `streamName`.
        /// expectedRevision: pass Some(lastRevision) for optimistic concurrency, or None for NoStream.
        Publish:
            string
                -> Envelope list
                -> ExpectedRevision
                -> System.Threading.CancellationToken
                -> TaskResult<AppendResult, EnvelopeStoreError>
        PublishSingle:
            string
                -> Envelope
                -> ExpectedRevision
                -> Threading.CancellationToken
                -> TaskResult<AppendResult, EnvelopeStoreError>
        PublishAtomicOutbox:
            string
                -> Envelope list
                -> string
                -> Envelope list
                -> ExpectedRevision
                -> Threading.CancellationToken
                -> TaskResult<AppendResult, EnvelopeStoreError>

        /// Read events from a named stream strictly after an optional stream revision (exclusive).
        ReadStream:
            string
                -> Position option
                -> int option
                -> Threading.CancellationToken
                -> TaskResult<EnvelopedEvent list, EnvelopeStoreError>

        /// Read all events from global position
        ReadAll:
            Position option
                -> int option
                -> Threading.CancellationToken
                -> TaskResult<EnvelopedEvent list, EnvelopeStoreError>

        ReadLast:
            string -> int64 option -> Threading.CancellationToken -> TaskResult<EnvelopedEvent list, EnvelopeStoreError>
        GetLastRevision: string -> Threading.CancellationToken -> TaskResult<Position option, EnvelopeStoreError>

        /// Subscribe to a stream or all-stream; handler receives each Envelope (positions populated).
        /// Handler returns Task<unit> so caller can handle errors and DLQ accordingly.
        Subscribe:
            SubscriptionMode
                -> Position option
                -> (EnvelopedEvent -> Task<unit>)
                -> Threading.CancellationToken
                -> TaskResult<SubscriptionHandle, EnvelopeStoreError>

        ClearStream: string -> Threading.CancellationToken -> TaskResult<unit, EnvelopeStoreError>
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
