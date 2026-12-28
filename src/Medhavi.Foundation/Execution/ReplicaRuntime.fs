module Medhavi.Foundation.Execution.ReplicaRuntime

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure

/// Explicit ordering token — avoids fabricated 0L versions on versionless streams.
type SnapshotOrderKey =
    | VersionOnly of version: int64
    | AsOfAndVersion of asOf: DateTimeOffset * version: int64
    | AsOfOnly of asOf: DateTimeOffset

/// Lightweight validated snapshot header shared by VersionedSnapshot and SnapshotSummary.
type SnapshotHeader =
    {
        Order: SnapshotOrderKey
        AsOf: DateTimeOffset
        Fingerprint: string option
    }

module SnapshotHeader =
    let create
        (order: SnapshotOrderKey)
        (asOf: DateTimeOffset)
        (fingerprint: string option)
        : Result<SnapshotHeader, ApplicationError> =
        let normalizedOrder =
            match order with
            | VersionOnly v -> VersionOnly v
            | AsOfAndVersion(ts, v) -> AsOfAndVersion(ts.ToUniversalTime(), v)
            | AsOfOnly ts -> AsOfOnly(ts.ToUniversalTime())

        match fingerprint with
        | Some fp when String.IsNullOrWhiteSpace fp ->
            Error(
                ApplicationError.Infrastructure(
                    InfrastructureError.Serialization "Snapshot fingerprint cannot be empty or whitespace."
                )
            )
        | _ ->
            Ok
                {
                    Order = normalizedOrder
                    AsOf = asOf.ToUniversalTime()
                    Fingerprint = fingerprint
                }

/// Immutable version-pinned snapshot value (functorial in 'View).
type VersionedSnapshot<'View> =
    { Header: SnapshotHeader; Value: 'View }

/// Strict 3-way merge outcome preventing silent non-commutative overwrites on conflicting equal versions.
type MergeDecision =
    | KeepExisting
    | AcceptNewer
    | Conflicting of reason: string

/// Honest summary of a replica's state (never synthesizes a Frankenstein maxVersion + maxAsOf pair).
type SnapshotSummary =
    | Empty
    | Single of SnapshotHeader
    | Keyed of entryCount: int * latestByOrder: SnapshotHeader

/// Coproduct FSM ensuring Poisoned drops the full 'S payload from heap and cannot be ambiguous with Ready.
type ReplicaCellState<'S> =
    | AwaitingHydration of current: 'S
    | Ready of current: 'S
    | Poisoned of error: ApplicationError * lastSummary: SnapshotSummary

/// Distinguishes unhydrated reads from hydrated-and-empty reads on TryPeek.
type ReplicaRead<'T> =
    | NotHydrated of partial: 'T
    | Hydrated of 'T

type ReplicaHealthSnapshot =
    {
        Name: string
        Readiness: ReplicaCellState<SnapshotSummary>
        Quarantined: Map<string, ApplicationError>
    }

type PoisonScope =
    | WholeReplica
    | PerKeyQuarantine

module SnapshotOrder =
    let private compareOrderKey (existing: SnapshotOrderKey) (candidate: SnapshotOrderKey) : int option =
        match existing, candidate with
        | VersionOnly e, VersionOnly c -> Some(compare e c)
        | AsOfAndVersion(et, ev), AsOfAndVersion(ct, cv) ->
            let byTime = compare et ct
            Some(if byTime <> 0 then byTime else compare ev cv)
        | AsOfOnly e, AsOfOnly c -> Some(compare e c)
        | _ -> None

    /// Monotonic version comparison with fingerprint conflict detection (fails closed on equal version + mismatched fingerprint).
    let compareVersionWithFingerprint (existing: SnapshotHeader) (candidate: SnapshotHeader) : MergeDecision =
        match compareOrderKey existing.Order candidate.Order with
        | None -> Conflicting $"Incompatible SnapshotOrderKey: existing={existing.Order}, candidate={candidate.Order}."
        | Some c when c > 0 -> KeepExisting
        | Some c when c < 0 -> AcceptNewer
        | Some _ ->
            match existing.Fingerprint, candidate.Fingerprint with
            | Some efp, Some cfp when efp = cfp -> KeepExisting
            | None, None -> KeepExisting
            | efp, cfp ->
                Conflicting
                    $"Conflicting snapshot at equal order {existing.Order}: existing fingerprint={efp}, candidate fingerprint={cfp}."

/// Safe JSON decode wrapper guarding against Foundation.Codec.json returning Ok null for "null" JSON.
let decodeNonNull<'Raw> (codec: Codec<'Raw>) (json: string) : Result<'Raw, ApplicationError> =
    match codec.Decode json with
    | Error decErr ->
        Error(
            ApplicationError.Infrastructure(
                InfrastructureError.Serialization $"Decode failed for {typeof<'Raw>.Name}: %A{decErr}"
            )
        )
    | Ok value when isNull(box value) ->
        Error(
            ApplicationError.Infrastructure(
                InfrastructureError.Serialization $"Decoded null payload for {typeof<'Raw>.Name}."
            )
        )
    | Ok value -> Ok value

