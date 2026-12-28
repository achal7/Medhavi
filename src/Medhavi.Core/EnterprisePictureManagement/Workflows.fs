/// CA-C-019 Workflows
/// FS-C-001 = SCHEDULED composition (PO-C-001 cadence).
/// FS-C-002 = EVENT-DRIVEN publication, triggered by EV-C-001, invoking AB-C-002 (materiality-gated).
module Medhavi.Core.EnterprisePictureManagement.Workflows

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.SemanticModel
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Contracts.Core
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Core.ArsIdentifiers

/// FS-C-001 dependencies. The scheduler (infrastructure) invokes RunOnce per cadence.
type CompositionDependencies =
    {
        EnterprisePictureApi: EnterprisePictureApi
        PlanningScopeId: PlanningScopeId
        GetCurrentTime: unit -> Timestamp
        GetActiveDemandReferences: PlanningScopeId -> Task<DemandId list>
        GetAvailableSupplyReferences: PlanningScopeId -> Task<SupplyId list>
        GetCurrentInventoryReferences: PlanningScopeId -> Task<InventoryId list>
    }

module PictureComposition =
    /// One scheduled composition cycle (FS-C-001). Pure orchestration; no business reasoning here.
    let runOnce (deps: CompositionDependencies) : Task<Result<unit, string>> =
        task {
            let! demandRefs = deps.GetActiveDemandReferences deps.PlanningScopeId
            let! supplyRefs = deps.GetAvailableSupplyReferences deps.PlanningScopeId
            let! inventoryRefs = deps.GetCurrentInventoryReferences deps.PlanningScopeId

            let req: ComposePictureVersionReq =
                {
                    PlanningScopeId = PlanningScopeId.value deps.PlanningScopeId
                    DemandReferences = demandRefs |> List.map DemandId.value
                    SupplyReferences = supplyRefs |> List.map SupplyId.value
                    InventoryReferences = inventoryRefs |> List.map InventoryId.toString
                    CompositionTime = DateTimeOffset.UtcNow
                }

            let! result = deps.EnterprisePictureApi.Compose req
            return result |> Result.map(fun _ -> ()) |> Result.mapError(sprintf "%A")
        }

/// FS-C-002: publication pipeline. AB-C-002 internally applies BA-C-001 + DE-C-001.
/// The notification node publishes BN-C-001 only after EV-C-002 exists.
module PicturePublication =
    type PublicationDependencies =
        {
            EnterprisePictureApi: Capabilities
            Subscribe:
                EnvelopeFilter -> EnvelopeHandler -> CancellationToken -> TaskResult<IDisposable, ApplicationError>
            Codec: Medhavi.Common.Codec<PictureVersionComposedNotification>
        }

    let create (deps: PublicationDependencies) (ct: CancellationToken) : TaskResult<IDisposable, ApplicationError> =
        let handleComposed: EnvelopeHandler =
            fun (envelope: Envelope) ->
                task {
                    match deps.Codec.Decode envelope.DataJson with
                    | Ok composed ->
                        // Invoke AB-C-002 via the internal API; materiality gate is inside the behavior.
                        let pubReq: PublishPictureVersionReq =
                            {
                                PlanningScopeId = composed.PlanningScopeId
                                VersionNumber = composed.VersionNumber
                                PublicationTime = DateTimeOffset.UtcNow
                            }

                        match! deps.EnterprisePictureApi.Publish pubReq with
                        | Ok _ -> return Ok()
                        | Error appErr -> return Error appErr
                    | Error err ->
                        return
                            Error(
                                ApplicationError.Infrastructure
                                <| InfrastructureError.Serialization $"PicturePublication:{envelope.EventId}: {err}"
                            )
                }

        deps.Subscribe (EnvelopeFilter.EventTypes [ EnterpriseEvents.pictureVersionComposed.Id ]) handleComposed ct

