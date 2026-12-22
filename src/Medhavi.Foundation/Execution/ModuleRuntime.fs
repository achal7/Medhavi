/// Pure functional runtime helpers allowing each BC's Module.fs to compose repositories,
/// event-transport dependencies, and projections solely from Foundation PlatformDeps without referencing Medhavi.Infrastructure.
module Medhavi.Foundation.Execution.ModuleRuntime

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution.AggregateStages
open Medhavi.Foundation.ExecutionContext
open Medhavi.Foundation.Observation

type private RepoMsg<'Agg, 'Id, 'Event when 'Id: comparison> =
    | Get of 'Id * AsyncReplyChannel<Result<'Agg option, RepositoryError>>
    | GetWithVersion of 'Id * AsyncReplyChannel<Result<'Agg option * int option, RepositoryError>>
    | Save of 'Id * int option * 'Agg * 'Event list * AsyncReplyChannel<Result<unit, RepositoryError>>
    | SaveBatch of ('Id * 'Agg * 'Event list) list * AsyncReplyChannel<Result<unit, RepositoryError>>
    | Delete of 'Id * AsyncReplyChannel<Result<unit, RepositoryError>>
    | GetEvents of 'Id * AsyncReplyChannel<Result<'Event list, RepositoryError>>
    | GetEventsByType of ('Event -> bool) * AsyncReplyChannel<Result<'Event list, RepositoryError>>
    | GetAll of AsyncReplyChannel<Result<'Agg list, RepositoryError>>
    | StopRepo of AsyncReplyChannel<unit>

/// Pure MailboxProcessor-backed Repository<'Agg, 'Id, 'Event> matching all 8 Repository fields
/// with real optimistic concurrency checks and immutable per-aggregate event history.
let createManagedRepository<'Agg, 'Id, 'Event when 'Id: comparison>
    ()
    : Repository<'Agg, 'Id, 'Event> * (CancellationToken -> Task<unit>) =
    let agent =
        MailboxProcessor<RepoMsg<'Agg, 'Id, 'Event>>.Start(fun inbox ->
            let rec loop (state: Map<'Id, 'Agg * int>) (eventsById: Map<'Id, 'Event list>) =
                async {
                    match! inbox.Receive() with
                    | StopRepo reply ->
                        reply.Reply()
                        return ()
                    | Get(id, reply) ->
                        reply.Reply(Ok(Map.tryFind id state |> Option.map fst))
                        return! loop state eventsById
                    | GetWithVersion(id, reply) ->
                        match Map.tryFind id state with
                        | Some(agg, ver) -> reply.Reply(Ok(Some agg, Some ver))
                        | None -> reply.Reply(Ok(None, None))

                        return! loop state eventsById
                    | Save(id, expectedVersion, agg, events, reply) ->
                        let currentVersionOpt = Map.tryFind id state |> Option.map snd

                        match expectedVersion, currentVersionOpt with
                        | Some expected, Some current when expected <> current ->
                            reply.Reply(
                                Error(
                                    RepositoryError.ConcurrencyConflict
                                        $"Expected version {expected}, found {current}."
                                )
                            )

                            return! loop state eventsById
                        | Some expected, None ->
                            reply.Reply(
                                Error(
                                    RepositoryError.ConcurrencyConflict
                                        $"Expected version {expected}, aggregate not found."
                                )
                            )

                            return! loop state eventsById
                        | _ ->
                            let baseVer = currentVersionOpt |> Option.defaultValue 0
                            let nextVer = baseVer + max 1 events.Length
                            let prevEvents = Map.tryFind id eventsById |> Option.defaultValue []
                            reply.Reply(Ok())

                            return!
                                loop (Map.add id (agg, nextVer) state) (Map.add id (prevEvents @ events) eventsById)
                    | SaveBatch(items, reply) ->
                        let nextState, nextEvents =
                            items
                            |> List.fold
                                (fun (sAcc, eAcc) (id, agg, evts) ->
                                    let baseVer = Map.tryFind id sAcc |> Option.map snd |> Option.defaultValue 0
                                    let prevEvts = Map.tryFind id eAcc |> Option.defaultValue []

                                    Map.add id (agg, baseVer + max 1 evts.Length) sAcc,
                                    Map.add id (prevEvts @ evts) eAcc)
                                (state, eventsById)

                        reply.Reply(Ok())
                        return! loop nextState nextEvents
                    | Delete(id, reply) ->
                        reply.Reply(Ok())
                        return! loop (Map.remove id state) (Map.remove id eventsById)
                    | GetEvents(id, reply) ->
                        reply.Reply(Ok(Map.tryFind id eventsById |> Option.defaultValue []))
                        return! loop state eventsById
                    | GetEventsByType(pred, reply) ->
                        let matching = eventsById |> Map.values |> Seq.collect id |> Seq.filter pred |> Seq.toList

                        reply.Reply(Ok matching)
                        return! loop state eventsById
                    | GetAll reply ->
                        reply.Reply(Ok(state |> Map.values |> Seq.map fst |> Seq.toList))
                        return! loop state eventsById
                }

            loop Map.empty Map.empty)

    let repo: Repository<'Agg, 'Id, 'Event> =
        {
            Get = fun id -> agent.PostAndAsyncReply(fun ch -> Get(id, ch)) |> Async.StartAsTask
            GetWithVersion = fun id -> agent.PostAndAsyncReply(fun ch -> GetWithVersion(id, ch)) |> Async.StartAsTask
            Save =
                fun (id, ver, agg, evts) ->
                    agent.PostAndAsyncReply(fun ch -> Save(id, ver, agg, evts, ch)) |> Async.StartAsTask
            SaveBatch = fun items -> agent.PostAndAsyncReply(fun ch -> SaveBatch(items, ch)) |> Async.StartAsTask
            Delete = fun id -> agent.PostAndAsyncReply(fun ch -> Delete(id, ch)) |> Async.StartAsTask
            GetEvents = fun id -> agent.PostAndAsyncReply(fun ch -> GetEvents(id, ch)) |> Async.StartAsTask
            GetEventsByType =
                fun pred -> agent.PostAndAsyncReply(fun ch -> GetEventsByType(pred, ch)) |> Async.StartAsTask
            GetAll = fun () -> agent.PostAndAsyncReply GetAll |> Async.StartAsTask
        }

    let stop (_ct: CancellationToken) = agent.PostAndAsyncReply StopRepo |> Async.StartAsTask

    (repo, stop)

type private LifecycleMsg =
    | RegisterStart of (CancellationToken -> TaskResult<unit, StartupError>)
    | RegisterStop of (CancellationToken -> Task<unit>)
    | RegisterSubscription of
        consumerName: string *
        mode: SubscriptionMode *
        handler: (EnvelopedEvent -> ExecutionContext -> TaskResult<unit, PortFailure>) *
        AsyncReplyChannel<Guid>
    | CancelSubscription of Guid
    | StartAll of CancellationToken * AsyncReplyChannel<Result<unit, StartupError>>
    | StopAll of CancellationToken * AsyncReplyChannel<unit>
    | IsStarted of AsyncReplyChannel<bool>
    | GetLastError of AsyncReplyChannel<string option>
    | ShutdownLifecycle of AsyncReplyChannel<unit>

type private PendingSub =
    {
        Id: Guid
        ConsumerName: string
        Mode: SubscriptionMode
        Handler: EnvelopedEvent -> ExecutionContext -> TaskResult<unit, PortFailure>
    }

/// Per-BC lifecycle coordinator enforcing strict 3-phase boot (bootstrap registers handlers ->
/// Start subscribes consumers before publishers emit -> Stop unsubscribes & drains actors).
type ModuleRuntime =
    {
        ModuleName: string
        Platform: PlatformDeps
        RegisterStop: (CancellationToken -> Task<unit>) -> unit
        RegisterStart: (CancellationToken -> TaskResult<unit, StartupError>) -> unit
        RegisterDeferredSubscription:
            string
                -> SubscriptionMode
                -> (EnvelopedEvent -> ExecutionContext -> TaskResult<unit, PortFailure>)
                -> IDisposable
        Start: CancellationToken -> TaskResult<unit, StartupError>
        Stop: CancellationToken -> Task<unit>
        Health: unit -> Task<ComponentHealth>
    }

let rec private subscribeAllAsync
    (platform: PlatformDeps)
    (moduleName: string)
    (ct: CancellationToken)
    (acc: Map<Guid, SubscriptionHandle>)
    (remaining: PendingSub list)
    : TaskResult<Map<Guid, SubscriptionHandle>, StartupError> =
    task {
        match remaining with
        | [] -> return Ok acc
        | sub :: rest ->
            match! platform.EventTransport.Subscribe sub.ConsumerName sub.Mode None sub.Handler ct with
            | Ok handle -> return! subscribeAllAsync platform moduleName ct (Map.add sub.Id handle acc) rest
            | Error pf -> return Error(StartupError.InfrastructureFailure(moduleName, pf))
    }

let rec private runStartsAsync
    (ct: CancellationToken)
    (remaining: (CancellationToken -> TaskResult<unit, StartupError>) list)
    : TaskResult<unit, StartupError> =
    task {
        match remaining with
        | [] -> return Ok()
        | fn :: rest ->
            match! fn ct with
            | Ok() -> return! runStartsAsync ct rest
            | Error e -> return Error e
    }

let createModuleRuntime (moduleName: string) (platform: PlatformDeps) : ModuleRuntime =
    let agent =
        MailboxProcessor<LifecycleMsg>.Start(fun inbox ->
            let rec loop
                (started: bool)
                (lastError: string option)
                (starts: (CancellationToken -> TaskResult<unit, StartupError>) list)
                (stops: (CancellationToken -> Task<unit>) list)
                (pendingSubs: PendingSub list)
                (activeSubs: Map<Guid, SubscriptionHandle>)
                =
                async {
                    match! inbox.Receive() with
                    | ShutdownLifecycle reply ->
                        reply.Reply()
                        return ()
                    | RegisterStart fn -> return! loop started lastError (starts @ [ fn ]) stops pendingSubs activeSubs
                    | RegisterStop fn -> return! loop started lastError starts (fn :: stops) pendingSubs activeSubs
                    | RegisterSubscription(consumerName, mode, handler, reply) ->
                        let id = Guid.NewGuid()

                        let entry =
                            {
                                Id = id
                                ConsumerName = consumerName
                                Mode = mode
                                Handler = handler
                            }

                        reply.Reply id
                        return! loop started lastError starts stops (pendingSubs @ [ entry ]) activeSubs
                    | CancelSubscription id ->
                        match Map.tryFind id activeSubs with
                        | Some h ->
                            try
                                do! h.Unsubscribe() |> Async.AwaitTask
                            with _ ->
                                ()
                        | None -> ()

                        let remainingPending = pendingSubs |> List.filter(fun s -> s.Id <> id)
                        return! loop started lastError starts stops remainingPending (Map.remove id activeSubs)
                    | StartAll(ct, reply) ->
                        if started then
                            reply.Reply(Ok())
                            return! loop started lastError starts stops pendingSubs activeSubs
                        else
                            let! subRes =
                                subscribeAllAsync platform moduleName ct activeSubs pendingSubs |> Async.AwaitTask

                            match subRes with
                            | Error e ->
                                reply.Reply(Error e)
                                return! loop false (Some e.Message) starts stops pendingSubs activeSubs
                            | Ok newActive ->
                                let! startRes = runStartsAsync ct starts |> Async.AwaitTask

                                match startRes with
                                | Ok() ->
                                    reply.Reply(Ok())
                                    return! loop true None starts stops [] newActive
                                | Error e ->
                                    reply.Reply(Error e)
                                    return! loop false (Some e.Message) starts stops [] newActive
                    | StopAll(ct, reply) ->
                        for handle in Map.values activeSubs do
                            try
                                do! handle.Unsubscribe() |> Async.AwaitTask
                            with _ ->
                                ()

                        for fn in stops do
                            try
                                do! fn ct |> Async.AwaitTask
                            with _ ->
                                ()

                        reply.Reply()
                        return! loop false lastError starts [] [] Map.empty
                    | IsStarted reply ->
                        reply.Reply started
                        return! loop started lastError starts stops pendingSubs activeSubs
                    | GetLastError reply ->
                        reply.Reply lastError
                        return! loop started lastError starts stops pendingSubs activeSubs
                }

            loop false None [] [] [] Map.empty)

    let registerDeferredSubscription
        (consumerName: string)
        (mode: SubscriptionMode)
        (handler: EnvelopedEvent -> ExecutionContext -> TaskResult<unit, PortFailure>)
        : IDisposable =
        let id = agent.PostAndReply(fun ch -> RegisterSubscription(consumerName, mode, handler, ch))

        { new IDisposable with
            member _.Dispose() = agent.Post(CancelSubscription id)
        }

    let start ct = agent.PostAndAsyncReply(fun ch -> StartAll(ct, ch)) |> Async.StartAsTask

    let stop ct =
        task {
            do! agent.PostAndAsyncReply(fun ch -> StopAll(ct, ch)) |> Async.StartAsTask
            do! agent.PostAndAsyncReply ShutdownLifecycle |> Async.StartAsTask
        }

    let health () =
        task {
            let! isStarted = agent.PostAndAsyncReply IsStarted |> Async.StartAsTask
            let! lastErr = agent.PostAndAsyncReply GetLastError |> Async.StartAsTask
            let! dlqRes = platform.DeadLetterQueue.ListAll CancellationToken.None

            let status =
                match isStarted, lastErr, dlqRes with
                | _, Some err, _ -> HealthStatus.Unhealthy err
                | false, None, _ -> HealthStatus.Degraded "Module bootstrapped but not yet started."
                | true, None, Error pf -> HealthStatus.Degraded $"DLQ health check failed: {pf.Message}"
                | true, None, Ok entries when not(List.isEmpty entries) ->
                    HealthStatus.Degraded $"{entries.Length} dead-letter entry(ies) present."
                | true, None, Ok _ -> HealthStatus.Healthy

            return
                {
                    ComponentName = moduleName
                    Status = status
                    LastChecked = platform.Clock()
                    ResponseTime = None
                    Details = Map [ "started", box isStarted ]
                }
        }

    {
        ModuleName = moduleName
        Platform = platform
        RegisterStop = fun fn -> agent.Post(RegisterStop fn)
        RegisterStart = fun fn -> agent.Post(RegisterStart fn)
        RegisterDeferredSubscription = registerDeferredSubscription
        Start = start
        Stop = stop
        Health = health
    }

/// Creates a managed Repository registered for shutdown with the BC's ModuleRuntime.
let createRepo<'Agg, 'Id, 'Event when 'Id: comparison> (runtime: ModuleRuntime) : Repository<'Agg, 'Id, 'Event> =
    let repo, stop = createManagedRepository<'Agg, 'Id, 'Event>()
    runtime.RegisterStop stop
    repo

/// Builds EnvelopeStoreDependencies<'Event> directly on top of PlatformDeps.EventTransport,
/// deferring subscriptions until runtime.Start so consumers always subscribe before emitters.
let createTransportDeps<'Event>
    (runtime: ModuleRuntime)
    (capabilityPrefix: string)
    (getEventType: 'Event -> string)
    (serializeEvent: 'Event -> Result<string, string>)
    (traceCodec: Codec<DecisionTrace>)
    : EnvelopeStoreDependencies<'Event> =
    let dispatchEnvelope (envelope: Envelope) : Task<unit> =
        task {
            let streamName = $"category-{envelope.EventType}"

            match!
                runtime.Platform.EventTransport.Publish
                    streamName
                    [ envelope ]
                    ExpectedRevision.Any
                    CancellationToken.None
            with
            | Ok _ -> return ()
            | Error pf ->
                return
                    raise(
                        InvalidOperationException(
                            $"EventTransport.Publish failed for '{envelope.EventType}': {pf.Message}"
                        )
                    )
        }

    let subscribe
        (filter: EnvelopeFilter)
        (handler: Envelope -> Task<unit>)
        (_ct: CancellationToken)
        : Task<IDisposable> =
        let consumerName = $"{runtime.ModuleName}.{capabilityPrefix}:{filter}"

        let mode =
            match filter with
            | EnvelopeFilter.All -> SubscriptionMode.All
            | EnvelopeFilter.EventTypes _ -> SubscriptionMode.All
            | EnvelopeFilter.Aggregate s -> SubscriptionMode.Stream s
            | EnvelopeFilter.Capability c -> SubscriptionMode.Stream $"$ce-{c}"

        let adapted (ev: EnvelopedEvent) (_execCtx: ExecutionContext) : TaskResult<unit, PortFailure> =
            task {
                let shouldProcess =
                    match filter with
                    | EventTypes types ->
                        List.contains ev.Envelope.EventType types
                        || (let agg = Envelope.tryGetAggregateType ev.Envelope |> Option.defaultValue ""
                            not(String.IsNullOrWhiteSpace agg) && List.contains agg types)
                    | Aggregate s ->
                        let agg = Envelope.tryGetAggregateType ev.Envelope |> Option.defaultValue ""
                        agg = s || ev.Envelope.AggregateType = s
                    | _ -> true

                if not shouldProcess then
                    return Ok()
                else
                    try
                        do! handler ev.Envelope
                        return Ok()
                    with
                    | :? OperationCanceledException ->
                        return Error(PortFailure.Cancelled(consumerName, "Handler cancelled."))
                    | ex -> return Error(PortFailure.Unavailable(consumerName, ex.Message))
            }

        Task.FromResult(runtime.RegisterDeferredSubscription consumerName mode adapted)

    {
        GetEventType = getEventType
        SerializeEvent = serializeEvent
        DispatchEnvelope = dispatchEnvelope
        TraceCodec = traceCodec
        Subscribe = subscribe
    }

type private ProjMsg<'Event, 'Entity, 'Id when 'Id: comparison> =
    | ApplyEvent of
        ev: 'Event *
        msgId: Guid *
        correlationId: Guid option *
        causationId: Guid option *
        globalPos: int64 option *
        reply: AsyncReplyChannel<Result<unit, string>>
    | GetAll of AsyncReplyChannel<'Entity list>
    | GetById of 'Id * AsyncReplyChannel<'Entity option>
    | ExistsItem of 'Id * AsyncReplyChannel<bool>
    | FilterItems of ('Entity -> bool) * AsyncReplyChannel<'Entity list>
    | SubscribeListener of (obj -> unit) * AsyncReplyChannel<Guid>
    | UnsubscribeListener of Guid
    | GetStats of AsyncReplyChannel<ProjectionStats>
    | StopProj of AsyncReplyChannel<unit>

/// Pure functional CreateQueryService factory backed by ModuleRuntime (zero OOP class,
/// zero Event<'T>(), zero mutable fields, zero ref cells, deferred Start, commit-before-notify).
let createProjectionFactory<'Event, 'Entity, 'Id when 'Id: comparison>
    (runtime: ModuleRuntime)
    (eventCodec: Codec<'Event>)
    : CreateQueryService<'Event, 'Entity, 'Id> =
    fun applyFn validEventTypes initialState projectionName ->
        taskResult {
            let agent =
                MailboxProcessor<ProjMsg<'Event, 'Entity, 'Id>>.Start(fun inbox ->
                    let rec loop
                        (state: Map<'Id, 'Entity>)
                        (stats: ProjectionStats)
                        (lastPos: int64 option)
                        (listeners: Map<Guid, obj -> unit>)
                        =
                        async {
                            match! inbox.Receive() with
                            | StopProj reply ->
                                reply.Reply()
                                return ()
                            | ApplyEvent(ev, msgId, corrId, causeId, gpOpt, reply) ->
                                let alreadySeenByPos =
                                    match lastPos, gpOpt with
                                    | Some lp, Some gp -> gp <= lp
                                    | _ -> false

                                if alreadySeenByPos then
                                    reply.Reply(Ok())
                                    return! loop state stats lastPos listeners
                                else
                                    try
                                        let newState = applyFn state ev

                                        let nextPos =
                                            match lastPos, gpOpt with
                                            | Some lp, Some gp -> Some(max lp gp)
                                            | None, Some gp -> Some gp
                                            | lp, None -> lp

                                        let newStats =
                                            { stats with
                                                EventsProcessed = stats.EventsProcessed + 1L
                                                ItemCount = int64 newState.Count
                                                LastUpdated = runtime.Platform.Clock()
                                                LastMessageId = Some msgId
                                                LastCorrelationId = corrId
                                                LastCausationId = causeId
                                                MailboxSize = inbox.CurrentQueueLength
                                            }

                                        reply.Reply(Ok())

                                        for listener in Map.values listeners do
                                            try
                                                listener(box ev)
                                            with notifyEx ->
                                                runtime.Platform.Telemetry
                                                    {
                                                        EventId = msgId
                                                        Severity = TelemetrySeverity.Warning
                                                        Message =
                                                            $"Projection '{projectionName}' listener failed: {notifyEx.Message}"
                                                        CausationId =
                                                            causeId
                                                            |> Option.bind(fun g ->
                                                                CorrelationId.fromString(g.ToString()))
                                                        CorrelationId =
                                                            corrId
                                                            |> Option.bind(fun g ->
                                                                CorrelationId.fromString(g.ToString()))
                                                        TraceId = None
                                                        SpanId = None
                                                        Properties = Map [ "Projection", box projectionName ]
                                                        Timestamp = runtime.Platform.Clock()
                                                    }

                                        return! loop newState newStats nextPos listeners
                                    with ex ->
                                        let errStats =
                                            { stats with
                                                LastError = Some ex.Message
                                                MailboxSize = inbox.CurrentQueueLength
                                            }

                                        reply.Reply(Error ex.Message)
                                        return! loop state errStats lastPos listeners

                            | GetAll reply ->
                                reply.Reply(state |> Map.values |> Seq.toList)
                                return! loop state stats lastPos listeners
                            | GetById(id, reply) ->
                                reply.Reply(Map.tryFind id state)
                                return! loop state stats lastPos listeners
                            | ExistsItem(id, reply) ->
                                reply.Reply(Map.containsKey id state)
                                return! loop state stats lastPos listeners
                            | FilterItems(pred, reply) ->
                                reply.Reply(state |> Map.values |> Seq.filter pred |> Seq.toList)
                                return! loop state stats lastPos listeners
                            | SubscribeListener(handler, reply) ->
                                let id = Guid.NewGuid()
                                reply.Reply id
                                return! loop state stats lastPos (Map.add id handler listeners)
                            | UnsubscribeListener id -> return! loop state stats lastPos (Map.remove id listeners)
                            | GetStats reply ->
                                reply.Reply
                                    { stats with
                                        MailboxSize = inbox.CurrentQueueLength
                                    }

                                return! loop state stats lastPos listeners
                        }

                    loop initialState ProjectionStats.Default None Map.empty)

            let filterEvents =
                match validEventTypes with
                | EventTypes types -> Set.ofList types
                | _ -> Set.empty

            let handleEnvelope (ev: EnvelopedEvent) (_execCtx: ExecutionContext) : TaskResult<unit, PortFailure> =
                let envelope = ev.Envelope

                let aggType =
                    if not(String.IsNullOrWhiteSpace envelope.AggregateType) then
                        envelope.AggregateType
                    else
                        Envelope.tryGetAggregateType envelope |> Option.defaultValue ""

                let shouldProcess =
                    if Set.isEmpty filterEvents then
                        String.IsNullOrWhiteSpace aggType
                        || String.Equals(aggType, projectionName, StringComparison.OrdinalIgnoreCase)
                    else
                        Set.contains envelope.EventType filterEvents

                if not shouldProcess then
                    TaskResult.return'()
                else
                    match eventCodec.Decode envelope.DataJson with
                    | Error decodeErr ->
                        TaskResult.fail(
                            PortFailure.SerializationFailure(
                                projectionName,
                                $"Envelope {envelope.EventId} decode failed: %A{decodeErr}"
                            )
                        )
                    | Ok domainEvent ->
                        task {
                            let causeId, corrId = Envelope.getCausionAndCorrelationGuid envelope

                            let! applyRes =
                                agent.PostAndAsyncReply(fun ch ->
                                    ApplyEvent(
                                        domainEvent,
                                        EventId.value envelope.EventId,
                                        corrId,
                                        causeId,
                                        ev.Position.GlobalPosition,
                                        ch
                                    ))
                                |> Async.StartAsTask

                            return applyRes |> Result.mapError(fun msg -> PortFailure.Unavailable(projectionName, msg))
                        }

            let consumerName = $"{runtime.ModuleName}.Projection.{projectionName}"
            let subDisposable = runtime.RegisterDeferredSubscription consumerName SubscriptionMode.All handleEnvelope

            let stopProj (_ct: CancellationToken) =
                task {
                    subDisposable.Dispose()
                    do! agent.PostAndAsyncReply StopProj |> Async.StartAsTask
                }

            runtime.RegisterStop stopProj

            let queryService: QueryService<'Entity, 'Id> =
                {
                    GetAll = fun () -> agent.PostAndAsyncReply GetAll |> Async.StartAsTask
                    GetById = fun id -> agent.PostAndAsyncReply(fun ch -> GetById(id, ch)) |> Async.StartAsTask
                    Exists = fun id -> agent.PostAndAsyncReply(fun ch -> ExistsItem(id, ch)) |> Async.StartAsTask
                    Filter = fun pred -> agent.PostAndAsyncReply(fun ch -> FilterItems(pred, ch)) |> Async.StartAsTask
                    SubscribeApiEvents =
                        fun listener ->
                            let id = agent.PostAndReply(fun ch -> SubscribeListener(listener, ch))

                            { new IDisposable with
                                member _.Dispose() = agent.Post(UnsubscribeListener id)
                            }
                }

            let dispose () = subDisposable.Dispose()

            return
                {
                    QueryService = queryService
                    Dispose = dispose
                }
        }
