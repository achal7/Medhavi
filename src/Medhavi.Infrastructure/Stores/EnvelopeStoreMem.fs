module Medhavi.Infrastructure.Stores.EnvelopeStoreMem

open System
open System.Collections.Immutable
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Infrastructure.DeadLetterQueue
open Medhavi.Infrastructure.Retry

[<CLIMutable>]
type StoredEvent =
    {
        Envelope: Envelope
        GlobalPosition: int64
        StreamRevision: int64
        CommitPosition: int64
    }

/// Delivery messages for a per-subscriber sequential actor
type private SubscriberDeliveryMsg =
    | Deliver of EnvelopedEvent
    | StopDelivery of drained: TaskCompletionSource<unit>

/// Internal subscriber record
type private Subscriber =
    {
        Id: Guid
        Mode: SubscriptionMode
        Start: Position option
        Handler: EnvelopedEventHandler
        Post: SubscriberDeliveryMsg -> unit
    }

/// Messages for the mailbox agent
type private Msg =
    | Append of
        streamName: string *
        envelopes: Envelope list *
        expected: ExpectedRevision *
        reply: TaskCompletionSource<Result<AppendResult, InfrastructureError>>
    | AppendAtomicOutbox of
        streamName: string *
        envelopes: Envelope list *
        outboxStream: string *
        outboxEnvelopes: Envelope list *
        expected: ExpectedRevision *
        reply: TaskCompletionSource<Result<AppendResult, InfrastructureError>>
    | ReadStream of
        streamName: string *
        position: Position option *
        count: int option *
        reply: TaskCompletionSource<Result<EnvelopedEvent list, InfrastructureError>>
    | ReadAll of
        pos: Position option *
        count: int option *
        reply: TaskCompletionSource<Result<EnvelopedEvent list, InfrastructureError>>
    | ReadLast of
        streamName: string *
        count: int64 option *
        reply: TaskCompletionSource<Result<EnvelopedEvent list, InfrastructureError>>
    | GetLastRevision of streamName: string * reply: TaskCompletionSource<Result<Position option, InfrastructureError>>
    | Subscribe of
        mode: SubscriptionMode *
        start: Position option *
        handler: EnvelopedEventHandler *
        reply: TaskCompletionSource<Result<SubscriptionHandle, InfrastructureError>>
    | Unsubscribe of Guid * TaskCompletionSource<Task<unit>>
    | ClearStream of streamName: string * reply: TaskCompletionSource<Result<unit, InfrastructureError>>
    | Stop of TaskCompletionSource<Task<unit> array>

