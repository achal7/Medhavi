module Medhavi.Foundation.Execution.AggregateStages

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.FSharp.Reflection
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Observation
open Medhavi.Foundation.Failure
open Medhavi.Foundation.ExecutionContext
open Medhavi.Common

/// A function that enriches ArchitecturalKnowledge with domain‑specific context.
/// Receives the command and the base knowledge; returns enriched knowledge.
type KnowledgeEnricher<'Cmd> = 'Cmd -> ArchitecturalKnowledge -> ArchitecturalKnowledge

type EnvelopeStoreDependencies<'Event> =
    {
        /// Provide the canonical event type (ARS ID) for an event
        GetEventType: 'Event -> string

        /// Serialize domain event to JSON for persistence
        SerializeEvent: 'Event -> Result<string, string>

        /// Dispatch envelope to the store (write-side)
        DispatchEnvelope: Envelope -> Task<unit>

        /// Codec for serializing/deserializing DecisionTrace
        TraceCodec: Codec<DecisionTrace>

        /// Subscribe to envelopes (read-side)
        /// Returns IDisposable for cleanup
        Subscribe: EnvelopeFilter -> (Envelope -> Task<unit>) -> CancellationToken -> Task<IDisposable>
    }

let private withCorrelation (ctx: ExecutionContext) (k: ArchitecturalKnowledge) =
    { k with
        Attributes = k.Attributes |> Map.add "CorrelationId" (box ctx.CorrelationId)
    }

let private makeKnowledge ctx enricher (knowledge: ArchitecturalKnowledge) =
    { knowledge with
        Attributes = knowledge.Attributes |> Map.add "CorrelationId" (box ctx.ExecutionCtx.CorrelationId)
    }
    |> enricher ctx.Command

let load
    (repo: Repository<'Agg, 'Id, 'Event>)
    (getId: 'Cmd -> 'Id)
    (enricher: KnowledgeEnricher<'Cmd>)
    : ExecutionStage<
        Execution<'Agg option, CommandContext<'Cmd, 'Agg, 'Event>>,
        ExecutionOutcome<'Agg, ApplicationError>
       >
    =
    fun exec ->
        let makeKnowledge = makeKnowledge exec.Context enricher

        task {
            let id = getId exec.Context.Command
            let! loaded = repo.Get id

            match loaded with
            | Error e ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofError "AggregateLoadFailed" [ "AggregateId", box id; "Error", box e ]
                    )

                let appErr = ApplicationError.Infrastructure(InfrastructureError.Database $"LOAD_FAILED - %A{e}")

                return Complete(ExecutionOutcome.Failed appErr, [ knowledge ])

            | Ok stateOpt ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofBusinessEvent
                            "AggregateLoaded"
                            [ "AggregateId", box id; "Found", box stateOpt.IsSome ]
                    )

                let next =
                    { exec with
                        State = stateOpt
                        Context =
                            { exec.Context with
                                AggregateVersion = None
                            }
                    }

                return Continue(next, [ knowledge ])
        }

let decide
    (decideFn: Decide<'Agg, 'Cmd, 'Event>)
    (enricher: KnowledgeEnricher<'Cmd>)
    : ExecutionStage<
        Execution<'Agg option, CommandContext<'Cmd, 'Agg, 'Event>>,
        ExecutionOutcome<'Agg, ApplicationError>
       >
    =

    fun exec ->
        let makeKnowledge = makeKnowledge exec.Context enricher

        task {
            match decideFn exec.Context.Command exec.State with
            | Error err ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofError
                            "DecisionFailed"
                            [
                                "Command", box(exec.Context.Command.GetType().Name)
                                "Error", box err.Message
                            ]
                    )

                return Complete(ExecutionOutcome.Failed(Domain err), [ knowledge ])

            | Ok decision ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofBusinessEvent
                            "DecisionEvaluated"
                            [
                                "DecisionId",
                                box(decision.Trace |> Option.map(fun t -> t.DecisionId) |> Option.defaultValue "none")
                                "DecisionTrace", box decision.Trace
                            ]
                    )

                let next =
                    { exec with
                        Context =
                            { exec.Context with
                                Decision = Some decision
                            }
                    }

                return Continue(next, [ knowledge ])
        }

let rec private formatAggregateId (idObj: obj) : string =
    match idObj with
    | null -> ""
    | :? string as s -> s
    | _ ->
        let t = idObj.GetType()

        if FSharpType.IsUnion(t, allowAccessToPrivateRepresentation = true) then
            let cases = FSharpType.GetUnionCases(t, allowAccessToPrivateRepresentation = true)

            if cases.Length = 1 && cases.[0].GetFields().Length = 1 then
                let _, fields = FSharpValue.GetUnionFields(idObj, t, allowAccessToPrivateRepresentation = true)
                formatAggregateId fields.[0]
            else
                idObj.ToString()
        else
            idObj.ToString()

