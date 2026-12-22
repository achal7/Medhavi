module Medhavi.Infrastructure.DeadLetterQueue

open System
open System.Collections.Immutable
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.Logging

// -------------------- Domain --------------------

/// Dead letter entry for failed events
type DeadLetterEntry<'T> =
    { Id: Guid
      Key: string // unique id for the failure (event id)
      Event: 'T
      FailureReason: string
      FailureTimestamp: DateTimeOffset // when it first failed
      LastAttempt: DateTimeOffset option
      RetryCount: int
      OriginalSource: string
      ProcessingStage: string
      Metadata: Map<string, string> } // extensible metadata

/// Stats for dead letter queue
type DeadLetterStats =
    { TotalEntries: int
      EntriesByReason: Map<string, int>
      EntriesByStage: Map<string, int>
      OldestEntry: DateTimeOffset option
      NewestEntry: DateTimeOffset option }

type ReplayOptions =
    { MaxConcurrency: int option
      MaxRetries: int option
      RemoveOnSuccess: bool option
      RemoveOnMaxRetries: bool option
      CancellationToken: CancellationToken option }

    static member DefaultReplayOptions =
        { MaxConcurrency = None
          MaxRetries = None
          RemoveOnSuccess = Some true
          RemoveOnMaxRetries = Some false
          CancellationToken = None }

