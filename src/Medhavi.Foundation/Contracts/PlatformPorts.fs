namespace Medhavi.Foundation.Contracts

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Microsoft.Extensions.Logging

/// Structured startup error returned by a bounded context's opaque bootstrap function.
type StartupError =
    | InvalidConfiguration of moduleName: string * details: string
    | InvalidPolicy of moduleName: string * details: string
    | InvalidReferenceData of moduleName: string * details: string list
    | InfrastructureFailure of moduleName: string * failure: ApplicationError

    member this.Message =
        match this with
        | InvalidConfiguration(m, d) -> $"[{m}] Invalid configuration: {d}"
        | InvalidPolicy(m, d) -> $"[{m}] Invalid policy: {d}"
        | InvalidReferenceData(m, errs) -> sprintf "[%s] Invalid reference data: %s" m (String.concat "; " errs)
        | InfrastructureFailure(m, f) -> $"[{m}] Infrastructure failure: {f.Message}"

type PlatformEnvironment =
    {
        EventTransport: EnvelopeStoreOps
        CheckpointStore: CheckpointStoreOps
        DeadLetterQueue: DeadLetterOps<Envelope>
        ReadOnlyDocs: ReadOnlyDocStoreOps
        PolicyStorage: PolicyStorageOps
        Knowledge: KnowledgeRepresentation
        Telemetry: TelemetryEvent -> unit
        Clock: unit -> DateTimeOffset
        Logger: ILogger
    }

type HostedModule<'Api> =
    {
        Name: string
        Api: 'Api
        Start: CancellationToken -> TaskResult<unit, StartupError>
        Health: unit -> Task<ComponentHealth>
        Stop: CancellationToken -> Task<unit>
    }
