/// Business Workflow BW-M-003 / FS-M-003: prepare, validate, check materiality (DE-M-003),
/// and atomically publish EV-M-003 + EV-M-005 alongside BN-M-001 via PublishAtomicOutbox.
module Medhavi.MasterData.Snapshot.Workflows

open System
open Medhavi.Common
open Medhavi.Contracts.SemanticModel
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.MasterData
open Medhavi.MasterData.Types
open Medhavi.MasterData.Snapshot.Model
open Medhavi.MasterData.Snapshot.Policies
open Medhavi.MasterData.Snapshot.Decisions
open Medhavi.MasterData.Snapshot.Behaviors
open Medhavi.MasterData.Snapshot.Projections
open Medhavi.MasterData.Snapshot.Capabilities
open Microsoft.Extensions.Logging

[<Literal>]
let AggregateStream = "MasterDataCatalogSnapshot"

[<Literal>]
let AggregateId = "catalog-snapshot-default"

/// Kept identical to existing downstream subscriptions (Core, Demand, Promise, Supply).
[<Literal>]
let NotificationStream = "category-MasterDataCatalogSnapshot"

type PreparedCatalog =
    {
        RawCatalog: MasterDataCatalog
        Validated: ValidatedCatalog
        Fingerprint: ContentFingerprint
        Warnings: CatalogWarning list
        LoadedAt: DateTimeOffset
        PublishedTs: Timestamp
        Summary: Medhavi.Contracts.MasterDataCatalogSummaryDto
        ReadView: CatalogReadView
    }

let private serFailure moduleName msg =
    StartupError.InfrastructureFailure(
        moduleName,
        ApplicationError.Infrastructure(InfrastructureError.Serialization msg)
    )

let private stampedEnvelope eventType aggregateId occurrenceNumber capabilityId dataJson version createdAt =
    { Envelope.Create(
          eventType = eventType,
          domainCode = ArsIdentifiers.domain,
          aggregateType = AggregateStream,
          aggregateId = aggregateId,
          occurrenceNumber = occurrenceNumber,
          capabilityId = capabilityId,
          dataJson = dataJson,
          version = version
      ) with
        CreatedUtc = createdAt
    }

let private decodeAndReplaySnapshot
    moduleName
    (platform: PlatformEnvironment)
    ct
    : TaskResult<SnapshotState option * ExpectedRevision, StartupError> =
    taskResult {
        let! envelopes =
            platform.EventTransport.ReadStream AggregateStream None None ct
            |> TaskResult.mapError(fun infra ->
                StartupError.InfrastructureFailure(moduleName, ApplicationError.Infrastructure infra))

        let! events =
            envelopes
            |> Result.traverse(fun env ->
                snapshotEventCodec.Decode env.Envelope.DataJson
                |> Result.mapError(fun decErr -> serFailure moduleName $"Snapshot replay decode failed: {decErr}")
                |> Result.bind(fun dto ->
                    ofPersistedDto dto
                    |> Result.mapError(fun err -> serFailure moduleName $"Snapshot replay map failed: {err}")))
            |> TaskResult.ofResult

        let expected =
            envelopes
            |> List.tryLast
            |> Option.bind(fun e -> e.Position.StreamPosition)
            |> Option.map ExpectedRevision.StreamRevision
            |> Option.defaultValue ExpectedRevision.NoStream

        return replay events, expected
    }

