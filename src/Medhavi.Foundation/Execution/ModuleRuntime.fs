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
open Medhavi.Foundation.Failure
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

type private LifecycleState =
    | Idle
    | Starting
    | Started
    | Stopping
    | Stopped

type private PendingSub =
    {
        Id: Guid
        ConsumerName: string
        Mode: SubscriptionMode
        Handler: EnvelopedEventHandler
    }

type private LifecycleMsg =
    | RegisterStart of (CancellationToken -> TaskResult<unit, StartupError>)
    | RegisterStop of (CancellationToken -> Task<unit>)
    | RegisterReplicaHealth of (unit -> ReplicaRuntime.ReplicaHealthSnapshot)
    | RegisterSubscription of
        consumerName: string *
        mode: SubscriptionMode *
        handler: EnvelopedEventHandler *
        AsyncReplyChannel<Guid>
    | TakeSubscriptionForCancel of Guid * AsyncReplyChannel<SubscriptionHandle option>
    | BeginStart of AsyncReplyChannel<Result<PendingSub list * (CancellationToken -> TaskResult<unit, StartupError>) list, StartupError>>
    | CompleteStart of startedOk: bool * lastError: string option * activeSubs: Map<Guid, SubscriptionHandle>
    | BeginStop of AsyncReplyChannel<(SubscriptionHandle list * (CancellationToken -> Task<unit>) list) option>
    | CompleteStop of AsyncReplyChannel<unit>
    | GetHealthSnapshot of AsyncReplyChannel<LifecycleState * string option * (unit -> ReplicaRuntime.ReplicaHealthSnapshot) list>

/// Per-BC lifecycle coordinator enforcing strict 3-phase boot (bootstrap registers handlers ->
/// Start subscribes consumers before publishers emit -> Stop unsubscribes & drains actors).
type ModuleRuntime =
    {
        ModuleName: string
        Platform: PlatformEnvironment
        RegisterStop: (CancellationToken -> Task<unit>) -> unit
        RegisterStart: (CancellationToken -> TaskResult<unit, StartupError>) -> unit
        RegisterReplicaHealth: (unit -> ReplicaRuntime.ReplicaHealthSnapshot) -> unit
        RegisterDeferredSubscription: string -> SubscriptionMode -> EnvelopedEventHandler -> IDisposable
        Start: CancellationToken -> TaskResult<unit, StartupError>
        Stop: CancellationToken -> Task<unit>
        Health: unit -> Task<ComponentHealth>
    }

let private unsubscribeAllAsync (handles: SubscriptionHandle seq) : Task<unit> =
    task {
        for handle in handles do
            try
                do! handle.Unsubscribe()
            with ex ->
                eprintfn $"[ModuleRuntime] Unsubscribe failed for handle {handle.Id}: {ex.Message}"
    }