let rec private dispatchAllEnvelopes
    (dispatch: Envelope -> Task<unit>)
    (remaining: ('Event * Envelope) list)
    : Task<string option> =
    task {
        match remaining with
        | [] -> return None
        | (_evt, envelope) :: rest ->
            try
                do! dispatch envelope
                return! dispatchAllEnvelopes dispatch rest
            with ex ->
                return Some $"Event '{envelope.EventType}' ({envelope.EventId}) dispatch failed: {ex.Message}"
    }

// TODO: Open
/// Note: (Atomicity): When paired with an in-memory Repository separate from EventTransport,
/// repo.Save and DispatchEnvelope are NOT a single cross-store transaction. Full atomicity
/// requires event-sourcing aggregates directly from EventTransport or a transactional DB.
let persist
    (repo: Repository<'Agg, 'Id, 'Event>)
    (getId: 'Cmd -> 'Id)
    (deps: EnvelopeStoreDependencies<'Event>)
    (enricher: KnowledgeEnricher<'Cmd>)
    : ExecutionStage<
        Execution<'Agg option, CommandContext<'Cmd, 'Agg, 'Event>>,
        ExecutionOutcome<'Agg, ApplicationError>
       >
    =
    fun exec ->
        let makeKnowledge = makeKnowledge exec.Context enricher

        task {
            match exec.Context.Decision with
            | None ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofError
                            "MissingDecision"
                            [ "Reason", box "Persist stage invoked without a prior decision." ]
                    )

                return
                    Complete(
                        ExecutionOutcome.Failed(Infrastructure(EventStore "Persist stage invoked without a decision.")),
                        [ knowledge ]
                    )
            | Some decision ->
                let id = getId exec.Context.Command

                // GUARD: no events => no state change => skip persistence entirely.
                if List.isEmpty decision.Events then
                    let knowledge =
                        makeKnowledge(
                            ArchitecturalKnowledge.ofBusinessEvent
                                "BehaviorNoOp"
                                [
                                    "AggregateId", box id
                                    "Reason", box "No events produced (e.g., materiality gate retained draft)"
                                ]
                        )

                    return
                        Continue(
                            { exec with
                                State = Some decision.NewState
                            },
                            [ knowledge ]
                        )
                else
                    // Serialize all events and decision traces strictly before persisting.
                    let encodedResult =
                        decision.Events
                        |> List.fold
                            (fun acc evt ->
                                match acc with
                                | Error e -> Error e
                                | Ok items ->
                                    let eventType = deps.GetEventType evt

                                    match deps.SerializeEvent evt with
                                    | Error serErr -> Error $"Event '{eventType}' serialization failed: {serErr}"
                                    | Ok json ->
                                        let env =
                                            Envelope.CreateBasic(eventType, json)
                                            |> Envelope.withExecutionContext exec.Context.ExecutionCtx
                                            |> Envelope.withAggregateContext
                                                (formatAggregateId(box id))
                                                typeof<'Agg>.Name

                                        let envResult =
                                            match decision.Trace with
                                            | Some t ->
                                                Envelope.withDecisionTrace deps.TraceCodec t env
                                                |> Result.mapError(fun codecErr ->
                                                    $"DecisionTrace encoding failed for '{eventType}': %A{codecErr}")
                                            | None -> Ok env

                                        match envResult with
                                        | Ok finalEnv -> Ok((evt, finalEnv) :: items)
                                        | Error traceErr -> Error traceErr)
                            (Ok [])
                        |> Result.map List.rev

                    match encodedResult with
                    | Error serMsg ->
                        let knowledge =
                            makeKnowledge(
                                ArchitecturalKnowledge.ofError
                                    "EventSerializationFailed"
                                    [ "AggregateId", box id; "Error", box serMsg ]
                            )

                        let appErr = Infrastructure(Serialization serMsg)
                        return Complete(ExecutionOutcome.Failed appErr, [ knowledge ])

                    | Ok enrichedEvents ->
                        let newState = decision.NewState

                        match! repo.Save(id, None, newState, decision.Events) with
                        | Error e ->
                            let knowledge =
                                makeKnowledge(
                                    ArchitecturalKnowledge.ofError
                                        "PersistFailed"
                                        [ "AggregateId", box id; "Error", box e ]
                                )

                            let appErr = Infrastructure(Database $"SAVE_FAILED - %A{e}")

                            return Complete(ExecutionOutcome.Failed appErr, [ knowledge ])

                        | Ok _ ->
                            let! dispatchFailure = dispatchAllEnvelopes deps.DispatchEnvelope enrichedEvents

                            match dispatchFailure with
                            | Some errMsg ->
                                let knowledge =
                                    makeKnowledge(
                                        ArchitecturalKnowledge.ofError
                                            "EventDispatchFailed"
                                            [ "AggregateId", box id; "Error", box errMsg ]
                                    )

                                return
                                    Complete(ExecutionOutcome.Failed(Infrastructure(EventStore errMsg)), [ knowledge ])

                            | None ->
                                let knowledge =
                                    makeKnowledge(
                                        ArchitecturalKnowledge.ofBusinessEvent
                                            "EventsPersisted"
                                            [ "AggregateId", box id; "EventCount", box enrichedEvents.Length ]
                                    )

                                return Continue({ exec with State = Some newState }, [ knowledge ])
        }

let publishKnowledge
    (enricher: KnowledgeEnricher<'Cmd>)
    : ExecutionStage<
        Execution<'Agg option, CommandContext<'Cmd, 'Agg, 'Event>>,
        ExecutionOutcome<'Agg, ApplicationError>
       >
    =
    fun exec ->
        let makeKnowledge = makeKnowledge exec.Context enricher

        task {
            match exec.State with
            | None ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofError
                            "MissingAggregateState"
                            [ "Reason", box "Command completed without aggregate state." ]
                    )

                return
                    Complete(
                        ExecutionOutcome.Failed(Infrastructure(EventStore "Command completed without aggregate state.")),
                        [ knowledge ]
                    )
            | Some state ->
                let knowledge =
                    makeKnowledge(
                        ArchitecturalKnowledge.ofBusinessEvent
                            "CommandCompleted"
                            [ "CorrelationId", box exec.Context.ExecutionCtx.CorrelationId ]
                    )

                return Complete(Completed state, [ knowledge ])
        }