/// PURE Layer E fold contract (zero Task, Thread, MailboxProcessor, or EventTransport).
type ReplicaFold<'S> =
    {
        Initial: 'S
        Apply: 'S -> EnvelopedEvent -> Result<'S, ApplicationError>
        Summarize: 'S -> SnapshotSummary
    }

type KeyedSnapshotSpec<'Key, 'Raw, 'View when 'Key: comparison> =
    {
        EventType: string
        Codec: Codec<'Raw>
        ExtractKeyAndHeader: EnvelopedEvent -> 'Raw -> Result<'Key * SnapshotHeader, ApplicationError>
        Compare: SnapshotHeader -> SnapshotHeader -> MergeDecision
        Project: EnvelopedEvent -> 'Raw -> Result<'View, ApplicationError>
    }

module ReplicaFold =
    let private summarizeKeyed (entries: Map<'Key, VersionedSnapshot<'View>>) : SnapshotSummary =
        if Map.isEmpty entries then
            Empty
        else
            let winner = entries |> Map.values |> Seq.map(fun s -> s.Header) |> Seq.maxBy(fun h -> h.Order)

            Keyed(entries.Count, winner)

    let ofKeyedSnapshot
        (spec: KeyedSnapshotSpec<'Key, 'Raw, 'View>)
        : ReplicaFold<Map<'Key, VersionedSnapshot<'View>>> =
        {
            Initial = Map.empty
            Apply =
                fun state ev ->
                    if ev.Envelope.EventType <> spec.EventType then
                        Ok state
                    else
                        decodeNonNull spec.Codec ev.Envelope.DataJson
                        |> Result.bind(fun raw ->
                            spec.ExtractKeyAndHeader ev raw
                            |> Result.bind(fun (key, header) ->
                                match Map.tryFind key state with
                                | Some existing ->
                                    match spec.Compare existing.Header header with
                                    | KeepExisting -> Ok state
                                    | Conflicting reason ->
                                        Error(ApplicationError.Domain(DomainError.conflict reason))
                                    | AcceptNewer ->
                                        spec.Project ev raw
                                        |> Result.map(fun view -> Map.add key { Header = header; Value = view } state)
                                | None ->
                                    spec.Project ev raw
                                    |> Result.map(fun view -> Map.add key { Header = header; Value = view } state)))
            Summarize = summarizeKeyed
        }

    let ofSingleSnapshot (spec: KeyedSnapshotSpec<unit, 'Raw, 'View>) : ReplicaFold<VersionedSnapshot<'View> option> =
        let keyedFold = ofKeyedSnapshot spec

        {
            Initial = None
            Apply =
                fun state ev ->
                    let asMap =
                        match state with
                        | None -> Map.empty
                        | Some snap -> Map.add () snap Map.empty

                    keyedFold.Apply asMap ev |> Result.map(Map.tryFind())
            Summarize =
                function
                | None -> Empty
                | Some snap -> Single snap.Header
        }

let quarantineKeyOf (ev: EnvelopedEvent) : string =
    if not(String.IsNullOrWhiteSpace ev.Envelope.AggregateId) then
        ev.Envelope.AggregateId
    else
        EventId.toString ev.Envelope.EventId

/// Pure cell transition helper (unit-testable with zero threads, Tasks, or EventTransport).
/// On PerKeyQuarantine, non-retryable errors isolate only the offending key while keeping healthy state served,
/// and a subsequent valid event for that same key clears the quarantine entry automatically (self-healing).
let applyEventToCell
    (poisonScope: PoisonScope)
    (fold: ReplicaFold<'S>)
    (cell: ReplicaCellState<'S>)
    (quarantined: Map<string, ApplicationError>)
    (ev: EnvelopedEvent)
    (markReady: bool)
    : ReplicaCellState<'S> * Map<string, ApplicationError> * Result<unit, ApplicationError> =
    match cell with
    | Poisoned(existingErr, _) -> cell, quarantined, Error existingErr
    | AwaitingHydration current
    | Ready current ->
        let key = quarantineKeyOf ev

        match fold.Apply current ev with
        | Ok next ->
            let nextCell =
                if markReady then
                    Ready next
                else
                    match cell with
                    | Ready _ -> Ready next
                    | _ -> AwaitingHydration next

            let nextQuarantined =
                if Map.containsKey key quarantined then Map.remove key quarantined else quarantined

            nextCell, nextQuarantined, Ok()
        | Error err when not(ApplicationError.isRetryable err) && poisonScope = WholeReplica ->
            Poisoned(err, fold.Summarize current), quarantined, Error err
        | Error err when not(ApplicationError.isRetryable err) && poisonScope = PerKeyQuarantine ->
            let nextCell = if markReady then Ready current else cell
            nextCell, Map.add key err quarantined, Error err
        | Error err -> cell, quarantined, Error err

type ReplicaHandle<'S> =
    {
        GetState: CancellationToken -> TaskResult<'S, ApplicationError>
        TryPeek: unit -> Result<ReplicaRead<'S>, ApplicationError>
        Health: unit -> ReplicaHealthSnapshot
        ApplyLive: EnvelopedEvent -> TaskResult<unit, ApplicationError>
        Dispose: unit -> unit
    }

type private CellBox<'T when 'T: not struct>(initial: 'T) =
    let mutable value: 'T = initial
    member _.Read() = Volatile.Read<'T>(&value)
    member _.Write(next: 'T) = Volatile.Write<'T>(&value, next)

type private ReplicaMsg<'S> =
    | ApplyLiveMsg of EnvelopedEvent * AsyncReplyChannel<Result<unit, ApplicationError>>
    | EnsureHydratedMsg of AsyncReplyChannel<Result<'S, ApplicationError>>
    | StopReplicaMsg of AsyncReplyChannel<unit>

let private defaultPageSize = 500

let private hydratePaged
    (platform: PlatformEnvironment)
    (mode: SubscriptionMode)
    (poisonScope: PoisonScope)
    (fold: ReplicaFold<'S>)
    (initialState: ReplicaCellState<'S>)
    (initialQuarantined: Map<string, ApplicationError>)
    (ct: CancellationToken)
    : Task<ReplicaCellState<'S> * Map<string, ApplicationError> * Result<'S, ApplicationError>> =
    let rec loop (cursor: Position option) (cell: ReplicaCellState<'S>) (quarantined: Map<string, ApplicationError>) =
        task {
            if ct.IsCancellationRequested then
                return cell, quarantined, Error(ApplicationError.cancelled "Replica hydration cancelled.")
            else
                let! pageRes =
                    match mode with
                    | SubscriptionMode.Stream streamName ->
                        platform.EventTransport.ReadStream streamName cursor (Some defaultPageSize) ct
                    | SubscriptionMode.All -> platform.EventTransport.ReadAll cursor (Some defaultPageSize) ct

                match pageRes with
                | Error infraErr -> return cell, quarantined, Error(ApplicationError.Infrastructure infraErr)
                | Ok batch ->
                    let foldedCell, nextQuarantined, fatalErrOpt =
                        batch
                        |> List.fold
                            (fun (st, qAcc, errAcc) ev ->
                                match errAcc with
                                | Some _ -> st, qAcc, errAcc
                                | None ->
                                    match applyEventToCell poisonScope fold st qAcc ev false with
                                    | nextSt, nextQ, Ok() -> nextSt, nextQ, None
                                    | nextSt, nextQ, Error e ->
                                        if poisonScope = PerKeyQuarantine && not(ApplicationError.isRetryable e) then
                                            nextSt, nextQ, None
                                        else
                                            nextSt, nextQ, Some e)
                            (cell, quarantined, None)

                    match fatalErrOpt with
                    | Some err -> return foldedCell, nextQuarantined, Error err
                    | None when batch.Length < defaultPageSize ->
                        match foldedCell with
                        | Poisoned(err, _) -> return foldedCell, nextQuarantined, Error err
                        | AwaitingHydration value
                        | Ready value -> return Ready value, nextQuarantined, Ok value
                    | None ->
                        let nextCursor = batch |> List.tryLast |> Option.map(fun e -> e.Position)
                        return! loop nextCursor foldedCell nextQuarantined
        }

    loop None initialState initialQuarantined

/// Creates a hybrid replica (single-writer MailboxProcessor + wait-free Volatile.Read snapshot reads).
let create
    (name: string)
    (mode: SubscriptionMode)
    (poisonScope: PoisonScope)
    (platform: PlatformEnvironment)
    (fold: ReplicaFold<'S>)
    : ReplicaHandle<'S> =
    let box = CellBox<ReplicaCellState<'S>>(AwaitingHydration fold.Initial)
    let quarantinedBox = CellBox<Map<string, ApplicationError>>(Map.empty)
    let disposeCts = new CancellationTokenSource()
    let mutable stopped = 0

    let agent =
        MailboxProcessor<ReplicaMsg<'S>>.Start(fun inbox ->
            let rec loop () =
                async {
                    match! inbox.Receive() with
                    | StopReplicaMsg reply ->
                        reply.Reply()
                        return ()
                    | ApplyLiveMsg(ev, reply) ->
                        let nextCell, nextQ, res =
                            applyEventToCell poisonScope fold (box.Read()) (quarantinedBox.Read()) ev true

                        box.Write nextCell
                        quarantinedBox.Write nextQ
                        reply.Reply res
                        return! loop()
                    | EnsureHydratedMsg reply ->
                        match box.Read() with
                        | Ready value ->
                            reply.Reply(Ok value)
                            return! loop()
                        | Poisoned(err, _) ->
                            reply.Reply(Error err)
                            return! loop()
                        | AwaitingHydration _ as current ->
                            let curQ = quarantinedBox.Read()

                            let! nextCell, nextQ, res =
                                task {
                                    try
                                        return! hydratePaged platform mode poisonScope fold current curQ disposeCts.Token
                                    with
                                    | :? OperationCanceledException ->
                                        return
                                            current,
                                            curQ,
                                            Error(ApplicationError.cancelled $"Replica '{name}' hydration cancelled.")
                                    | ex -> return current, curQ, Error(ApplicationError.fromException ex)
                                }
                                |> Async.AwaitTask

                            box.Write nextCell
                            quarantinedBox.Write nextQ
                            reply.Reply res
                            return! loop()
                }

            loop())

    let tryPeek () : Result<ReplicaRead<'S>, ApplicationError> =
        match box.Read() with
        | AwaitingHydration s -> Ok(NotHydrated s)
        | Ready s -> Ok(Hydrated s)
        | Poisoned(err, _) -> Error err

    let getState (callerCt: CancellationToken) : TaskResult<'S, ApplicationError> =
        if callerCt.IsCancellationRequested then
            TaskResult.fail(ApplicationError.cancelled $"Replica '{name}': Operation cancelled.")
        else
            match box.Read() with
            | Ready s -> TaskResult.return' s
            | Poisoned(err, _) -> TaskResult.fail err
            | AwaitingHydration _ ->
                if Volatile.Read(&stopped) = 1 then
                    TaskResult.fail(
                        ApplicationError.Infrastructure(
                            InfrastructureError.NotReady(name, "Replica stopped before hydration completed.")
                        )
                    )
                else
                    task {
                        try
                            let t = agent.PostAndAsyncReply EnsureHydratedMsg |> Async.StartAsTask
                            return! t.WaitAsync callerCt
                        with :? OperationCanceledException ->
                            return
                                Error(
                                    ApplicationError.cancelled
                                        $"Replica '{name}': Operation cancelled while awaiting hydration."
                                )
                    }

    let applyLive (ev: EnvelopedEvent) : TaskResult<unit, ApplicationError> =
        if Volatile.Read(&stopped) = 1 then
            TaskResult.fail(ApplicationError.Infrastructure(InfrastructureError.NotReady(name, "Replica is stopped.")))
        else
            agent.PostAndAsyncReply(fun ch -> ApplyLiveMsg(ev, ch)) |> Async.StartAsTask

    let health () : ReplicaHealthSnapshot =
        let summaryState =
            match box.Read() with
            | AwaitingHydration s -> AwaitingHydration(fold.Summarize s)
            | Ready s -> Ready(fold.Summarize s)
            | Poisoned(err, lastSummary) -> Poisoned(err, lastSummary)

        {
            Name = name
            Readiness = summaryState
            Quarantined = quarantinedBox.Read()
        }

    let dispose () =
        if Interlocked.Exchange(&stopped, 1) = 0 then
            disposeCts.Cancel()

            try
                agent.PostAndAsyncReply StopReplicaMsg |> Async.RunSynchronously
            with _ ->
                ()

    {
        GetState = getState
        TryPeek = tryPeek
        Health = health
        ApplyLive = applyLive
        Dispose = dispose
    }
