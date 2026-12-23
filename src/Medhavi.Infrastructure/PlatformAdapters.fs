/// Concrete Medhavi.Infrastructure adapters implementing pure Medhavi.Foundation.Contracts platform ports
module Medhavi.Infrastructure.PlatformAdapters

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.ExecutionContext
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Infrastructure.Retry
open Medhavi.Infrastructure.Stores
open Medhavi.Infrastructure.Stores.EnvelopeStore

let private mapStoreError (op: string) (err: EnvelopeStoreError) : ApplicationError =
    match err with
    | ReadError msg -> ApplicationError.Infrastructure(InfrastructureError.EventStore $"{op}: {msg}")
    | WriteError msg -> ApplicationError.Infrastructure(InfrastructureError.EventStore $"{op}: {msg}")
    | TransientError msg -> ApplicationError.Infrastructure(InfrastructureError.EventStore $"{op}: {msg}")
    | ConcurrencyError msg -> ApplicationError.Domain(DomainError.conflict $"{op}: {msg}")
    | UnknownError msg -> ApplicationError.Infrastructure(InfrastructureError.EventStore $"{op}: {msg}")
    | Cancelled -> ApplicationError.Infrastructure(InfrastructureError.Cancelled $"{op}: Operation cancelled.")

let private mapIdemError (op: string) (err: IdempotencyStore.IdempotencyStoreError) : ApplicationError =
    match err with
    | IdempotencyStore.StorageError msg -> ApplicationError.Infrastructure(InfrastructureError.Database $"{op}: {msg}")
    | IdempotencyStore.NotFound key -> ApplicationError.Domain(DomainError.notFound("IdempotencyKey", key))
    | IdempotencyStore.TokenMismatch(existing, requested) ->
        ApplicationError.Domain(DomainError.conflict $"{op}: Token mismatch: existing={existing}, requested={requested}")
    | IdempotencyStore.AppendFailed msg -> ApplicationError.Infrastructure(InfrastructureError.Database $"{op}: {msg}")
    | IdempotencyStore.ParseError msg ->
        ApplicationError.Infrastructure(InfrastructureError.Serialization $"{op}: {msg}")
    | IdempotencyStore.UnknownError msg -> ApplicationError.Infrastructure(InfrastructureError.Database $"{op}: {msg}")
    | IdempotencyStore.Cancelled ->
        ApplicationError.Infrastructure(InfrastructureError.Cancelled $"{op}: Operation cancelled.")

let private extractExecutionContext (ev: EnvelopedEvent) (clock: unit -> DateTimeOffset) : ExecutionContext =
    let env = ev.Envelope

    match ExecutionContext.tryFromMetadataMap env.Metadata env.CreatedUtc with
    | Some ctx -> ctx
    | None ->
        let corrId = env.CorrelationId |> Option.defaultWith CorrelationId.create
        let causeId = env.CausationId |> Option.orElse(CorrelationId.fromString(EventId.toString env.EventId))

        {
            CorrelationId = corrId
            CausationId = causeId
            Principal = Envelope.tryGetPrincipal env
            Timestamp = if env.CreatedUtc = DateTimeOffset.MinValue then clock() else env.CreatedUtc
            TenantId = env.TenantId
            MessageId = Envelope.tryGetMessageId env
            CausalDecisionIds = Envelope.tryGetCausalDecisionIds env
        }

