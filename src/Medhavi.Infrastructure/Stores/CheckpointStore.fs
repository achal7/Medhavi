module Medhavi.Infrastructure.Stores.CheckpointStore

open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure

type private CheckpointAgentMsg =
    | LoadCheckpoint of string * AsyncReplyChannel<CheckpointRecord option>
    | SaveCheckpoint of CheckpointRecord * AsyncReplyChannel<Result<unit, InfrastructureError>>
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
                                    InfrastructureError.Database
                                        $"CheckpointStore.Save: Monotonic checkpoint violation for '{record.ConsumerName}': {record.LastGlobalPosition} < {prev.LastGlobalPosition}."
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
                        TaskResult.fail(InfrastructureError.Cancelled "CheckpointStore.Load: Operation cancel")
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
                        TaskResult.fail(InfrastructureError.Cancelled "CheckpointStore.Save: Operation cancelled.")
                    else
                        agent.PostAndAsyncReply(fun reply -> SaveCheckpoint(record, reply)) |> Async.StartAsTask
        }

    let stop (_ct: CancellationToken) = agent.PostAndAsyncReply StopCheckpoint |> Async.StartAsTask

    (ops, stop)

let createInMemoryCheckpointStore () : CheckpointStoreOps = createInMemoryCheckpointStoreManaged() |> fst