/// Create an in-memory EnvelopeStoreOps with explicit optional retry (None when wrapped by PlatformAdapters,
/// preventing double-retry), failure handler, and managed Stop handle.
let createEnvelopeStoreMemWithOptions
    (retryConfigOpt: RetryConfig option)
    (onDeliveryFailure: EnvelopedEvent -> int -> string -> Task<unit>)
    : EnvelopeStoreOps * (CancellationToken -> Task<unit>) =
    // State stored strictly inside the mailbox loop: streams map, subscribers map, monotonic global position
    let initialStreams = ImmutableDictionary<string, ImmutableArray<StoredEvent>>.Empty
    let initialSubs = ImmutableDictionary<Guid, Subscriber>.Empty
    let postGate = obj ()
    let mutable isStopped = false
    let mutable stopTaskOpt: Task<unit> option = None

    // Helpers to build Position and EnvelopedEvent
    let positionOf (se: StoredEvent) : Position =
        {
            GlobalPosition = Some se.GlobalPosition
            StreamPosition = Some se.StreamRevision
            CommitPosition = Some se.CommitPosition
        }

    let envelopedOf (readFrom: string) (se: StoredEvent) : EnvelopedEvent =
        {
            Envelope = se.Envelope
            Position = positionOf se
            ReadFrom = Some readFrom
        }

    // Convert ExpectedRevision check into function
    let checkExpected (bucket: ImmutableArray<StoredEvent>) (expected: ExpectedRevision) : bool =
        let lastRevOpt = if bucket.IsEmpty then None else Some(bucket[bucket.Length - 1].StreamRevision)

        match expected with
        | ExpectedRevision.Any -> true
        | ExpectedRevision.NoStream -> lastRevOpt.IsNone
        | ExpectedRevision.StreamRevision r ->
            match lastRevOpt with
            | None -> false
            | Some lr -> lr = r

    // Pure append helper threading monotonic global position without mutable ref cells
    let appendToStream
        (streams: ImmutableDictionary<string, ImmutableArray<StoredEvent>>)
        (nextGlobalPos: int64)
        (streamName: string)
        (envelopes: Envelope list)
        : ImmutableDictionary<string, ImmutableArray<StoredEvent>> * int64 * AppendResult * StoredEvent list =
        let bucket =
            streams.TryGetValue streamName
            |> function
                | true, arr -> arr
                | _ -> ImmutableArray<StoredEvent>.Empty

        let lastRev = if bucket.IsEmpty then -1L else bucket[bucket.Length - 1].StreamRevision

        match envelopes with
        | [] ->
            let lastPos = if bucket.IsEmpty then None else Some(positionOf bucket[bucket.Length - 1])

            let nextRev = if bucket.IsEmpty then None else Some lastRev

            (streams,
             nextGlobalPos,
             {
                 AppendResult.StreamName = streamName
                 AppendResult.Position = lastPos
                 AppendResult.NextExpectedStreamRevision = nextRev
             },
             [])
        | _ ->
            let revItems, finalGlobalPos =
                envelopes
                |> List.fold
                    (fun (acc, gp) env ->
                        let offset = int64(List.length acc)
                        let rev = lastRev + offset + 1L
                        let nextGp = gp + 1L

                        let se =
                            {
                                Envelope = env
                                GlobalPosition = nextGp
                                StreamRevision = rev
                                CommitPosition = nextGp
                            }

                        (se :: acc, nextGp))
                    ([], nextGlobalPos)

            let items = List.rev revItems
            let lastItem = List.last items
            let lastPos = positionOf lastItem
            let nextRev = lastItem.StreamRevision

            let newBucket =
                if bucket.IsEmpty then
                    ImmutableArray.CreateRange(items)
                else
                    bucket.AddRange(items)

            let newStreams = streams.SetItem(streamName, newBucket)

            let appendRes =
                {
                    AppendResult.StreamName = streamName
                    AppendResult.Position = Some lastPos
                    AppendResult.NextExpectedStreamRevision = Some nextRev
                }

            (newStreams, finalGlobalPos, appendRes, items)

    let readStreamEvents
        (streams: ImmutableDictionary<string, ImmutableArray<StoredEvent>>)
        (streamName: string)
        (position: Position option)
        (count: int option)
        : EnvelopedEvent list =
        let bucket =
            streams.TryGetValue streamName
            |> function
                | true, arr -> arr
                | _ -> ImmutableArray<StoredEvent>.Empty

        let startIndex =
            position
            |> Option.map(fun pos ->
                match pos.StreamPosition with
                | Some rev ->
                    bucket |> Seq.tryFindIndex(fun e -> e.StreamRevision > rev) |> Option.defaultValue bucket.Length
                | _ -> 0)
            |> Option.defaultValue 0

        let lastIndex =
            match count with
            | None -> bucket.Length - 1
            | Some maxCount when maxCount <= 0 -> -1
            | Some maxCount -> int(min (int64(bucket.Length - 1)) (int64 startIndex + int64 maxCount - 1L))

        if bucket.IsEmpty || startIndex > lastIndex then
            []
        else
            [ for i in startIndex..lastIndex -> envelopedOf streamName bucket[i] ]

    let readAllEvents
        (streams: ImmutableDictionary<string, ImmutableArray<StoredEvent>>)
        (posOpt: Position option)
        (count: int option)
        : EnvelopedEvent list =
        let all =
            streams
            |> Seq.collect(fun kv -> kv.Value |> Seq.map(fun se -> (kv.Key, se)))
            |> Seq.sortBy(fun (_, se) -> se.GlobalPosition)
            |> Seq.toArray

        let startIdx =
            match posOpt with
            | None -> 0
            | Some p ->
                match p.GlobalPosition with
                | None -> 0
                | Some gp ->
                    Array.tryFindIndex (fun (_, se) -> se.GlobalPosition > gp) all |> Option.defaultValue all.Length

        let lastIdx =
            match count with
            | None -> all.Length - 1
            | Some maxCount when maxCount <= 0 -> -1
            | Some maxCount -> int(min (int64(all.Length - 1)) (int64 startIdx + int64 maxCount - 1L))

        if all.Length = 0 || startIdx >= all.Length || startIdx > lastIdx then
            []
        else
            all[startIdx..lastIdx]
            |> Array.map(fun (s, se) -> envelopedOf s se)
            |> Array.toList

    let notifySubscribers (subs: ImmutableDictionary<Guid, Subscriber>) (events: (string * StoredEvent) list) : unit =
        for (targetStream, se) in events do
            let ev = envelopedOf targetStream se

            for kv in subs do
                let sub = kv.Value

                let deliver =
                    match sub.Mode with
                    | SubscriptionMode.All -> true
                    | SubscriptionMode.Stream s when s = targetStream -> true
                    | _ -> false

                if deliver then
                    sub.Post(Deliver ev)

    let startSubscriberDeliveryAgent
        (handler: EnvelopedEventHandler)
        (ct: CancellationToken)
        : SubscriberDeliveryMsg -> unit =
        let rec deliverWithRetry (ev: EnvelopedEvent) (attempt: int) =
            task {
                try
                    match! handler ev with
                    | Ok() -> ()
                    | Error appErr ->
                        eprintfn
                            $"[EnvelopeStoreMem] Subscriber handler error for EventType={ev.Envelope.EventType} EventId={ev.Envelope.EventId}: {appErr.Message}"
                with
                | :? OperationCanceledException -> ()
                | ex ->
                    match retryConfigOpt with
                    | Some retryConfig when shouldRetry attempt retryConfig ->
                        let delayMs = calculateRetryDelay attempt retryConfig None

                        try
                            do! Task.Delay(delayMs, ct)
                            do! deliverWithRetry ev (attempt + 1)
                        with :? OperationCanceledException ->
                            ()
                    | _ ->
                        try
                            do! onDeliveryFailure ev attempt ex.Message
                        with callbackEx ->
                            eprintfn
                                $"[EnvelopeStoreMem] Delivery failure handler threw for EventId={ev.Envelope.EventId}: {callbackEx.Message} (original: {ex.Message})"
            }

        let deliveryAgent =
            MailboxProcessor<SubscriberDeliveryMsg>.Start(fun subInbox ->
                let rec deliverLoop () =
                    async {
                        let! msg = subInbox.Receive()

                        match msg with
                        | StopDelivery drained ->
                            drained.TrySetResult() |> ignore
                            return ()
                        | Deliver ev ->
                            do! deliverWithRetry ev 1 |> Async.AwaitTask
                            return! deliverLoop()
                    }

                deliverLoop())

        deliveryAgent.Post

    // Agent body
    let agent =
        MailboxProcessor.Start(fun inbox ->
            let rec loop
                (streams: ImmutableDictionary<string, ImmutableArray<StoredEvent>>)
                (subs: ImmutableDictionary<Guid, Subscriber>)
                (nextGlobalPos: int64)
                =
                async {
                    let! msg = inbox.Receive()

                    match msg with
                    | Stop reply ->
                        // Post StopDelivery and fail queued requests inside store.agent; caller awaits drain OUTSIDE
                        // so a draining subscriber calling ReadStream/Publish can never deadlock store.agent.
                        let drainTasks =
                            subs.Values
                            |> Seq.map(fun sub ->
                                let drained = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                                sub.Post(StopDelivery drained)
                                drained.Task)
                            |> Seq.toArray

                        while inbox.CurrentQueueLength > 0 do
                            match! inbox.Receive() with
                            | Append(_, _, _, r)
                            | AppendAtomicOutbox(_, _, _, _, _, r) -> r.TrySetResult(Error(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")) |> ignore
                            | ReadStream(_, _, _, r)
                            | ReadAll(_, _, r)
                            | ReadLast(_, _, r) -> r.TrySetResult(Error(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")) |> ignore
                            | GetLastRevision(_, r) -> r.TrySetResult(Error(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")) |> ignore
                            | Subscribe(_, _, _, r) -> r.TrySetResult(Error(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")) |> ignore
                            | Unsubscribe(_, r) -> r.TrySetResult(Task.FromResult()) |> ignore
                            | ClearStream(_, r) -> r.TrySetResult(Error(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")) |> ignore
                            | Stop r -> r.TrySetResult([||]) |> ignore

                        reply.TrySetResult drainTasks |> ignore
                        return ()

                    | Append(streamName, envelopes, expected, reply) ->
                        try
                            let bucket =
                                streams.TryGetValue streamName
                                |> function
                                    | true, arr -> arr
                                    | _ -> ImmutableArray<StoredEvent>.Empty

                            if not(checkExpected bucket expected) then
                                reply.SetResult(
                                    Error(
                                        InfrastructureError.EventStore(
                                            sprintf "Expected %A for %s" expected streamName
                                        )
                                    )
                                )

                                return! loop streams subs nextGlobalPos

                            // perform append
                            let newStreams, nextGp, appendRes, added =
                                appendToStream streams nextGlobalPos streamName envelopes

                            notifySubscribers subs (added |> List.map(fun se -> streamName, se))
                            reply.SetResult(Ok appendRes)
                            return! loop newStreams subs nextGp
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | AppendAtomicOutbox(streamName, envelopes, outboxStream, outboxEnvelopes, expected, reply) ->
                        try
                            let bucket =
                                streams.TryGetValue streamName
                                |> function
                                    | true, arr -> arr
                                    | _ -> ImmutableArray<StoredEvent>.Empty

                            if not(checkExpected bucket expected) then
                                reply.SetResult(
                                    Error(
                                        InfrastructureError.EventStore(
                                            sprintf "Expected %A for %s" expected streamName
                                        )
                                    )
                                )

                                return! loop streams subs nextGlobalPos

                            // append primary and outbox atomically inside single mailbox turn
                            let streams', gp', appendRes, addedPrimary =
                                appendToStream streams nextGlobalPos streamName envelopes

                            let streams'', gp'', _, addedOutbox =
                                appendToStream streams' gp' outboxStream outboxEnvelopes

                            let combinedEvents =
                                (addedPrimary |> List.map(fun se -> streamName, se))
                                @ (addedOutbox |> List.map(fun se -> outboxStream, se))

                            notifySubscribers subs combinedEvents
                            reply.SetResult(Ok appendRes)
                            return! loop streams'' subs gp''
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | ReadStream(streamName, position, count, reply) ->
                        try
                            let items = readStreamEvents streams streamName position count
                            reply.SetResult(Ok items)
                            return! loop streams subs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | ReadAll(posOpt, count, reply) ->
                        try
                            let items = readAllEvents streams posOpt count
                            reply.SetResult(Ok items)
                            return! loop streams subs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | ReadLast(streamName, countOpt, reply) ->
                        try
                            let bucket =
                                streams.TryGetValue streamName
                                |> function
                                    | true, arr -> arr
                                    | _ -> ImmutableArray<StoredEvent>.Empty

                            let take = defaultArg (Option.map int countOpt) (min 50 bucket.Length)
                            let start = max 0 (bucket.Length - take)

                            let items = [ for i in start .. bucket.Length - 1 -> envelopedOf streamName bucket[i] ]

                            reply.SetResult(Ok items)
                            return! loop streams subs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | GetLastRevision(streamName, reply) ->
                        try
                            let bucket =
                                streams.TryGetValue streamName
                                |> function
                                    | true, arr -> arr
                                    | _ -> ImmutableArray<StoredEvent>.Empty

                            if bucket.IsEmpty then
                                reply.SetResult(Ok None)
                            else
                                reply.SetResult(Ok(Some(positionOf bucket[bucket.Length - 1])))

                            return! loop streams subs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | Subscribe(mode, start, handler, reply) ->
                        try
                            let id = Guid.NewGuid()
                            let postToSubscriber = startSubscriberDeliveryAgent handler CancellationToken.None

                            // Snapshot historical events synchronously before registering live appends
                            // so historical catch-up and live events are strictly ordered without gaps or duplicates.
                            let historicalEvents =
                                match mode with
                                | SubscriptionMode.All -> readAllEvents streams start None
                                | SubscriptionMode.Stream s -> readStreamEvents streams s start None

                            for e in historicalEvents do
                                postToSubscriber(Deliver e)

                            let sub =
                                {
                                    Id = id
                                    Mode = mode
                                    Start = start
                                    Handler = handler
                                    Post = postToSubscriber
                                }

                            let newSubs = subs.Add(id, sub)

                            let handle =
                                {
                                    Id = id
                                    Unsubscribe =
                                        fun () ->
                                            task {
                                                let unsubTcs =
                                                    TaskCompletionSource<Task<unit>>(
                                                        TaskCreationOptions.RunContinuationsAsynchronously
                                                    )

                                                let posted =
                                                    lock postGate (fun () ->
                                                        if isStopped then
                                                            false
                                                        else
                                                            inbox.Post(Unsubscribe(id, unsubTcs))
                                                            true)

                                                if posted then
                                                    let! drainTask = unsubTcs.Task
                                                    do! drainTask
                                            }
                                }

                            reply.SetResult(Ok handle)
                            return! loop streams newSubs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos

                    | Unsubscribe(id, reply) ->
                        let drainTask =
                            match subs.TryGetValue id with
                            | true, sub ->
                                let drained = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
                                sub.Post(StopDelivery drained)
                                drained.Task
                            | _ -> Task.FromResult()

                        let newSubs = subs.Remove id
                        reply.TrySetResult drainTask |> ignore
                        return! loop streams newSubs nextGlobalPos

                    | ClearStream(streamName, reply) ->
                        try
                            let newStreams =
                                if streams.ContainsKey(streamName) then streams.Remove(streamName) else streams

                            reply.SetResult(Ok())
                            return! loop newStreams subs nextGlobalPos
                        with ex ->
                            reply.SetResult(Error(InfrastructureError.EventStore ex.Message))
                            return! loop streams subs nextGlobalPos
                }

            loop initialStreams initialSubs 0L)

    let postResult
        (ct: CancellationToken)
        (cancelMsg: string)
        (mkMsg: TaskCompletionSource<Result<'T, InfrastructureError>> -> Msg)
        : TaskResult<'T, InfrastructureError> =
        if ct.IsCancellationRequested then
            TaskResult.fail(InfrastructureError.Cancelled cancelMsg)
        else
            let tcs =
                TaskCompletionSource<Result<'T, InfrastructureError>>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                )

            let posted =
                lock postGate (fun () ->
                    if isStopped then
                        false
                    else
                        agent.Post(mkMsg tcs)
                        true)

            if posted then
                tcs.Task
            else
                TaskResult.fail(InfrastructureError.Cancelled "EnvelopeStoreMem stopped.")

    let publish
        (streamName: string)
        (envs: Envelope list)
        (expected: ExpectedRevision)
        (ct: CancellationToken)
        : TaskResult<AppendResult, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> Append(streamName, envs, expected, tcs))

    let publishSingle
        (streamName: string)
        (env: Envelope)
        (expected: ExpectedRevision)
        (ct: CancellationToken)
        : TaskResult<AppendResult, InfrastructureError> =
        publish streamName [ env ] expected ct

    let publishAtomicOutbox
        (streamName: string)
        (envs: Envelope list)
        (outboxStream: string)
        (outboxEnvelopes: Envelope list)
        (expected: ExpectedRevision)
        (ct: CancellationToken)
        : TaskResult<AppendResult, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs ->
            AppendAtomicOutbox(streamName, envs, outboxStream, outboxEnvelopes, expected, tcs))

    let readStream
        (streamName: string)
        (position: Position option)
        (count: int option)
        (ct: CancellationToken)
        : TaskResult<EnvelopedEvent list, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> ReadStream(streamName, position, count, tcs))

    let readAll
        (posOpt: Position option)
        (count: int option)
        (ct: CancellationToken)
        : TaskResult<EnvelopedEvent list, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> ReadAll(posOpt, count, tcs))

    let readLast
        (streamName: string)
        (count: int64 option)
        (ct: CancellationToken)
        : TaskResult<EnvelopedEvent list, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> ReadLast(streamName, count, tcs))

    let getLastRevision
        (streamName: string)
        (ct: CancellationToken)
        : TaskResult<Position option, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> GetLastRevision(streamName, tcs))

    let subscribe
        (_consumerName: string option)
        (mode: SubscriptionMode)
        (startPos: Position option)
        (handler: EnvelopedEventHandler)
        (ct: CancellationToken)
        : TaskResult<SubscriptionHandle, InfrastructureError> =
        postResult ct "EnvelopeStoreMem.Subscribe: Cancelled" (fun tcs -> Subscribe(mode, startPos, handler, tcs))

    let clearStream (streamName: string) (ct: CancellationToken) : TaskResult<unit, InfrastructureError> =
        postResult ct "Cancelled" (fun tcs -> ClearStream(streamName, tcs))

    let stop (_ct: CancellationToken) : Task<unit> =
        let stopTask =
            lock postGate (fun () ->
                match stopTaskOpt with
                | Some existing -> existing
                | None ->
                    isStopped <- true
                    let tcs = TaskCompletionSource<Task<unit> array>(TaskCreationOptions.RunContinuationsAsynchronously)
                    agent.Post(Stop tcs)

                    let t =
                        task {
                            let! drainTasks = tcs.Task
                            if drainTasks.Length > 0 then
                                let! (_: unit array) = Task.WhenAll drainTasks
                                return ()
                        }

                    stopTaskOpt <- Some t
                    t)

        stopTask

    let ops =
        {
            Publish = publish
            PublishSingle = publishSingle
            PublishAtomicOutbox = publishAtomicOutbox
            ReadStream = readStream
            ReadAll = readAll
            ReadLast = readLast
            GetLastRevision = getLastRevision
            Subscribe = subscribe
            ClearStream = clearStream
        }

    (ops, stop)

/// Backwards-compatible wrapper accepting a mandatory RetryConfig.
let createEnvelopeStoreMemWithHandler
    (retryConfig: RetryConfig)
    (onDeliveryFailure: EnvelopedEvent -> int -> string -> Task<unit>)
    : EnvelopeStoreOps =
    createEnvelopeStoreMemWithOptions (Some retryConfig) onDeliveryFailure |> fst

/// Default in-memory EnvelopeStoreOps reusing RetryConfig backoff and bounded DeadLetterQueue storage.
let createEnvelopeStoreMem () : EnvelopeStoreOps =
    let dlq = createInMemoryDeadLetterQueue<Envelope> 10000 None

    let defaultFailureHandler (ev: EnvelopedEvent) (attempts: int) (reason: string) : Task<unit> =
        task {
            let entry =
                DeadLetterHelpers.createEntry
                    ev.Envelope
                    (EventId.toString ev.Envelope.EventId)
                    reason
                    "EnvelopeStoreMem.Deliver"
                    ev.Envelope.CapabilityId
                    attempts
                    (Some(Map [ ("EventType", ev.Envelope.EventType) ]))

            match! dlq.AddAsync entry with
            | Ok() ->
                eprintfn
                    $"[EnvelopeStoreMem][DEAD-LETTER] EventType={ev.Envelope.EventType} EventId={ev.Envelope.EventId} Attempts={attempts} Reason={reason}"
            | Error dlqErr ->
                eprintfn
                    $"[EnvelopeStoreMem][DEAD-LETTER-ENQUEUE-FAILED] EventId={ev.Envelope.EventId} DlqError={dlqErr} OriginalReason={reason}"
        }

    createEnvelopeStoreMemWithHandler (RetryConfig.Default()) defaultFailureHandler