let rec private invokeWithRetry
    (retryConfig: RetryConfig)
    (handler: EnvelopedEvent -> ExecutionContext -> TaskResult<unit, ApplicationError>)
    (ev: EnvelopedEvent)
    (execCtx: ExecutionContext)
    (attempt: int)
    (ct: CancellationToken)
    : Task<Result<unit, ApplicationError> * int> =
    task {
        if ct.IsCancellationRequested then
            return
                Error(
                    ApplicationError.Infrastructure(
                        InfrastructureError.Cancelled "EventTransport.Subscribe: Operation cancelled."
                    )
                ),
                attempt
        else
            let! res =
                try
                    handler ev execCtx
                with
                | :? OperationCanceledException ->
                    Task.FromResult(
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Cancelled "EventTransport.Subscribe: Operation cancelled."
                            )
                        )
                    )
                | ex ->
                    Task.FromResult(
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.ExternalService("EventTransport.Subscribe", ex.Message)
                            )
                        )
                    )

            match res with
            | Ok() -> return Ok(), attempt
            | Error err when ApplicationError.isRetryable err && shouldRetry attempt retryConfig ->
                let delayMs = calculateRetryDelay attempt retryConfig None

                try
                    do! Task.Delay(delayMs, ct)
                    return! invokeWithRetry retryConfig handler ev execCtx (attempt + 1) ct
                with :? OperationCanceledException ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Cancelled
                                    "EventTransport.Subscribe: Operation cancelled during backoff."
                            )
                        ),
                        attempt
            | Error err -> return Error err, attempt
    }

