namespace Medhavi.Foundation.Failure

open System
open System.Threading.Tasks

type InfrastructureError =
    | Network of message: string
    | Timeout of message: string
    | Cancelled of message: string
    | Database of message: string
    | EventStore of message: string
    | Serialization of message: string
    | CircuitOpen of message: string
    | ExternalService of serviceName: string * message: string
    | NotReady of componentName: string * message: string
    | UnratifiedDependency of dependency: string * message: string

    member this.Message =
        match this with
        | Network msg
        | Timeout msg
        | Cancelled msg
        | Database msg
        | EventStore msg
        | Serialization msg
        | CircuitOpen msg -> msg
        | ExternalService(svc, msg)
        | NotReady(svc, msg)
        | UnratifiedDependency(svc, msg) -> $"[{svc}] {msg}"

    static member externalService service msg = InfrastructureError.ExternalService(service, msg)
    static member notReady componentName msg = InfrastructureError.NotReady(componentName, msg)

module ErrorCodes =
    // Infrastructure errors
    let TaskCanceled = "INFRA_TASK_CANCELED"
    let OperationCanceled = "INFRA_OPERATION_CANCELED"
    let Timeout = "INFRA_TIMEOUT"
    let HttpError = "INFRA_HTTP_ERROR"
    let NetworkError = "INFRA_NETWORK_ERROR"
    let EventStoreError = "INFRA_EVENTSTORE_ERROR"
    let CircuitOpen = "INFRA_CIRCUIT_OPEN"
    let NotReady = "INFRA_NOT_READY"
    let OtherInfra = "INFRA_OTHER"

    // Domain errors
    let ValidationFailed = "DOMAIN_VALIDATION_FAILED"
    let BusinessRuleViolation = "DOMAIN_BUSINESS_RULE_VIOLATION"
    let InvariantViolation = "DOMAIN_INVARIANT_VIOLATION"
    let NotFound = "DOMAIN_NOT_FOUND"
    let Conflict = "DOMAIN_CONFLICT"
    let VersionMismatch = "DOMAIN_VERSION_MISMATCH"

    // External errors
    let ExternalServiceUnavailable = "EXT_SERVICE_UNAVAILABLE"
    let ExternalTimeout = "EXT_TIMEOUT"
    let ExternalAuthFailed = "EXT_AUTH_FAILED"

type DomainError =
    | ValidationFailed of code: string * errors: (string * string) list
    | BusinessRuleViolated of code: string * ruleId: string * message: string
    | InvariantViolated of code: string * message: string
    | EntityNotFound of code: string * entityType: string * entityId: string
    | Conflict of code: string * message: string

    member this.Message =
        match this with
        | ValidationFailed(_, errors) -> errors |> List.map(fun (f, m) -> $"{f}: {m}") |> String.concat "; "
        | BusinessRuleViolated(_, ruleId, msg) -> $"[{ruleId}] {msg}"
        | InvariantViolated(_, msg) -> msg
        | EntityNotFound(_, entityType, entityId) -> $"{entityType} {entityId} not found"
        | Conflict(_, msg) -> msg

    member this.Code =
        match this with
        | ValidationFailed(code, _)
        | BusinessRuleViolated(code, _, _)
        | InvariantViolated(code, _)
        | EntityNotFound(code, _, _)
        | Conflict(code, _) -> code

    static member validation(message: string, ?rule: string) =
        let code = defaultArg rule ErrorCodes.ValidationFailed
        ValidationFailed(code, [ ("", message) ])

    static member rule(message: string, ?rule: string, ?code: string) =
        let code = defaultArg code ErrorCodes.BusinessRuleViolation
        let ruleId = defaultArg rule ""
        BusinessRuleViolated(code, ruleId, message)

    static member invariant(message: string, ?code: string) =
        let code = defaultArg code ErrorCodes.InvariantViolation
        InvariantViolated(code, message)

    static member notFound(entityType: string, entityId: string, ?code: string) =
        let code = defaultArg code ErrorCodes.NotFound
        EntityNotFound(code, entityType, entityId)

    static member conflict(message: string, ?code: string) =
        let code = defaultArg code ErrorCodes.Conflict
        Conflict(code, message)

    static member combineValidationErrors(errors: DomainError list) : DomainError =
        match errors with
        | [] -> DomainError.validation("Validation failed with no specified details")
        | [ single ] -> single
        | _ ->
            let allErrors =
                errors
                |> List.collect(fun e ->
                    match e with
                    | ValidationFailed(_, errs) -> errs
                    | _ -> [ ("", e.Message) ])

            ValidationFailed(ErrorCodes.ValidationFailed, allErrors)