let rec private subscribeAllAsync
    (platform: PlatformEnvironment)
    (moduleName: string)
    (ct: CancellationToken)
    (acc: Map<Guid, SubscriptionHandle>)
    (remaining: PendingSub list)
    : TaskResult<Map<Guid, SubscriptionHandle>, StartupError> =
    task {
        match remaining with
        | [] -> return Ok acc
        | sub :: rest ->
            // Non-durable None ensures in-memory projections & replicas replay cleanly from stream start on boot
            // without colliding on shared checkpoint rows across BCs.
            match! platform.EventTransport.Subscribe None sub.Mode None sub.Handler ct with
            | Ok handle -> return! subscribeAllAsync platform moduleName ct (Map.add sub.Id handle acc) rest
            | Error pf ->
                do! unsubscribeAllAsync(Map.values acc)
                return Error(StartupError.InfrastructureFailure(moduleName, ApplicationError.Infrastructure pf))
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

let createModuleRuntime (moduleName: string) (platform: PlatformEnvironment) : ModuleRuntime =
    let agent =
        MailboxProcessor<LifecycleMsg>.Start(fun inbox ->
            // Lifecycle agent stays alive after Stopped so double-Stop, Health-after-Stop, and Start-after-Stop never deadlock.
            let rec loop
                (lifeState: LifecycleState)
                (lastError: string option)
                (starts: (CancellationToken -> TaskResult<unit, StartupError>) list)
                (stops: (CancellationToken -> Task<unit>) list)
                (replicaHealths: (unit -> ReplicaRuntime.ReplicaHealthSnapshot) list)
                (pendingSubs: PendingSub list)
                (activeSubs: Map<Guid, SubscriptionHandle>)
                =
                async {
                    match! inbox.Receive() with
                    | RegisterStart fn ->
                        return! loop lifeState lastError (starts @ [ fn ]) stops replicaHealths pendingSubs activeSubs
                    | RegisterStop fn ->
                        return! loop lifeState lastError starts (fn :: stops) replicaHealths pendingSubs activeSubs
                    | RegisterReplicaHealth fn ->
                        return! loop lifeState lastError starts stops (fn :: replicaHealths) pendingSubs activeSubs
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
                        return! loop lifeState lastError starts stops replicaHealths (pendingSubs @ [ entry ]) activeSubs
                    | TakeSubscriptionForCancel(id, reply) ->
                        let handleOpt = Map.tryFind id activeSubs
                        let remainingPending = pendingSubs |> List.filter(fun s -> s.Id <> id)
                        reply.Reply handleOpt
                        return! loop lifeState lastError starts stops replicaHealths remainingPending (Map.remove id activeSubs)
                    | BeginStart reply ->
                        match lifeState with
                        | Started ->
                            reply.Reply(Ok([], []))
                            return! loop lifeState lastError starts stops replicaHealths pendingSubs activeSubs
                        | Starting
                        | Stopping
                        | Stopped ->
                            reply.Reply(Error(StartupError.InvalidConfiguration(moduleName, $"Cannot Start module in state {lifeState}.")))
                            return! loop lifeState lastError starts stops replicaHealths pendingSubs activeSubs
                        | Idle ->
                            reply.Reply(Ok(pendingSubs, starts))
                            return! loop Starting lastError starts stops replicaHealths pendingSubs activeSubs
                    | CompleteStart(true, _, newActive) ->
                        return! loop Started None starts stops replicaHealths [] newActive
                    | CompleteStart(false, errOpt, _) ->
                        return! loop Idle errOpt starts stops replicaHealths pendingSubs Map.empty
                    | BeginStop reply ->
                        match lifeState with
                        | Stopping
                        | Stopped ->
                            reply.Reply None
                            return! loop lifeState lastError starts stops replicaHealths pendingSubs activeSubs
                        | _ ->
                            reply.Reply(Some(Map.values activeSubs |> Seq.toList, stops))
                            return! loop Stopping lastError starts [] replicaHealths [] Map.empty
                    | CompleteStop reply ->
                        reply.Reply()
                        return! loop Stopped lastError starts [] replicaHealths [] Map.empty
                    | GetHealthSnapshot reply ->
                        reply.Reply(lifeState, lastError, replicaHealths)
                        return! loop lifeState lastError starts stops replicaHealths pendingSubs activeSubs
                }

            loop Idle None [] [] [] [] Map.empty)

    let registerDeferredSubscription
        (consumerName: string)
        (mode: SubscriptionMode)
        (handler: EnvelopedEventHandler)
        : IDisposable =
        let id = agent.PostAndReply(fun ch -> RegisterSubscription(consumerName, mode, handler, ch))

        { new IDisposable with
            member _.Dispose() =
                // Take handle inside mailbox, invoke Unsubscribe OUTSIDE so mailbox never blocks on teardown.
                let handleOpt = agent.PostAndReply(fun ch -> TakeSubscriptionForCancel(id, ch))

                match handleOpt with
                | Some handle ->
                    try
                        handle.Unsubscribe() |> ignore
                    with ex ->
                        eprintfn $"[ModuleRuntime] CancelSubscription failed for '{consumerName}': {ex.Message}"
                | None -> ()
        }

    let start (ct: CancellationToken) : TaskResult<unit, StartupError> =
        task {
            match! agent.PostAndAsyncReply BeginStart |> Async.StartAsTask with
            | Error e -> return Error e
            | Ok([], []) -> return Ok()
            | Ok(pending, starts) ->
                match! subscribeAllAsync platform moduleName ct Map.empty pending with
                | Error e ->
                    agent.Post(CompleteStart(false, Some e.Message, Map.empty))
                    return Error e
                | Ok newActive ->
                    match! runStartsAsync ct starts with
                    | Ok() ->
                        agent.Post(CompleteStart(true, None, newActive))
                        return Ok()
                    | Error e ->
                        // Roll back all active subscriptions and keep pendingSubs intact for retry.
                        do! unsubscribeAllAsync(Map.values newActive)
                        agent.Post(CompleteStart(false, Some e.Message, Map.empty))
                        return Error e
        }

    let stop (ct: CancellationToken) : Task<unit> =
        task {
            match! agent.PostAndAsyncReply BeginStop |> Async.StartAsTask with
            | None -> return ()
            | Some(handles, stopFns) ->
                do! unsubscribeAllAsync handles

                let safeCt = if ct.IsCancellationRequested then CancellationToken.None else ct

                for fn in stopFns do
                    try
                        do! fn safeCt
                    with ex ->
                        eprintfn $"[ModuleRuntime] Stop callback failed in '{moduleName}': {ex.Message}"

                do! agent.PostAndAsyncReply CompleteStop |> Async.StartAsTask
        }

    let health () =
        task {
            let! lifeState, lastErr, replicaProbes = agent.PostAndAsyncReply GetHealthSnapshot |> Async.StartAsTask
            let! dlqRes = platform.DeadLetterQueue.ListAll CancellationToken.None
            let replicas = replicaProbes |> List.rev |> List.map(fun f -> f())

            let poisoned =
                replicas
                |> List.tryPick(fun r ->
                    match r.Readiness with
                    | ReplicaRuntime.Poisoned(err, _) -> Some $"{r.Name}: {err.Message}"
                    | _ -> None)

            let awaiting =
                replicas
                |> List.choose(fun r ->
                    match r.Readiness with
                    | ReplicaRuntime.AwaitingHydration _ -> Some r.Name
                    | _ -> None)

            let quarantinedSummary =
                replicas
                |> List.choose(fun r ->
                    if Map.isEmpty r.Quarantined then
                        None
                    else
                        Some $"{r.Name}({r.Quarantined.Count})")

            let status =
                let awaitingNames = String.concat ", " awaiting
                let quarantinedNames = String.concat ", " quarantinedSummary
                match lifeState, lastErr, poisoned, dlqRes with
                | Stopped, _, _, _ -> HealthStatus.Degraded "Module stopped."
                | _, Some err, _, _ -> HealthStatus.Unhealthy err
                | _, None, Some pErr, _ -> HealthStatus.Unhealthy $"Replica poisoned: {pErr}"
                | Idle, None, None, _
                | Starting, None, None, _ -> HealthStatus.Degraded "Module bootstrapped but not yet started."
                | Started, None, None, _ when not(List.isEmpty awaiting) ->
                    HealthStatus.Degraded $"Awaiting initial hydration for replica(s): {awaitingNames}."
                | Started, None, None, _ when not(List.isEmpty quarantinedSummary) ->
                    HealthStatus.Degraded $"Replica key quarantine active: {quarantinedNames}."
                | Started, None, None, Error pf -> HealthStatus.Degraded $"DLQ health check failed: {pf.Message}"
                | Started, None, None, Ok entries when not(List.isEmpty entries) ->
                    HealthStatus.Degraded $"{entries.Length} dead-letter entry(ies) present."
                | Started, None, None, Ok _ -> HealthStatus.Healthy
                | Stopping, None, None, _ -> HealthStatus.Degraded "Module stopping."

            let replicaDetails =
                replicas
                |> List.map(fun r ->
                    let stateText, summaryObj =
                        match r.Readiness with
                        | ReplicaRuntime.AwaitingHydration sum -> "AwaitingHydration", box sum
                        | ReplicaRuntime.Ready sum -> "Ready", box sum
                        | ReplicaRuntime.Poisoned(err, sum) -> $"Poisoned({err.Message})", box sum

                    let qKeys = r.Quarantined |> Map.keys |> Seq.toList
                    $"replica.{r.Name}", box {| state = stateText; summary = summaryObj; quarantinedKeys = qKeys |})

            return
                {
                    ComponentName = moduleName
                    Status = status
                    LastChecked = platform.Clock()
                    ResponseTime = None
                    Details = (Map [ ("started", box(lifeState = Started)); ("lifecycle", box(sprintf "%A" lifeState)) ] |> fun m -> replicaDetails |> List.fold (fun acc (k, v) -> Map.add k v acc) m)
                }
        }

    {
        ModuleName = moduleName
        Platform = platform
        RegisterStop = fun fn -> agent.Post(RegisterStop fn)
        RegisterStart = fun fn -> agent.Post(RegisterStart fn)
        RegisterReplicaHealth = fun fn -> agent.Post(RegisterReplicaHealth fn)
        RegisterDeferredSubscription = registerDeferredSubscription
        Start = start
        Stop = stop
        Health = health
    }

/// Creates a ReplicaRuntime handle wired into ModuleRuntime (subscription, stop hook, and health probe).
let createReplica<'S>
    (runtime: ModuleRuntime)
    (replicaName: string)
    (mode: SubscriptionMode)
    (poisonScope: ReplicaRuntime.PoisonScope)
    (fold: ReplicaRuntime.ReplicaFold<'S>)
    : ReplicaRuntime.ReplicaHandle<'S> =
    let handle = ReplicaRuntime.create replicaName mode poisonScope runtime.Platform fold
    let _sub = runtime.RegisterDeferredSubscription replicaName mode handle.ApplyLive
    runtime.RegisterReplicaHealth handle.Health
    runtime.RegisterStop(fun _ -> task { handle.Dispose() })
    handle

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
    let dispatchEnvelope (envelope: Envelope) : TaskResult<unit, ApplicationError> =
        let streamName = $"category-{envelope.EventType}"

        runtime.Platform.EventTransport.Publish streamName [ envelope ] ExpectedRevision.Any CancellationToken.None
        |> TaskResult.mapError ApplicationError.Infrastructure
        |> TaskResult.map ignore

    let subscribe
        (filter: EnvelopeFilter)
        (handler: EnvelopeHandler)
        (_ct: CancellationToken)
        : TaskResult<IDisposable, ApplicationError> =
        let consumerName = $"{runtime.ModuleName}.{capabilityPrefix}:{filter}"

        let mode =
            match filter with
            | EnvelopeFilter.All -> SubscriptionMode.All
            | EnvelopeFilter.EventTypes _ -> SubscriptionMode.All
            | EnvelopeFilter.Aggregate s -> SubscriptionMode.Stream s
            | EnvelopeFilter.Capability c -> SubscriptionMode.Stream $"$ce-{c}"

        let adapted: EnvelopedEventHandler =
            fun (ev: EnvelopedEvent) ->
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

                    if not shouldProcess then return Ok() else return! handler ev.Envelope
                }

        TaskResult.return'(runtime.RegisterDeferredSubscription consumerName mode adapted)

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
                                                        Properties = Map [ ("Projection", box projectionName) ]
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

            let handleEnvelope: EnvelopedEventHandler =
                fun (ev: EnvelopedEvent) ->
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
                                ApplicationError.Infrastructure
                                <| InfrastructureError.Serialization
                                    $"{projectionName}: Envelope {envelope.EventId} decode failed: %A{decodeErr}"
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

                                return
                                    applyRes
                                    |> Result.mapError(fun msg ->
                                        ApplicationError.Infrastructure
                                        <| InfrastructureError.ExternalService(projectionName, msg))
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