/// Adapts an EnvelopeStoreOps (configured without internal retry so this adapter is the single retry owner)
/// to Foundation EventTransportOps with checkpoint resume/save, explicit ExecutionContext propagation,
/// injected Clock, bounded retry strictly for retryable ApplicationErrors, and non-cancelled DLQ enqueue.
let createEventTransport
    (store: EnvelopeStoreOps)
    (checkpointStore: CheckpointStoreOps)
    (dlq: DeadLetterOps<Envelope>)
    (retryConfig: RetryConfig)
    (clock: unit -> DateTimeOffset)
    (telemetry: TelemetryEvent -> unit)
    : EventTransportOps =
    {
        Publish =
            fun stream envs rev ct ->
                store.Publish stream envs rev ct |> TaskResult.mapError(mapStoreError "EventTransport.Publish")

        PublishAtomicOutbox =
            fun stream envs outboxStream outboxEnvs rev ct ->
                store.PublishAtomicOutbox stream envs outboxStream outboxEnvs rev ct
                |> TaskResult.mapError(mapStoreError "EventTransport.PublishAtomicOutbox")

        ReadStream =
            fun stream pos count ct ->
                store.ReadStream stream pos count ct |> TaskResult.mapError(mapStoreError "EventTransport.ReadStream")

        ReadAll =
            fun pos count ct ->
                store.ReadAll pos count ct |> TaskResult.mapError(mapStoreError "EventTransport.ReadAll")

        Subscribe =
            fun consumerName mode startPos handler ct ->
                taskResult {
                    let! effectiveStart =
                        match startPos with
                        | Some p -> TaskResult.return'(Some p)
                        | None ->
                            checkpointStore.Load consumerName ct
                            |> TaskResult.map(
                                Option.map(fun cp ->
                                    {
                                        GlobalPosition = Some cp.LastGlobalPosition
                                        StreamPosition = None
                                        CommitPosition = Some cp.LastGlobalPosition
                                    })
                            )

                    let adaptedHandler (ev: EnvelopedEvent) : Task<unit> =
                        task {
                            let execCtx = extractExecutionContext ev clock
                            let! outcome, attempts = invokeWithRetry retryConfig handler ev execCtx 1 ct

                            match outcome with
                            | Ok() ->
                                match ev.Position.GlobalPosition with
                                | Some gp ->
                                    let cp: CheckpointRecord =
                                        {
                                            ConsumerName = consumerName
                                            LastGlobalPosition = gp
                                            LastEventId = EventId.value ev.Envelope.EventId
                                            UpdatedUtc = clock()
                                        }

                                    match! checkpointStore.Save cp CancellationToken.None with
                                    | Ok() -> ()
                                    | Error cpErr ->
                                        telemetry
                                            {
                                                EventId = EventId.value ev.Envelope.EventId
                                                Severity = TelemetrySeverity.Critical
                                                Message =
                                                    $"Consumer '{consumerName}' failed to save checkpoint at {gp}: {cpErr.Message}"
                                                CausationId = ev.Envelope.CausationId
                                                CorrelationId = ev.Envelope.CorrelationId
                                                TraceId = None
                                                SpanId = None
                                                Properties =
                                                    Map [ "ConsumerName", box consumerName; "GlobalPosition", box gp ]
                                                Timestamp = clock()
                                            }
                                | None -> ()
                            | Error(ApplicationError.Infrastructure(InfrastructureError.Cancelled _)) -> ()
                            | Error failure ->
                                let record: DeadLetterRecord<Envelope> =
                                    {
                                        Id = Guid.NewGuid()
                                        EventKey = ev.Envelope.EventId |> EventId.toString
                                        Payload = ev.Envelope
                                        FailureReason = failure.Message
                                        FailureTimestampUtc = clock()
                                        RetryCount = attempts
                                        ConsumerName = consumerName
                                        ProcessingStage = "EventTransport.Subscribe"
                                        Metadata =
                                            Map
                                                [
                                                    "EventType", ev.Envelope.EventType
                                                    "ProducerCapabilityId", ev.Envelope.CapabilityId
                                                    "ConsumerName", consumerName
                                                ]
                                    }

                                // Never pass a cancelled subscription token to DLQ quarantine write.
                                let! dlqRes = dlq.Enqueue record CancellationToken.None

                                match dlqRes with
                                | Ok() ->
                                    telemetry
                                        {
                                            EventId = ev.Envelope.EventId |> EventId.value
                                            Severity = TelemetrySeverity.Critical
                                            Message =
                                                $"Consumer '{consumerName}' failed after {attempts} attempt(s) and routed to DLQ: {failure.Message}"
                                            CausationId = ev.Envelope.CausationId
                                            CorrelationId = ev.Envelope.CorrelationId
                                            TraceId = None
                                            SpanId = None
                                            Properties =
                                                Map
                                                    [
                                                        "ConsumerName", box consumerName
                                                        "EventType", box ev.Envelope.EventType
                                                        "Attempts", box attempts
                                                        "Failure", box failure.Message
                                                    ]
                                            Timestamp = clock()
                                        }
                                | Error dlqErr ->
                                    telemetry
                                        {
                                            EventId = ev.Envelope.EventId |> EventId.value
                                            Severity = TelemetrySeverity.Critical
                                            Message =
                                                $"Consumer '{consumerName}' failed AND DLQ enqueue failed: {dlqErr.Message} (original: {failure.Message})"
                                            CausationId = ev.Envelope.CausationId
                                            CorrelationId = ev.Envelope.CorrelationId
                                            TraceId = None
                                            SpanId = None
                                            Properties =
                                                Map
                                                    [
                                                        "ConsumerName", box consumerName
                                                        "EventType", box ev.Envelope.EventType
                                                        "Attempts", box attempts
                                                        "OriginalFailure", box failure.Message
                                                        "DlqFailure", box dlqErr.Message
                                                    ]
                                            Timestamp = clock()
                                        }
                        }

                    return!
                        store.Subscribe mode effectiveStart adaptedHandler ct
                        |> TaskResult.mapError(mapStoreError "EventTransport.Subscribe")
                }
    }

type private CheckpointAgentMsg =
    | LoadCheckpoint of string * AsyncReplyChannel<CheckpointRecord option>
    | SaveCheckpoint of CheckpointRecord * AsyncReplyChannel<Result<unit, ApplicationError>>
    | StopCheckpoint of AsyncReplyChannel<unit>