type ApplicationError =
    | Domain of DomainError
    | Validation of errors: (string * string) list
    | Infrastructure of InfrastructureError

    member this.Message =
        match this with
        | Domain e -> e.Message
        | Validation errors -> errors |> List.map(fun (f, m) -> $"{f}: {m}") |> String.concat "; "
        | Infrastructure e -> e.Message

    member this.Code =
        match this with
        | Domain e -> e.Code
        | Validation _ -> ErrorCodes.ValidationFailed
        | Infrastructure e ->
            match e with
            | Network _ -> ErrorCodes.NetworkError
            | Timeout _ -> ErrorCodes.Timeout
            | Cancelled _ -> ErrorCodes.OperationCanceled
            | Database _ -> ErrorCodes.EventStoreError
            | EventStore _ -> ErrorCodes.EventStoreError
            | Serialization _ -> ErrorCodes.OtherInfra
            | CircuitOpen _ -> ErrorCodes.CircuitOpen
            | ExternalService _ -> ErrorCodes.ExternalServiceUnavailable
            | NotReady _ -> ErrorCodes.NotReady
            | UnratifiedDependency _ -> ErrorCodes.OtherInfra

    static member validation errors = Validation errors

    static member infraTimeout msg = Infrastructure(InfrastructureError.Timeout msg)

    static member repository(err: exn) = Infrastructure(InfrastructureError.Database err.Message)

    static member cancelled msg = Infrastructure(InfrastructureError.Cancelled msg)

    static member externalService name msg = Infrastructure(InfrastructureError.ExternalService(name, msg))

module ApplicationError =

    let fromDomainError (err: DomainError) : ApplicationError = Domain err

    let fromInfrastructureError (err: InfrastructureError) : ApplicationError = Infrastructure err

    /// Only transient infrastructure failures are eligible for automatic retry.
    /// CircuitOpen, Cancelled, Serialization, NotReady, UnratifiedDependency, Validation, and Domain failures are not retried automatically.
    let isRetryable (err: ApplicationError) : bool =
        match err with
        | Infrastructure(Timeout _ | Network _ | Database _ | EventStore _ | ExternalService _) -> true
        | Infrastructure(CircuitOpen _ | Cancelled _ | Serialization _ | NotReady _ | UnratifiedDependency _) -> false
        | Validation _
        | Domain _ -> false

    let rec fromExceptionToInfra (ex: exn) : InfrastructureError =
        match ex with
        | :? TaskCanceledException as tce -> Cancelled tce.Message
        | :? OperationCanceledException as oce -> Cancelled oce.Message
        | :? TimeoutException as t -> Timeout t.Message
        | :? AggregateException as ae ->
            ae.Flatten().InnerExceptions
            |> Seq.tryHead
            |> Option.map fromExceptionToInfra
            |> Option.defaultValue(Database ae.Message)
        | :? Net.Http.HttpRequestException as h -> Network h.Message
        | _ -> Database ex.Message

    /// Canonical projection from ApplicationError to flat boundary tuple (code, message, details).
    /// Keeps Foundation free of Medhavi.Contracts while removing duplicated BC error-mapping logic.
    let toBoundaryError (err: ApplicationError) : string * string * Map<string, string> =
        let pairListToMap (pairs: (string * string) list) : Map<string, string> =
            pairs
            |> List.mapi(fun idx (field, msg) ->
                let key = if String.IsNullOrWhiteSpace field then $"field_{idx}" else field
                key, msg)
            |> Map.ofList

        match err with
        | Validation errors -> ("VALIDATION_FAILED", "Request validation failed", pairListToMap errors)
        | Domain(DomainError.ValidationFailed(_, errors)) ->
            ("VALIDATION_FAILED", "Request validation failed", pairListToMap errors)
        | Domain(DomainError.BusinessRuleViolated(_, ruleId, msg)) ->
            let details =
                if String.IsNullOrWhiteSpace ruleId then
                    Map.empty
                else
                    Map [ ("ruleId", ruleId) ]

            ("BUSINESS_RULE_VIOLATION", msg, details)
        | Domain(DomainError.InvariantViolated(_, msg)) -> ("BUSINESS_LOGIC_ERROR", msg, Map.empty)
        | Domain(DomainError.EntityNotFound(_, entityType, entityId)) ->
            ("NOT_FOUND", $"{entityType} '{entityId}' not found", Map [ "entityType", entityType; "entityId", entityId ])
        | Domain(DomainError.Conflict(_, msg)) -> ("CONFLICT", msg, Map.empty)
        | Infrastructure(InfrastructureError.Timeout msg) -> ("TIMEOUT", msg, Map.empty)
        | Infrastructure(InfrastructureError.Cancelled msg) ->
            ("CANCELLED", (if String.IsNullOrWhiteSpace msg then "Operation was cancelled" else msg), Map.empty)
        | Infrastructure(InfrastructureError.NotReady(_, msg)) -> ("NOT_READY", msg, Map.empty)
        | Infrastructure infra -> ("INFRASTRUCTURE_ERROR", infra.Message, Map.empty)

    let fromException (ex: exn) : ApplicationError = Infrastructure(fromExceptionToInfra ex)

    let protect (fn: unit -> 'T) : Result<'T, ApplicationError> =
        try
            Ok(fn())
        with ex ->
            Error(fromException ex)

    let toResult (fn: unit -> 'T) : Result<'T, ApplicationError> =
        try
            Ok(fn())
        with ex ->
            Error(fromException ex)

    let tryCatchAsync (f: unit -> Task<'T>) : Task<Result<'T, ApplicationError>> =
        task {
            try
                let! v = f()
                return Ok v
            with ex ->
                return Error(fromException ex)
        }