/// Phase 1 (read-only, zero event emission): decode JSON, parse via ACL, execute DE-M-001 + BA-M-001,
/// and read existing snapshot lineage so Summary.CatalogVersion matches the resolved release version.
let prepareCatalog
    moduleName
    documentKey
    rawJson
    (platform: PlatformEnvironment)
    ct
    : TaskResult<PreparedCatalog, StartupError> =
    taskResult {
        let! (doc: MasterDataCatalog) =
            match catalogCodec.Decode rawJson with
            | Error decErr ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(moduleName, [ $"Invalid JSON in '{documentKey}': {decErr}" ])
                )
            | Ok parsed when isNull(box parsed) ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(moduleName, [ $"Document '{documentKey}' deserialized to null." ])
                )
            | Ok parsed -> TaskResult.return' parsed

        let loadedAt = platform.Clock()

        let! (publishedTs: Timestamp) =
            Timestamp.create loadedAt
            |> Result.mapError(fun e ->
                StartupError.InvalidReferenceData(moduleName, [ $"Invalid clock timestamp: %A{e}" ]))
            |> TaskResult.ofResult

        // Startup policy: fail fast with zero event-stream writes (EV-M-004 reserved for runtime reloads).
        let! parsedData =
            ACL.parseCatalog doc
            |> Result.mapError(fun errs ->
                StartupError.InvalidReferenceData(moduleName, CatalogValidationError.formatAll errs))
            |> TaskResult.ofResult

        let! validated, fingerprint, warnings =
            match validateCatalogSnapshot CatalogValidationPolicy.defaultPolicy parsedData with
            | AcceptCatalog(catalog, fp, warns) -> TaskResult.return'(catalog, fp, warns)
            | RejectCatalog errs ->
                TaskResult.fail(StartupError.InvalidReferenceData(moduleName, CatalogValidationError.formatAll errs))

        for (w: CatalogWarning) in warnings do
            platform.Logger.LogWarning("{Module}: {Warning}", moduleName, w.Format())

        let! priorState, _ = decodeAndReplaySnapshot moduleName platform ct

        let resolvedVersion =
            match evaluatePublicationMateriality CatalogPublicationPolicy.defaultPolicy priorState fingerprint with
            | SkipNoMaterialChange existingVer -> existingVer
            | Publish(nextVer, _) -> nextVer

        let summary = buildSummary resolvedVersion fingerprint (ValidatedCatalog.entityCounts validated) loadedAt

        return
            {
                RawCatalog = doc
                Validated = validated
                Fingerprint = fingerprint
                Warnings = warnings
                LoadedAt = loadedAt
                PublishedTs = publishedTs
                Summary = summary
                ReadView = buildReadView summary validated doc
            }
    }

/// Phase 2: re-reads aggregate stream for optimistic concurrency, evaluates DE-M-003 materiality,
/// and commits EV-M-003 + EV-M-005 alongside BN-M-001 (SchemaVersion = 3) atomically via PublishAtomicOutbox.
let publishSnapshot
    moduleName
    (platform: PlatformEnvironment)
    (prepared: PreparedCatalog)
    ct
    : TaskResult<unit, StartupError> =
    taskResult {
        let! priorState, expectedRevision = decodeAndReplaySnapshot moduleName platform ct

        match
            decidePublish
                CatalogPublicationPolicy.defaultPolicy
                priorState
                prepared.Validated
                prepared.Fingerprint
                prepared.PublishedTs
        with
        | NoMaterialChange _ -> return ()
        | PublishedEvents(version, _superseded, events) ->
            let releaseVer = CatalogVersion.value version

            let! primaryEnvelopes =
                events
                |> Result.traverse(fun evt ->
                    toPersistedDto evt
                    |> Result.mapError(serFailure moduleName)
                    |> Result.bind(fun (eventId, dto) ->
                        snapshotEventCodec.Encode dto
                        |> Result.mapError(fun encErr -> serFailure moduleName $"{eventId}: {encErr}")
                        |> Result.map(fun json ->
                            stampedEnvelope
                                eventId
                                AggregateId
                                (int64 releaseVer)
                                ArsIdentifiers.Capabilities.publishMasterDataCatalog.Id
                                json
                                1
                                prepared.LoadedAt)))
                |> TaskResult.ofResult

            let! notifJson =
                toNotification version prepared.Fingerprint prepared.PublishedTs prepared.RawCatalog
                |> notificationCodec.Encode
                |> Result.mapError(fun encErr -> serFailure moduleName $"BN-M-001: {encErr}")
                |> TaskResult.ofResult

            // Wire contract version (4), distinct from snapshot release CatalogVersion.
            let notifEnv =
                { stampedEnvelope
                      MasterDataNotificationContracts.catalogPublished.NotificationId
                      $"catalog-v{releaseVer}"
                      (int64 releaseVer)
                      MasterDataNotificationContracts.catalogPublished.OwnerCapabilityId
                      notifJson
                      MasterDataNotificationContracts.catalogPublished.SchemaVersion
                      prepared.LoadedAt with
                    Metadata =
                        Map
                            [
                                EnvelopeMetadataKeys.CatalogVersion, string releaseVer
                                EnvelopeMetadataKeys.ContentFingerprint, ContentFingerprint.value prepared.Fingerprint
                                EnvelopeMetadataKeys.NotificationSchemaVersion, string MasterDataNotificationContracts.catalogPublished.SchemaVersion
                            ]
                }

            do!
                platform.EventTransport.PublishAtomicOutbox
                    AggregateStream
                    primaryEnvelopes
                    NotificationStream
                    [ notifEnv ]
                    expectedRevision
                    ct
                |> TaskResult.mapError(fun pf ->
                    StartupError.InfrastructureFailure(moduleName, ApplicationError.Infrastructure pf))
                |> TaskResult.ignore
    }