/// Pure MailboxProcessor-backed checkpoint store enforcing monotonic LastGlobalPosition (no position regression).
let createInMemoryCheckpointStoreManaged () : CheckpointStoreOps * (CancellationToken -> Task<unit>) =
    let agent =
        MailboxProcessor<CheckpointAgentMsg>.Start(fun inbox ->
            let rec loop (state: Map<string, CheckpointRecord>) =
                async {
                    let! msg = inbox.Receive()

                    match msg with
                    | LoadCheckpoint(consumerName, reply) ->
                        reply.Reply(Map.tryFind consumerName state)
                        return! loop state
                    | SaveCheckpoint(record, reply) ->
                        match Map.tryFind record.ConsumerName state with
                        | Some prev when record.LastGlobalPosition < prev.LastGlobalPosition ->
                            reply.Reply(
                                Error(
                                    ApplicationError.Domain(
                                        DomainError.conflict
                                            $"CheckpointStore.Save: Monotonic checkpoint violation for '{record.ConsumerName}': {record.LastGlobalPosition} < {prev.LastGlobalPosition}."
                                    )
                                )
                            )

                            return! loop state
                        | _ ->
                            reply.Reply(Ok())
                            return! loop(Map.add record.ConsumerName record state)
                    | StopCheckpoint reply ->
                        reply.Reply()
                        return ()
                }

            loop Map.empty)

    let ops: CheckpointStoreOps =
        {
            Load =
                fun consumerName ct ->
                    if ct.IsCancellationRequested then
                        TaskResult.fail(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Cancelled "CheckpointStore.Load: Operation cancelled."
                            )
                        )
                    else
                        task {
                            let! recd =
                                agent.PostAndAsyncReply(fun reply -> LoadCheckpoint(consumerName, reply))
                                |> Async.StartAsTask

                            return Ok recd
                        }
            Save =
                fun record ct ->
                    if ct.IsCancellationRequested then
                        TaskResult.fail(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Cancelled "CheckpointStore.Save: Operation cancelled."
                            )
                        )
                    else
                        agent.PostAndAsyncReply(fun reply -> SaveCheckpoint(record, reply)) |> Async.StartAsTask
        }

    let stop (_ct: CancellationToken) = agent.PostAndAsyncReply StopCheckpoint |> Async.StartAsTask

    (ops, stop)

let createInMemoryCheckpointStore () : CheckpointStoreOps = createInMemoryCheckpointStoreManaged() |> fst

/// Adapts Medhavi.Infrastructure.DeadLetterQueue to Foundation DeadLetterOps<Envelope>.
let createDeadLetterAdapter (maxEntries: int) : DeadLetterOps<Envelope> =
    let store = DeadLetterQueue.createInMemoryDeadLetterQueue<Envelope> maxEntries None

    {
        Enqueue =
            fun recd ct ->
                if ct.IsCancellationRequested then
                    TaskResult.fail(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Cancelled "DeadLetterQueue.Enqueue: Operation cancelled."
                        )
                    )
                else
                    task {
                        let entry: DeadLetterQueue.DeadLetterEntry<Envelope> =
                            {
                                Id = recd.Id
                                Key = recd.EventKey
                                Event = recd.Payload
                                FailureReason = recd.FailureReason
                                FailureTimestamp = recd.FailureTimestampUtc
                                LastAttempt = None
                                RetryCount = recd.RetryCount
                                OriginalSource = recd.ConsumerName
                                ProcessingStage = recd.ProcessingStage
                                Metadata = recd.Metadata
                            }

                        let! res = store.AddAsync entry
                        return
                            res
                            |> Result.mapError(fun e ->
                                ApplicationError.Infrastructure(InfrastructureError.ExternalService("DeadLetterQueue", e)))
                    }
        ListAll =
            fun ct ->
                if ct.IsCancellationRequested then
                    TaskResult.fail(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Cancelled "DeadLetterQueue.ListAll: Operation cancelled."
                        )
                    )
                else
                    task {
                        let! res = store.GetAllAsync()

                        return
                            res
                            |> Result.map(
                                List.map(fun e ->
                                    {
                                        Id = e.Id
                                        EventKey = e.Key
                                        Payload = e.Event
                                        FailureReason = e.FailureReason
                                        FailureTimestampUtc = e.FailureTimestamp
                                        RetryCount = e.RetryCount
                                        ConsumerName = e.OriginalSource
                                        ProcessingStage = e.ProcessingStage
                                        Metadata = e.Metadata
                                    })
                            )
                            |> Result.mapError(fun e ->
                                ApplicationError.Infrastructure(InfrastructureError.ExternalService("DeadLetterQueue", e)))
                    }
    }