/// Governed notification node: publishes BN-C-001 strictly after EV-C-002 (PictureVersionPublished) exists.
module PictureNotification =
    type NotificationDependencies =
        {
            Subscribe:
                EnvelopeFilter
                    -> (Envelope -> TaskResult<unit, ApplicationError>)
                    -> CancellationToken
                    -> TaskResult<IDisposable, ApplicationError>
            DispatchEnvelope: Envelope -> TaskResult<unit, ApplicationError>
            LoadPicture:
                PlanningScopeId -> Task<Result<Medhavi.SemanticModel.EnterprisePicture option, RepositoryError>>
            EventCodec: Medhavi.Common.Codec<Model.EnterprisePictureEvent>
        }

    let create (deps: NotificationDependencies) (ct: CancellationToken) : TaskResult<IDisposable, ApplicationError> =
        let handlePublished (envelope: Envelope) : TaskResult<unit, ApplicationError> =
            task {
                match deps.EventCodec.Decode envelope.DataJson with
                | Ok(Model.PictureVersionPublished(scopeId, versionId, pubTime)) ->
                    let publishedNum = PictureVersionId.value versionId

                    let! picRes = deps.LoadPicture scopeId

                    match picRes with
                    | Error repoErr ->
                        return
                            Error(
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Database $"PictureNotification.LoadPicture: %A{repoErr}"
                                )
                            )
                    | Ok None ->
                        return
                            Error(
                                ApplicationError.Domain(
                                    DomainError.notFound("EnterprisePicture", PlanningScopeId.value scopeId)
                                )
                            )
                    | Ok(Some pic) ->
                        match pic.Versions |> List.tryFind(fun v -> v.VersionNumber = versionId) with
                        | None ->
                            return
                                Error(
                                    ApplicationError.Domain(
                                        DomainError.notFound(
                                            "EnterprisePictureVersion",
                                            $"{PlanningScopeId.value scopeId}#v{publishedNum}"
                                        )
                                    )
                                )
                        | Some cur ->
                            let priorVerOpt =
                                pic.Versions
                                |> List.filter(fun v ->
                                    v.LifecycleState = Medhavi.SemanticModel.PictureVersionLifecycleState.Superseded
                                    && PictureVersionId.value v.VersionNumber < publishedNum)
                                |> List.sortByDescending(fun v -> PictureVersionId.value v.VersionNumber)
                                |> List.tryHead

                            let supersededOpt =
                                priorVerOpt |> Option.map(fun v -> PictureVersionId.value v.VersionNumber)

                            let materialSummary: MaterialChangeSummary =
                                match priorVerOpt with
                                | Some prev ->
                                    {
                                        DemandChanged = cur.DemandReferences <> prev.DemandReferences
                                        SupplyChanged = cur.SupplyReferences <> prev.SupplyReferences
                                        InventoryChanged = cur.InventoryReferences <> prev.InventoryReferences
                                        ChangeDetails = Map.empty
                                    }
                                | None ->
                                    {
                                        DemandChanged = not cur.DemandReferences.IsEmpty
                                        SupplyChanged = not cur.SupplyReferences.IsEmpty
                                        InventoryChanged = not cur.InventoryReferences.IsEmpty
                                        ChangeDetails = Map.empty
                                    }

                            let appendPart (ms: IO.MemoryStream) (value: string) =
                                let bytes = Text.Encoding.UTF8.GetBytes value
                                let lenBytes = BitConverter.GetBytes bytes.Length
                                ms.Write(lenBytes, 0, lenBytes.Length)
                                ms.Write(bytes, 0, bytes.Length)

                            let contentFingerprint =
                                use ms = new IO.MemoryStream()
                                appendPart ms (PlanningScopeId.value scopeId)
                                appendPart ms (string publishedNum)
                                appendPart ms ((Timestamp.value pubTime).ToUniversalTime().ToString("O", Globalization.CultureInfo.InvariantCulture))
                                appendPart ms (string cur.DemandReferences.Length)
                                for id in cur.DemandReferences do appendPart ms (DemandId.value id)
                                appendPart ms (string cur.SupplyReferences.Length)
                                for id in cur.SupplyReferences do appendPart ms (SupplyId.value id)
                                appendPart ms (string cur.InventoryReferences.Length)
                                for id in cur.InventoryReferences do appendPart ms (InventoryId.toString id)
                                Security.Cryptography.SHA256.HashData(ms.ToArray()) |> Convert.ToHexString

                            let notif: EnterprisePicturePublishedNotification =
                                {
                                    PlanningScopeId = scopeId
                                    Version = publishedNum
                                    SupersededVersion = supersededOpt
                                    PublicationTime = pubTime
                                    ContentFingerprint = contentFingerprint
                                    MaterialChangeSummary = materialSummary
                                    PeriodicRefreshFlag = false
                                    DemandReferences = cur.DemandReferences
                                    SupplyReferences = cur.SupplyReferences
                                    InventoryReferences = cur.InventoryReferences
                                }

                            let metadata =
                                Map
                                    [
                                        EnvelopeMetadataKeys.PictureVersion, string publishedNum
                                        EnvelopeMetadataKeys.ContentFingerprint, contentFingerprint
                                        EnvelopeMetadataKeys.NotificationSchemaVersion, string CoreNotificationContracts.enterprisePicturePublished.SchemaVersion
                                    ]

                            match Medhavi.Foundation.Codec.json.Encode notif with
                            | Ok json ->
                                let env =
                                    Envelope.Create(
                                        BusinessNotifications.enterprisePicturePublished.Id,
                                        "C",
                                        SemanticObjects.enterprisePicture.Id,
                                        PlanningScopeId.value scopeId,
                                        int64 publishedNum,
                                        Capabilities.enterprisePictureManagement.Id,
                                        json,
                                        metadata = metadata,
                                        version = CoreNotificationContracts.enterprisePicturePublished.SchemaVersion
                                    )

                                return! deps.DispatchEnvelope env
                            | Error err ->
                                return
                                    Error(
                                        ApplicationError.Infrastructure(
                                            InfrastructureError.Serialization
                                                $"PictureNotification:{envelope.EventId}: {err}"
                                        )
                                    )
                | Ok _ -> return Ok()
                | Error err ->
                    return
                        Error(
                            ApplicationError.Infrastructure(
                                InfrastructureError.Serialization $"PictureNotification:{envelope.EventId}: {err}"
                            )
                        )
            }

        deps.Subscribe (EnvelopeFilter.EventTypes [ EnterpriseEvents.pictureVersionPublished.Id ]) handlePublished ct