type DeadLetterStore<'T> =
    { AddAsync: DeadLetterEntry<'T> -> Task<Result<unit, string>>
      GetAllAsync: unit -> Task<Result<DeadLetterEntry<'T> list, string>>
      GetByIdAsync: Guid -> Task<Result<DeadLetterEntry<'T> option, string>>
      RemoveAsync: Guid -> Task<Result<unit, string>>
      GetStatsAsync: unit -> Task<Result<DeadLetterStats, string>>
      ReplayAsync: (DeadLetterEntry<'T> -> Task<Result<unit, string>>) -> ReplayOptions -> Task<Result<int, string>> }

type private DlqMsg<'T> =
    | Add of DeadLetterEntry<'T> * AsyncReplyChannel<Result<unit, string>>
    | GetAll of AsyncReplyChannel<Result<DeadLetterEntry<'T> list, string>>
    | GetById of Guid * AsyncReplyChannel<Result<DeadLetterEntry<'T> option, string>>
    | Remove of Guid * AsyncReplyChannel<Result<unit, string>>
    | GetStats of AsyncReplyChannel<Result<DeadLetterStats, string>>

// -------------------- Implementation --------------------

/// In-memory dead-letter queue backed by a single MailboxProcessor (eliminates ConcurrentDictionary/Queue TOCTOU races).
let createInMemoryDeadLetterQueue<'T> maxEntries (logger: ILogger option) : DeadLetterStore<'T> =
    let capacity = max 1 maxEntries

    let rec trimToCapacity
        (entries: Map<Guid, DeadLetterEntry<'T>>)
        (orderQueue: ImmutableQueue<Guid>)
        : Map<Guid, DeadLetterEntry<'T>> * ImmutableQueue<Guid> =
        if entries.Count <= capacity || orderQueue.IsEmpty then
            entries, orderQueue
        else
            let oldest = orderQueue.Peek()
            let rest = orderQueue.Dequeue()
            trimToCapacity (Map.remove oldest entries) rest

    let agent =
        MailboxProcessor<DlqMsg<'T>>.Start(fun inbox ->
            let rec loop (entries: Map<Guid, DeadLetterEntry<'T>>) (orderQueue: ImmutableQueue<Guid>) =
                async {
                    let! msg = inbox.Receive()

                    match msg with
                    | Add(entry, reply) ->
                        try
                            let updatedEntries, updatedQueue =
                                match Map.tryFind entry.Id entries with
                                | Some existing ->
                                    let next =
                                        { existing with
                                            RetryCount = existing.RetryCount + 1
                                            LastAttempt = Some DateTimeOffset.UtcNow
                                            FailureReason = entry.FailureReason
                                            ProcessingStage = entry.ProcessingStage
                                            Metadata = entry.Metadata }

                                    Map.add entry.Id next entries, orderQueue
                                | None ->
                                    Map.add entry.Id entry entries, orderQueue.Enqueue(entry.Id)

                            let trimmedEntries, trimmedQueue = trimToCapacity updatedEntries updatedQueue
                            logger |> Option.iter(fun l -> l.LogDebug("InMemoryDeadLetterQueue: added/updated entry {Key}", entry.Key))
                            reply.Reply(Ok())
                            return! loop trimmedEntries trimmedQueue
                        with ex ->
                            logger |> Option.iter(fun l -> l.LogError(ex, "DeadLetter(inmem): add failed"))
                            reply.Reply(Error ex.Message)
                            return! loop entries orderQueue

                    | GetAll reply ->
                        let list =
                            entries
                            |> Map.values
                            |> Seq.toList
                            |> List.sortBy(fun e -> e.FailureTimestamp)

                        reply.Reply(Ok list)
                        return! loop entries orderQueue

                    | GetById(eventId, reply) ->
                        reply.Reply(Ok(Map.tryFind eventId entries))
                        return! loop entries orderQueue

                    | Remove(eventId, reply) ->
                        let updated = Map.remove eventId entries
                        if updated.Count < entries.Count then
                            logger |> Option.iter(fun l -> l.LogDebug("InMemoryDeadLetterQueue: removed entry {Key}", eventId))
                        reply.Reply(Ok())
                        return! loop updated orderQueue

                    | GetStats reply ->
                        let snapshot = entries |> Map.values |> Seq.toList
                        let total = snapshot.Length

                        let byReason =
                            snapshot
                            |> Seq.groupBy(fun e -> e.FailureReason)
                            |> Seq.map(fun (k, g) -> k, Seq.length g)
                            |> Map.ofSeq

                        let byStage =
                            snapshot
                            |> Seq.groupBy(fun e -> e.ProcessingStage)
                            |> Seq.map(fun (k, g) -> k, Seq.length g)
                            |> Map.ofSeq

                        let oldest =
                            if snapshot.IsEmpty then None
                            else Some((snapshot |> Seq.minBy(fun e -> e.FailureTimestamp)).FailureTimestamp)

                        let newest =
                            if snapshot.IsEmpty then None
                            else Some((snapshot |> Seq.maxBy(fun e -> e.FailureTimestamp)).FailureTimestamp)

                        reply.Reply(
                            Ok
                                { TotalEntries = total
                                  EntriesByReason = byReason
                                  EntriesByStage = byStage
                                  OldestEntry = oldest
                                  NewestEntry = newest }
                        )

                        return! loop entries orderQueue
                }

            loop Map.empty ImmutableQueue<Guid>.Empty)

    let addAsync entry = agent.PostAndAsyncReply(fun ch -> Add(entry, ch)) |> Async.StartAsTask
    let getAllAsync () = agent.PostAndAsyncReply GetAll |> Async.StartAsTask
    let getByEventIdAsync eventId = agent.PostAndAsyncReply(fun ch -> GetById(eventId, ch)) |> Async.StartAsTask
    let removeAsync eventId = agent.PostAndAsyncReply(fun ch -> Remove(eventId, ch)) |> Async.StartAsTask
    let getStatsAsync () = agent.PostAndAsyncReply GetStats |> Async.StartAsTask

    let rec attemptReplay
        (processFunction: DeadLetterEntry<'T> -> Task<Result<unit, string>>)
        (entry: DeadLetterEntry<'T>)
        (maxRetries: int)
        (removeOnSuccess: bool)
        (removeOnMaxRetries: bool)
        (attempt: int)
        (ct: CancellationToken)
        : Task<bool> =
        task {
            if ct.IsCancellationRequested || attempt > maxRetries then
                if attempt > maxRetries && removeOnMaxRetries then
                    let! _ = removeAsync entry.Id
                    return false
                else
                    return false
            else
                match! processFunction entry with
                | Ok() ->
                    if removeOnSuccess then
                        let! _ = removeAsync entry.Id
                        return true
                    else
                        return true
                | Error _ ->
                    return! attemptReplay processFunction entry maxRetries removeOnSuccess removeOnMaxRetries (attempt + 1) ct
        }

    let replayAsync (processFunction, replayOptions) =
        task {
            try
                let maxConcurrency = max 1 (defaultArg replayOptions.MaxConcurrency Environment.ProcessorCount)
                let maxRetries = defaultArg replayOptions.MaxRetries Int32.MaxValue
                let removeOnSuccess = defaultArg replayOptions.RemoveOnSuccess true
                let removeOnMaxRetries = defaultArg replayOptions.RemoveOnMaxRetries false
                let ct = defaultArg replayOptions.CancellationToken CancellationToken.None

                match! getAllAsync() with
                | Error e -> return Error e
                | Ok snapshot ->
                    use sem = new SemaphoreSlim(maxConcurrency)

                    let tasks =
                        snapshot
                        |> List.map(fun entry ->
                            task {
                                do! sem.WaitAsync(ct)

                                try
                                    return! attemptReplay processFunction entry maxRetries removeOnSuccess removeOnMaxRetries 1 ct
                                finally
                                    sem.Release() |> ignore
                            })

                    let! outcomes = Task.WhenAll tasks
                    return Ok(outcomes |> Array.filter id |> Array.length)
            with ex ->
                logger |> Option.iter(fun l -> l.LogError(ex, "DeadLetter(inmem): Replay failed"))
                return Error ex.Message
        }

    { AddAsync = addAsync
      GetAllAsync = getAllAsync
      GetByIdAsync = getByEventIdAsync
      RemoveAsync = removeAsync
      GetStatsAsync = getStatsAsync
      ReplayAsync = fun processFn opts -> replayAsync(processFn, opts) }

module DeadLetterHelpers =
    let createEntry<'T>
        (event: 'T)
        (key: string)
        (failureReason: string)
        (processingStage: string)
        (originalSource: string)
        (retryCount: int)
        (metadata: Map<string, string> option)
        =
        { Id = Guid.NewGuid()
          Key = key
          Event = event
          FailureReason = failureReason
          FailureTimestamp = DateTimeOffset.UtcNow
          LastAttempt = None
          RetryCount = retryCount
          OriginalSource = originalSource
          ProcessingStage = processingStage
          Metadata = defaultArg metadata Map.empty }

    let createFromException<'T>
        (event: 'T)
        (key: string)
        (ex: Exception)
        (processingStage: string)
        (originalSource: string)
        (retryCount: int)
        =
        createEntry event key ex.Message processingStage originalSource retryCount None

    let createFromError<'T>
        (event: 'T)
        (key: string)
        (error: string)
        (processingStage: string)
        (originalSource: string)
        (retryCount: int)
        =
        createEntry event key error processingStage originalSource retryCount None