/// Adapts Medhavi.Infrastructure.Stores.IdempotencyStore to pure Foundation IdempotencyStoreOps.
let createIdempotencyAdapter (envStore: EnvelopeStoreOps) (logger: ILogger) : IdempotencyStoreOps =
    let codec = Medhavi.Foundation.Codec.json<IdempotencyStore.IdempotencyRecord>
    let store = IdempotencyStore.create envStore codec logger

    let mapStatusToInfra =
        function
        | IdempotencyStatus.InProgress -> IdempotencyStore.IdemStatus.InProgress
        | IdempotencyStatus.Completed -> IdempotencyStore.IdemStatus.Completed
        | IdempotencyStatus.Failed -> IdempotencyStore.IdemStatus.Failed

    let mapStatusFromInfra =
        function
        | IdempotencyStore.IdemStatus.InProgress -> IdempotencyStatus.InProgress
        | IdempotencyStore.IdemStatus.Completed -> IdempotencyStatus.Completed
        | IdempotencyStore.IdemStatus.Failed -> IdempotencyStatus.Failed

    let mapRecord (r: IdempotencyStore.IdempotencyRecord) : IdempotencyRecord =
        {
            Key = r.Key
            Token = r.Token
            CreatedUtc = r.CreatedUtc
            ExpireAtUtc = r.ExpireAtUtc
            Status = mapStatusFromInfra r.Status
            ResponseJson = r.ResponseJson
            OriginPosition = r.Origin |> Option.bind(fun o -> o.Position)
            Attempts = r.Attempts
        }

    {
        Reserve =
            fun stream key expiry ct ->
                store.AddIfNotExists stream key expiry ct
                |> TaskResult.map(function
                    | IdempotencyStore.Reserved(token, pos) -> IdempotencyReservation.Reserved(token, pos)
                    | IdempotencyStore.AlreadyExists(token, recd) ->
                        IdempotencyReservation.AlreadyExists(token, mapRecord recd))
                |> TaskResult.mapError(mapIdemError "IdempotencyStore.Reserve")

        Complete =
            fun stream key token status responseJson posOpt ct ->
                let originOpt =
                    posOpt
                    |> Option.map(fun pos ->
                        {
                            IdempotencyStore.StreamName = stream
                            IdempotencyStore.EventNumber = pos.StreamPosition |> Option.defaultValue 0L
                            IdempotencyStore.Position = Some pos
                        })

                store.SetResult stream key token (mapStatusToInfra status) responseJson originOpt ct
                |> TaskResult.mapError(mapIdemError "IdempotencyStore.Complete")

        TryGet =
            fun stream key ct ->
                store.GetResult stream key ct
                |> TaskResult.map(Option.map mapRecord)
                |> TaskResult.mapError(mapIdemError "IdempotencyStore.TryGet")
    }

