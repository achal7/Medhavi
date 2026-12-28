/// Concrete Medhavi.Infrastructure adapters implementing pure Medhavi.Foundation.Contracts platform ports
module Medhavi.Infrastructure.PlatformAdapters

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.ExecutionContext
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.Infrastructure.Retry
open Medhavi.Infrastructure.Stores

let private mapIdemError (op: string) (err: IdempotencyStore.IdempotencyStoreError) : ApplicationError =
    match err with
    | IdempotencyStore.StorageError msg -> ApplicationError.Infrastructure(InfrastructureError.Database $"{op}: {msg}")
    | IdempotencyStore.NotFound key -> ApplicationError.Domain(DomainError.notFound("IdempotencyKey", key))
    | IdempotencyStore.TokenMismatch(existing, requested) ->
        ApplicationError.Domain(
            DomainError.conflict $"{op}: Token mismatch: existing={existing}, requested={requested}"
        )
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
    (handler: EnvelopedEventHandler)
    (ev: EnvelopedEvent)
    (execCtx: ExecutionContext)
    (attempt: int)
    (ct: CancellationToken)
    : Task<Result<unit, ApplicationError> * int> =
    task {
        if ct.IsCancellationRequested then
            return
                Error(
                    ApplicationError.Infrastructure
                    <| InfrastructureError.Cancelled "EventTransport.Subscribe: Operation cancelled."
                ),
                attempt
        else
            let! res =
                try
                    handler ev
                with
                | :? OperationCanceledException ->
                    Task.FromResult(
                        Error(
                            ApplicationError.Infrastructure
                            <| InfrastructureError.Cancelled "EventTransport.Subscribe: Operation cancelled."
                        )
                    )
                | ex ->
                    Task.FromResult(
                        Error(
                            ApplicationError.Infrastructure
                            <| InfrastructureError.ExternalService("EventTransport.Subscribe", ex.Message)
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
                            ApplicationError.Infrastructure
                            <| InfrastructureError.Cancelled
                                "EventTransport.Subscribe: Operation cancelled during backoff."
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
    : EnvelopeStoreOps =
    {
        Publish = store.Publish

        PublishSingle = store.PublishSingle

        PublishAtomicOutbox = store.PublishAtomicOutbox

        ReadStream = store.ReadStream

        ReadAll = store.ReadAll

        ReadLast = store.ReadLast

        GetLastRevision = store.GetLastRevision

        ClearStream = store.ClearStream

        Subscribe =
            fun consumerNameOpt mode startPos handler subscribeCt ->
                taskResult {
                    let! effectiveStart =
                        match startPos with
                        | Some p -> TaskResult.return'(Some p)
                        | None ->
                            match consumerNameOpt with
                            | None -> TaskResult.return' None
                            | Some name ->
                                checkpointStore.Load name subscribeCt
                                |> TaskResult.map(
                                    Option.map(fun cp ->
                                        {
                                            GlobalPosition = Some cp.LastGlobalPosition
                                            StreamPosition = None
                                            CommitPosition = Some cp.LastGlobalPosition
                                        })
                                )

                    // Subscription-lifetime CTS decoupled from caller's startup/timeout subscribeCt
                    // so post-boot live events are never silently dropped after subscribeCt fires.
                    let subCts = new CancellationTokenSource()

                    let saveCheckpointIfNamed (ev: EnvelopedEvent) (label: string) =
                        match consumerNameOpt, ev.Position.GlobalPosition with
                        | Some name, Some gp ->
                            let cp: CheckpointRecord =
                                {
                                    ConsumerName = name
                                    LastGlobalPosition = gp
                                    LastEventId = EventId.value ev.Envelope.EventId
                                    UpdatedUtc = clock()
                                }

                            checkpointStore.Save cp CancellationToken.None
                            |> TaskResult.mapError(fun cpErr ->
                                telemetry
                                    {
                                        EventId = EventId.value ev.Envelope.EventId
                                        Severity = TelemetrySeverity.Critical
                                        Message =
                                            $"Consumer '{name}' failed to save checkpoint at {gp} ({label}): {cpErr.Message}"
                                        CausationId = ev.Envelope.CausationId
                                        CorrelationId = ev.Envelope.CorrelationId
                                        TraceId = None
                                        SpanId = None
                                        Properties =
                                            Map
                                                [
                                                    "ConsumerName", box name
                                                    "GlobalPosition", box gp
                                                    "Stage", box label
                                                ]
                                        Timestamp = clock()
                                    }

                                ApplicationError.Infrastructure cpErr)
                        | _ -> TaskResult.return'()

                    let adaptedHandler: EnvelopedEventHandler =
                        fun (ev: EnvelopedEvent) ->
                            taskResult {
                                let execCtx = extractExecutionContext ev clock
                                let consumerLabel = consumerNameOpt |> Option.defaultValue "<non-durable>"
                                let! outcome, attempts = invokeWithRetry retryConfig handler ev execCtx 1 subCts.Token

                                match outcome with
                                | Ok() -> return! saveCheckpointIfNamed ev "ok"
                                | Error(ApplicationError.Infrastructure(InfrastructureError.Cancelled _)) when
                                    subCts.IsCancellationRequested
                                    ->
                                    return ()
                                | Error(ApplicationError.Infrastructure(InfrastructureError.Cancelled msg)) ->
                                    telemetry
                                        {
                                            EventId = EventId.value ev.Envelope.EventId
                                            Severity = TelemetrySeverity.Warning
                                            Message = $"Consumer '{consumerLabel}' hit unexpected cancellation: {msg}"
                                            CausationId = ev.Envelope.CausationId
                                            CorrelationId = ev.Envelope.CorrelationId
                                            TraceId = None
                                            SpanId = None
                                            Properties = Map [ ("ConsumerName", box consumerLabel) ]
                                            Timestamp = clock()
                                        }

                                    return!
                                        TaskResult.fail(
                                            ApplicationError.Infrastructure(InfrastructureError.Cancelled msg)
                                        )
                                | Error failure ->
                                    let record: DeadLetterRecord<Envelope> =
                                        {
                                            Id = Guid.NewGuid()
                                            EventKey = ev.Envelope.EventId |> EventId.toString
                                            Payload = ev.Envelope
                                            FailureReason = failure.Message
                                            FailureTimestampUtc = clock()
                                            RetryCount = attempts
                                            ConsumerName = consumerNameOpt |> Option.defaultValue ""
                                            ProcessingStage = "EventTransport.Subscribe"
                                            Metadata =
                                                Map
                                                    [
                                                        "EventType", ev.Envelope.EventType
                                                        "ProducerCapabilityId", ev.Envelope.CapabilityId
                                                        "ConsumerName", consumerLabel
                                                    ]
                                        }

                                    // Never pass a cancelled token to DLQ quarantine write.
                                    do!
                                        dlq.Enqueue record CancellationToken.None
                                        |> TaskResult.map(fun _ ->
                                            telemetry
                                                {
                                                    EventId = ev.Envelope.EventId |> EventId.value
                                                    Severity = TelemetrySeverity.Critical
                                                    Message =
                                                        $"Consumer '{consumerLabel}' failed after {attempts} attempt(s) and routed to DLQ: {failure.Message}"
                                                    CausationId = ev.Envelope.CausationId
                                                    CorrelationId = ev.Envelope.CorrelationId
                                                    TraceId = None
                                                    SpanId = None
                                                    Properties =
                                                        Map
                                                            [
                                                                "ConsumerName", box consumerLabel
                                                                "EventType", box ev.Envelope.EventType
                                                                "Attempts", box attempts
                                                                "Failure", box failure.Message
                                                            ]
                                                    Timestamp = clock()
                                                })
                                        |> TaskResult.mapError(fun dlqErr ->
                                            telemetry
                                                {
                                                    EventId = ev.Envelope.EventId |> EventId.value
                                                    Severity = TelemetrySeverity.Critical
                                                    Message =
                                                        $"Consumer '{consumerLabel}' failed AND DLQ enqueue failed: {dlqErr.Message} (original: {failure.Message})"
                                                    CausationId = ev.Envelope.CausationId
                                                    CorrelationId = ev.Envelope.CorrelationId
                                                    TraceId = None
                                                    SpanId = None
                                                    Properties =
                                                        Map
                                                            [
                                                                "ConsumerName", box consumerLabel
                                                                "EventType", box ev.Envelope.EventType
                                                                "Attempts", box attempts
                                                                "OriginalFailure", box failure.Message
                                                                "DlqFailure", box dlqErr.Message
                                                            ]
                                                    Timestamp = clock()
                                                }

                                            ApplicationError.Infrastructure dlqErr)

                                    // Advance checkpoint ONLY after confirmed DLQ write for non-retryable poison
                                    // to avoid infinite restart DLQ-spam loops (replica health stays Unhealthy/Degraded).
                                    if not(ApplicationError.isRetryable failure) then
                                        return! saveCheckpointIfNamed ev "dlq-quarantined"
                                    else
                                        return ()
                            }

                    let! (subRes: Result<SubscriptionHandle, InfrastructureError>) =
                        store.Subscribe consumerNameOpt mode effectiveStart adaptedHandler subscribeCt
                        |> TaskResult.ofTaskValue

                    match subRes with
                    | Error err ->
                        subCts.Dispose()
                        return! TaskResult.fail err
                    | Ok(rawHandle: SubscriptionHandle) ->
                        return
                            {
                                Id = rawHandle.Id
                                Unsubscribe =
                                    fun () ->
                                        task {
                                            subCts.Cancel()

                                            try
                                                do! rawHandle.Unsubscribe()
                                            finally
                                                subCts.Dispose()
                                        }
                            }
                }
    }

/// Adapts Medhavi.Infrastructure.DeadLetterQueue to Foundation DeadLetterOps<Envelope>.
let createDeadLetterAdapter (maxEntries: int) : DeadLetterOps<Envelope> =
    let store = DeadLetterQueue.createInMemoryDeadLetterQueue<Envelope> maxEntries None

    {
        Enqueue =
            fun recd ct ->
                if ct.IsCancellationRequested then
                    TaskResult.fail(InfrastructureError.Cancelled "DeadLetterQueue.Enqueue: Operation cancelled.")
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

                        return res |> Result.mapError(fun e -> InfrastructureError.externalService "DeadLetterQueue" e)
                    }
        ListAll =
            fun ct ->
                if ct.IsCancellationRequested then
                    TaskResult.fail(InfrastructureError.Cancelled "DeadLetterQueue.ListAll: Operation cancelled.")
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
                            |> Result.mapError(fun e -> InfrastructureError.externalService "DeadLetterQueue" e)
                    }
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
                                    Error(ApplicationError.cancelled "ReadOnlyDocs.ReadDocument: Operation cancelled.")
                            | ex ->
                                return Error(ApplicationError.externalService "ReadOnlyDocs.ReadDocument" ex.Message)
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
                                    Error(ApplicationError.cancelled "PolicyStorage.ReadDocument: Operation cancelled.")
                            | ex ->
                                return Error(ApplicationError.externalService "PolicyStorage.ReadDocument" ex.Message)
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

                            return Error(ApplicationError.cancelled "PolicyStorage.WriteDocument: Operation cancelled.")
                        | ex ->
                            if File.Exists tmpPath then
                                try
                                    File.Delete tmpPath
                                with _ ->
                                    ()

                            return Error(ApplicationError.externalService "PolicyStorage.WriteDocument" ex.Message)
                }
    }