let private resolveSafeDocumentPath (rootDirectory: string) (relativeKey: string) : Result<string, ApplicationError> =
    if String.IsNullOrWhiteSpace relativeKey then
        Error(ApplicationError.Validation [ ("DocumentKey", "Storage key must be non-empty.") ])
    elif Path.IsPathRooted relativeKey then
        Error(ApplicationError.Validation [ ("DocumentKey", $"Key '{relativeKey}' must be relative.") ])
    else
        let fullRoot = Path.GetFullPath rootDirectory
        let combined = Path.GetFullPath(Path.Combine(fullRoot, relativeKey))
        let rel = Path.GetRelativePath(fullRoot, combined)

        let escapes =
            Path.IsPathRooted rel
            || rel = ".."
            || rel.StartsWith(".." + string Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || rel.StartsWith(".." + string Path.AltDirectorySeparatorChar, StringComparison.Ordinal)

        if escapes then
            Error(
                ApplicationError.Validation [ ("DocumentKey", $"Key '{relativeKey}' escapes configured storage root.") ]
            )
        else
            Ok combined

/// Opaque read-only file-backed document store (e.g., for static reference files) with strict traversal protection.
let createFileReadOnlyDocs (rootDirectory: string) : ReadOnlyDocStoreOps =
    {
        ReadDocument =
            fun key ct ->
                task {
                    match resolveSafeDocumentPath rootDirectory key with
                    | Error err -> return Error err
                    | Ok fullPath ->
                        if not(File.Exists fullPath) then
                            return Ok None
                        else
                            try
                                let! content = File.ReadAllTextAsync(fullPath, ct)
                                return Ok(Some content)
                            with
                            | :? OperationCanceledException ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Cancelled
                                                "ReadOnlyDocs.ReadDocument: Operation cancelled."
                                        )
                                    )
                            | ex ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.ExternalService("ReadOnlyDocs.ReadDocument", ex.Message)
                                        )
                                    )
                }
        Exists =
            fun key ct ->
                if ct.IsCancellationRequested then
                    TaskResult.fail(
                        ApplicationError.Infrastructure(
                            InfrastructureError.Cancelled "ReadOnlyDocs.Exists: Operation cancelled."
                        )
                    )
                else
                    match resolveSafeDocumentPath rootDirectory key with
                    | Error err -> TaskResult.fail err
                    | Ok fullPath -> TaskResult.return'(File.Exists fullPath)
    }

/// Opaque file-based PolicyStorageOps with strict traversal protection and unique-temp atomic Flush+Move writes.
let createFilePolicyStorage (rootDirectory: string) : PolicyStorageOps =
    {
        ReadDocument =
            fun key ct ->
                task {
                    match resolveSafeDocumentPath rootDirectory key with
                    | Error err -> return Error err
                    | Ok fullPath ->
                        if not(File.Exists fullPath) then
                            return Ok None
                        else
                            try
                                let! content = File.ReadAllTextAsync(fullPath, ct)
                                return Ok(Some content)
                            with
                            | :? OperationCanceledException ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Cancelled
                                                "PolicyStorage.ReadDocument: Operation cancelled."
                                        )
                                    )
                            | ex ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.ExternalService("PolicyStorage.ReadDocument", ex.Message)
                                        )
                                    )
                }
        WriteDocument =
            fun key content ct ->
                task {
                    match resolveSafeDocumentPath rootDirectory key with
                    | Error err -> return Error err
                    | Ok fullPath ->
                        let tmpPath = $"{fullPath}.{Guid.NewGuid():N}.tmp"

                        try
                            let dir = Path.GetDirectoryName fullPath

                            if not(String.IsNullOrWhiteSpace dir) && not(Directory.Exists dir) then
                                Directory.CreateDirectory dir |> ignore

                            do!
                                task {
                                    use fs =
                                        new FileStream(
                                            tmpPath,
                                            FileMode.CreateNew,
                                            FileAccess.Write,
                                            FileShare.None,
                                            4096,
                                            FileOptions.WriteThrough ||| FileOptions.Asynchronous
                                        )

                                    use writer = new StreamWriter(fs, System.Text.UTF8Encoding(false))
                                    do! writer.WriteAsync(content.AsMemory(), ct)
                                    do! writer.FlushAsync(ct)
                                    fs.Flush(true)
                                }

                            File.Move(tmpPath, fullPath, true)
                            return Ok()
                        with
                        | :? OperationCanceledException ->
                            if File.Exists tmpPath then
                                try
                                    File.Delete tmpPath
                                with _ ->
                                    ()

                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.Cancelled
                                            "PolicyStorage.WriteDocument: Operation cancelled."
                                    )
                                )
                        | ex ->
                            if File.Exists tmpPath then
                                try
                                    File.Delete tmpPath
                                with _ ->
                                    ()

                            return
                                Error(
                                    ApplicationError.Infrastructure(
                                        InfrastructureError.ExternalService("PolicyStorage.WriteDocument", ex.Message)
                                    )
                                )
                }
    }
