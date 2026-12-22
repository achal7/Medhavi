/// Opaque Bounded-Context Hosting Boundary for Medhavi.Supply.
/// Composes all 13 Supply capabilities (CA-S-001..CA-S-013) via Foundation ModuleRuntime,
/// owns BN-S-110 notification dispatch after EV-S-110 and exposes flat Medhavi.Contracts.SupplyModuleApi via HostedModule.
module Medhavi.Supply.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Supply
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Supply
open Medhavi.Supply.ArsIdentifiers

type private SupplyMdSnapshotMsg =
    | SupMdSet of MasterDataCatalogPublishedNotification
    | SupMdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | SupMdStop of AsyncReplyChannel<unit>

type private SupplyPictureMsg =
    | SupPicSet of EnterprisePicturePublishedNotification
    | SupPicTryGet of PlanningScopeId * AsyncReplyChannel<EnterprisePicturePublishedNotification option>
    | SupPicStop of AsyncReplyChannel<unit>

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformDeps) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<SupplyMdSnapshotMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | SupMdStop ch ->
                        ch.Reply()
                        return ()
                    | SupMdSet snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap
                        return! loop next
                    | SupMdTryGet ch ->
                        ch.Reply current
                        return! loop current
                }

            loop None)

    let applyEnv (env: EnvelopedEvent) : Result<unit, PortFailure> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(SupMdSet snap)
                Ok()
            | Error err -> Error(PortFailure.SerializationFailure("BN-M-001", string err))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Supply.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env _ctx -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply SupMdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply SupMdTryGet |> Async.StartAsTask with
            | Some snap -> return Some snap
            | None ->
                match! platform.EventTransport.ReadStream "category-MasterDataCatalogSnapshot" None None CancellationToken.None with
                | Ok events ->
                    for ev in events do
                        applyEnv ev |> ignore
                    return! agent.PostAndAsyncReply SupMdTryGet |> Async.StartAsTask
                | Error _ -> return None
        }

let private createLocalPictureReader (runtime: ModuleRuntime.ModuleRuntime) =
    let codec = Medhavi.Foundation.Codec.json<EnterprisePicturePublishedNotification>

    let agent =
        MailboxProcessor<SupplyPictureMsg>.Start(fun inbox ->
            let rec loop (state: Map<PlanningScopeId, EnterprisePicturePublishedNotification>) =
                async {
                    match! inbox.Receive() with
                    | SupPicStop ch ->
                        ch.Reply()
                        return ()
                    | SupPicSet notif ->
                        let next =
                            match Map.tryFind notif.PlanningScopeId state with
                            | Some prev when prev.Version > notif.Version -> state
                            | _ -> Map.add notif.PlanningScopeId notif state
                        return! loop next
                    | SupPicTryGet(scopeId, ch) ->
                        ch.Reply(Map.tryFind scopeId state)
                        return! loop state
                }

            loop Map.empty)

    let _sub =
        runtime.RegisterDeferredSubscription
            "Supply.EnterprisePictureSnapshot"
            SubscriptionMode.All
            (fun env _ctx ->
                if env.Envelope.EventType = "BN-C-001" then
                    match codec.Decode env.Envelope.DataJson with
                    | Ok notif ->
                        agent.Post(SupPicSet notif)
                        Task.FromResult(Ok())
                    | Error err ->
                        Task.FromResult(Error(PortFailure.SerializationFailure("BN-C-001", string err)))
                else
                    Task.FromResult(Ok()))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply SupPicStop |> Async.StartAsTask)

    fun (scopeId: PlanningScopeId) ->
        agent.PostAndAsyncReply(fun ch -> SupPicTryGet(scopeId, ch)) |> Async.StartAsTask

type SupplyConfig =
    {
        DefaultPlanningScopeId: string
        DefaultHorizonId: string
        DefaultPeriodId: string
        DefaultLocationId: string
        DefaultResourceId: string
        DefaultSupplierId: string
        DefaultItemId: string
        DefaultProcurementReqId: string
        DefaultProcurementPlanId: string
        DefaultCycleId: string
        DefaultPublicationAuthority: string
    }

let private adaptQuery<'Entity, 'DomainId, 'Err>
    (parseId: string -> Result<'DomainId, 'Err>)
    (q: Medhavi.Foundation.Contracts.QueryService<'Entity, 'DomainId>)
    : Medhavi.Contracts.QueryService<'Entity, string> =
    {
        GetAll = q.GetAll
        GetById =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.GetById id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Exists =
            fun rawId ->
                match parseId rawId with
                | Ok id -> q.Exists id |> TaskResult.ofTaskValue
                | Error err -> TaskResult.fail(ApiError.validation $"Invalid identifier '{rawId}': {err}")
        Filter = q.Filter
        SubscribeApiEvents = q.SubscribeApiEvents
    }

let private validateNonBlank (fieldName: string) (value: string) : Result<string, StartupError> =
    if String.IsNullOrWhiteSpace value then
        Error(StartupError.InvalidConfiguration("Supply", $"{fieldName} cannot be empty."))
    else
        Ok(value.Trim())

let bootstrap
    (config: SupplyConfig)
    (platform: PlatformDeps)
    : TaskResult<HostedModule<SupplyModuleApi>, StartupError> =
    taskResult {
        let! (_: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let! (_: ForecastHorizonId) =
            ForecastHorizonId.create config.DefaultHorizonId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultHorizonId: {e}"))
            |> TaskResult.ofResult

        let! (_: EvaluationPeriodId) =
            EvaluationPeriodId.create config.DefaultPeriodId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultPeriodId: {e}"))
            |> TaskResult.ofResult

        let! (_: LocationId) =
            LocationId.create config.DefaultLocationId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultLocationId: {e}"))
            |> TaskResult.ofResult

        let! (_: PhysicalResourceId) =
            PhysicalResourceId.create config.DefaultResourceId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultResourceId: {e}"))
            |> TaskResult.ofResult

        let! (_: SupplierId) =
            SupplierId.create config.DefaultSupplierId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultSupplierId: {e}"))
            |> TaskResult.ofResult

        let! (_: ItemId) =
            ItemId.create config.DefaultItemId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration("Supply", $"Invalid DefaultItemId: {e}"))
            |> TaskResult.ofResult

        let! (_: ProcurementRequirementId) =
            ProcurementRequirementId.create config.DefaultProcurementReqId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultProcurementReqId: {e}"))
            |> TaskResult.ofResult

        let! (_: ProcurementPlanId) =
            ProcurementPlanId.create config.DefaultProcurementPlanId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Supply", $"Invalid DefaultProcurementPlanId: {e}"))
            |> TaskResult.ofResult

        let! (defaultCycleId: string) = validateNonBlank "DefaultCycleId" config.DefaultCycleId |> TaskResult.ofResult

        let! (defaultAuthority: string) =
            validateNonBlank "DefaultPublicationAuthority" config.DefaultPublicationAuthority |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime "Supply" platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext "Supply"
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createLocalMasterDataReader runtime platform
        let getPicture = createLocalPictureReader runtime

        let mapAppStartup (cap: string) (err: ApplicationError) =
            StartupError.InfrastructureFailure("Supply", PortFailure.Unavailable(cap, err.Message))

        let unratifiedPort (portName: string) (blocker: string) : 'T =
            raise(
                InvalidOperationException(
                    $"[Supply] Port '{portName}' requires ratified upstream provider ({blocker}); refusing fabricated default."
                )
            )

        // Supply owns its own aggregate repo; hoisted before ports so GetPictureSupplyFacts resolves BN-C-001 refs locally.
        let recRepo =
            ModuleRuntime.createRepo<
                UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord,
                SupplyDataRecordId,
                UnderstandSupply.SupplyDataRecord.Model.RecordEvent
             >
                runtime

        // Cross-BC ports backed by autonomous local BN-M-001 & BN-C-001 replicated read models (O2 ratified).
        let ports: SupplyPorts =
            {
                ItemExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.Items |> List.exists(fun i -> i.ItemId = ItemId.value id)
                            | None -> return false
                        }
                LocationExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.Locations |> List.contains(LocationId.value id)
                            | None -> return false
                        }
                SupplierExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.Suppliers |> List.contains(SupplierId.value id)
                            | None -> return false
                        }
                SourceReliability =
                    fun src ->
                        task {
                            match! getMasterData() with
                            | Some snap ->
                                match Map.tryFind src snap.SourceReliabilities with
                                | Some score -> return score
                                | None ->
                                    return
                                        raise(
                                            InvalidOperationException(
                                                $"[Supply] SourceReliability not registered for source '{src}' in MasterData catalog (BR-M-007)."
                                            )
                                        )
                            | None ->
                                return
                                    raise(
                                        InvalidOperationException(
                                            $"[Supply] MasterData BN-M-001 snapshot unavailable while resolving SourceReliability('{src}')."
                                        )
                                    )
                        }
                IsDuplicate = fun _ _ _ -> task { return false }
                PlanningScopeExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.PlanningScopes |> List.contains(PlanningScopeId.value id)
                            | None -> return false
                        }
                ForecastHorizonExists =
                    fun _ -> task { return unratifiedPort "ForecastHorizonExists" "O2 MasterData ratification" }
                EvaluationPeriodExists =
                    fun _ -> task { return unratifiedPort "EvaluationPeriodExists" "O2 MasterData ratification" }
                GetPictureSupplyFacts =
                    fun scopeId ->
                        task {
                            match! getPicture scopeId with
                            | None -> return { PictureVersion = 0L; SupplyFacts = [] }
                            | Some pic ->
                                let refIds =
                                    (pic.SupplyReferences |> List.map SupplyId.value)
                                    @ (pic.InventoryReferences |> List.map InventoryId.toString)
                                    |> List.distinct

                                let! facts =
                                    refIds
                                    |> List.map(fun rawId ->
                                        task {
                                            match SupplyDataRecordId.create rawId with
                                            | Ok recId ->
                                                match! recRepo.Get recId with
                                                | Ok(Some(r: UnderstandSupply.SupplyDataRecord.Model.SupplyDataRecord)) when
                                                    r.LifecycleState = UnderstandSupply.SupplyDataRecord.Model.Accepted
                                                    ->
                                                    return
                                                        Some
                                                            {
                                                                SupplyId = SupplyDataRecordId.value r.RecordId
                                                                Item = r.Item
                                                                Location = r.Location
                                                                Quantity = r.Quantity
                                                                SupplyType = r.SupplyType
                                                                AvailableDate = r.ExpectedDeliveryDate
                                                            }
                                                | _ -> return None
                                            | Error _ -> return None
                                        })
                                    |> Task.WhenAll

                                return
                                    {
                                        PictureVersion = int64 pic.Version
                                        SupplyFacts = facts |> Array.choose id |> Array.toList
                                    }
                        }
                GetSupplyChangeAssessments = fun _ -> task { return [] }
                GetDemandForecast = fun _ _ -> task { return [] }
                GetPlanTriggerVersions =
                    fun _ -> task { return unratifiedPort "GetPlanTriggerVersions" "Demand/Core BN-* local read model" }
                GetBomComponents = fun _ -> task { return [] }
                GetResourceCapacity =
                    fun _ _ -> task { return unratifiedPort "GetResourceCapacity" "O2 MasterData ratification" }
                GetSourcingAllocations = fun _ -> task { return [] }
                GetLeadTimeDays = fun _ -> task { return unratifiedPort "GetLeadTimeDays" "O2 MasterData ratification" }
                GetSafetyStockBuffer =
                    fun _ _ ->
                        task {
                            return unratifiedPort "GetSafetyStockBuffer" "O2 MasterData / InventoryPolicy read model"
                        }
                GetItemLocationInventory =
                    fun _ _ ->
                        task { return unratifiedPort "GetItemLocationInventory" "O2 MasterData / Inventory fact store" }
                GetDemandStatistics =
                    fun _ _ -> task { return unratifiedPort "GetDemandStatistics" "Demand BN-* local read model" }
                GetLeadTimeStatistics =
                    fun _ _ ->
                        task { return unratifiedPort "GetLeadTimeStatistics" "O2 MasterData / Supplier telemetry" }
                GetItemValuation =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap ->
                                match snap.Items |> List.tryFind(fun i -> i.ItemId = ItemId.value id) with
                                | Some item ->
                                    return
                                        {
                                            UnitCost = item.StandardCogs
                                            ShelfLifeDays = Some item.ShelfLifeDays
                                            RemainingLifetimeDemand = None
                                        }
                                | None ->
                                    return unratifiedPort $"GetItemValuation({ItemId.value id})" "Item absent from MasterData catalog"
                            | None ->
                                return unratifiedPort "GetItemValuation" "BN-M-001 snapshot unavailable"
                        }
                GetScopeItemLocations = fun _ -> task { return [] }
                GetResourceCapacityFacts =
                    fun _ _ _ -> task { return unratifiedPort "GetResourceCapacityFacts" "O2 MasterData ratification" }
                GetResourceLoadFacts =
                    fun _ _ _ ->
                        task { return unratifiedPort "GetResourceLoadFacts" "Production schedule / load read model" }
                GetScopeResources =
                    fun _ ->
                        task {
                            match! getMasterData() with
                            | Some snap ->
                                return
                                    snap.Resources
                                    |> List.choose(fun r -> PhysicalResourceId.create r |> Result.toOption)
                            | None -> return []
                        }
                GetSupplierTelemetry = fun _ -> task { return None }
                GetSupplierPortfolio = fun _ -> task { return None }
                GetScopeSuppliers =
                    fun _ ->
                        task {
                            match! getMasterData() with
                            | Some snap ->
                                return
                                    snap.Suppliers
                                    |> List.choose(fun s -> SupplierId.create s |> Result.toOption)
                            | None -> return []
                        }
                GetItemPurchasingParameters = fun _ _ -> task { return None }
                GetCandidateSuppliers = fun _ _ -> task { return [] }
                GetActiveDisruptionSignals = fun _ _ -> task { return [] }
                GetFutureNetGaps =
                    fun _ _ _ _ ->
                        task { return unratifiedPort "GetFutureNetGaps" "Demand/Supply PlanningNetting read model" }
                GetPlannedProductionRequirements = fun _ _ -> task { return [] }
                GetResourceAvailabilityFacts = fun _ _ -> task { return None }
                GetChangeoverMatrix =
                    fun _ -> task { return unratifiedPort "GetChangeoverMatrix" "O2 MasterData ratification" }
                GetActiveSchedulesForScope = fun _ _ -> task { return [] }
                GetPriorActiveScheduleFact = fun _ _ _ -> task { return None }
                DistributionRequirementExists =
                    fun _ ->
                        task {
                            return
                                unratifiedPort
                                    "DistributionRequirementExists"
                                    "O2/PlanSupply transfer requirement read model"
                        }
                GetTransferRequirement = fun _ -> task { return None }
                GetCandidateTransportationLanes = fun _ _ -> task { return [] }
                GetSourceInventoryPositions = fun _ _ -> task { return Map.empty }
                GetDockCapacity = fun _ _ -> task { return None }
                IsSupplyPlanPublished =
                    fun _ -> task { return unratifiedPort "IsSupplyPlanPublished" "PlanSupply local read model" }
                GetActiveDistributionRecommendationsForScope = fun _ -> task { return [] }
                GetBaselineSupplyFact = fun _ -> task { return None }
                GetCorroboratingSignalsCount =
                    fun _ _ ->
                        task {
                            return
                                unratifiedPort
                                    "GetCorroboratingSignalsCount"
                                    "SenseSupplyChanges corroboration read model"
                        }
                GetScopePrerequisites =
                    fun _ _ _ ->
                        task { return unratifiedPort "GetScopePrerequisites" "Intra-BC Supply read-model composition" }
                GetDimensionalOutcomesForScope = fun _ _ _ -> task { return [] }
                GetPriorPublishedQualityAssessment = fun _ _ _ -> task { return None }
                GetQualityEvaluationContext = fun _ _ -> task { return None }
                GetScopeExceptionPrerequisites =
                    fun _ ->
                        task {
                            return
                                unratifiedPort "GetScopeExceptionPrerequisites" "Intra-BC Supply read-model composition"
                        }
                GetSupplyChangeEvidence = fun _ -> task { return [] }
                GetQualityEvidence = fun _ -> task { return None }
                GetOperationalEvidence = fun _ -> task { return [] }
                GetActiveExceptionsForScope = fun _ -> task { return [] }
            }

        let readAllSupplyTraces () : Task<Envelope list * DecisionTrace list> =
            task {
                match! platform.EventTransport.ReadAll None None CancellationToken.None with
                | Ok envelopes ->
                    let envs = envelopes |> List.map(fun ee -> ee.Envelope)

                    let traces =
                        envs
                        |> List.choose(fun env ->
                            Envelope.tryGetMetadata "decisionTrace" env
                            |> Option.bind(fun json -> traceCodec.Decode json |> Result.toOption))

                    return (envs, traces)
                | Error pf ->
                    return raise(InvalidOperationException($"[Supply] Failed to read decision traces: {pf.Message}"))
            }

        let explainPorts: ExplainSupplyDecisions.ExplainSupplyPorts =
            {
                GetDecisionTraces =
                    fun _artifactType artifactId ->
                        task {
                            let! envs, _ = readAllSupplyTraces()

                            return
                                envs
                                |> List.filter(fun env -> env.AggregateId = artifactId)
                                |> List.choose(fun env ->
                                    Envelope.tryGetMetadata "decisionTrace" env
                                    |> Option.bind(fun json -> traceCodec.Decode json |> Result.toOption))
                        }
                GetSourceArtifactRefs =
                    fun artifactType artifactId ->
                        task {
                            let! envs, _ = readAllSupplyTraces()

                            return
                                envs
                                |> List.filter(fun env -> env.AggregateId = artifactId)
                                |> List.map(fun env ->
                                    ({
                                        ArtifactType = artifactType
                                        ArtifactId = env.AggregateId
                                        Version = max 1L env.OccurrenceNumber
                                        Properties =
                                            [ "EventType", env.EventType; "AggregateType", env.AggregateType ]
                                            |> Map.ofList
                                    }
                                    : ExplainSupplyDecisions.SupplyExplanation.Model.ExplanationSourceArtifactRef))
                        }
                GetCausalChain =
                    fun decisionIds ->
                        task {
                            let! _, allTraces = readAllSupplyTraces()
                            let idSet = Set.ofList decisionIds
                            return allTraces |> List.filter(fun t -> Set.contains t.DecisionId idSet)
                        }
            }

        // 1. Understand Supply (CA-S-001; recRepo hoisted above ports for BN-C-001 local fact hydration)
        let recCodec = Medhavi.Foundation.Codec.json<UnderstandSupply.SupplyDataRecord.Model.RecordEvent>

        let recDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyDataRecord"
                UnderstandSupply.SupplyDataRecord.ACL.toArsEventId
                (recCodec.Encode >> Result.mapError string)
                traceCodec

        let recProj = ModuleRuntime.createProjectionFactory runtime recCodec

        let undRepo =
            ModuleRuntime.createRepo<
                UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstanding,
                PlanningScopeId,
                UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstandingEvent
             >
                runtime

        let undCodec =
            Medhavi.Foundation.Codec.json<UnderstandSupply.SupplyUnderstanding.Model.SupplyUnderstandingEvent>

        let undDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyUnderstanding"
                UnderstandSupply.SupplyUnderstanding.ACL.toArsEventId
                (undCodec.Encode >> Result.mapError string)
                traceCodec

        let undProj = ModuleRuntime.createProjectionFactory runtime undCodec

        let! (understandCtx: UnderstandSupply.Context.UnderstandSupplyContext) =
            UnderstandSupply.Context.create
                recRepo
                recDeps
                recProj
                UnderstandSupply.SupplyDataRecord.Policies.SupplyDataAcceptancePolicy.defaultPolicy
                undRepo
                undDeps
                undProj
                UnderstandSupply.SupplyUnderstanding.Policies.MaterialityPolicy.defaultPolicy
                UnderstandSupply.SupplyUnderstanding.Policies.CadencePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "UnderstandSupply")

        runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

        // 2. Plan Supply (CA-S-002)
        let planRepo =
            ModuleRuntime.createRepo<
                PlanSupply.SupplyPlan.Model.SupplyPlan,
                SupplyPlanId,
                PlanSupply.SupplyPlan.Model.SupplyPlanEvent
             >
                runtime

        let planCodec = Medhavi.Foundation.Codec.json<PlanSupply.SupplyPlan.Model.SupplyPlanEvent>

        let planDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyPlan"
                PlanSupply.SupplyPlan.ACL.toArsEventId
                (planCodec.Encode >> Result.mapError string)
                traceCodec

        let planProj = ModuleRuntime.createProjectionFactory runtime planCodec

        let! (planCtx: PlanSupply.Context.PlanSupplyContext) =
            PlanSupply.Context.create
                planRepo
                planDeps
                planProj
                PlanSupply.SupplyPlan.Policies.ConstraintRelaxationPolicy.defaultPolicy
                PlanSupply.SupplyPlan.Policies.SupplyPlanAcceptancePolicy.defaultPolicy
                PlanSupply.SupplyPlan.Policies.SupplyPlanPublicationCadencePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                config.DefaultHorizonId
            |> TaskResult.mapError(mapAppStartup "PlanSupply")

        runtime.RegisterStop(fun _ -> task { planCtx.Dispose() })

        // 3. Manage Inventory (CA-S-003)
        let invPosRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryPosition.Model.InventoryPositionAssessment,
                ItemLocationId,
                ManageInventory.InventoryPosition.Model.InventoryPositionEvent
             >
                runtime

        let invPosCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryPosition.Model.InventoryPositionEvent>

        let invPosToArsId =
            function
            | ManageInventory.InventoryPosition.Model.InventoryPositionAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryPositionAssessmentChanged.Id

        let invPosDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryPosition"
                invPosToArsId
                (invPosCodec.Encode >> Result.mapError string)
                traceCodec

        let invPosProj = ModuleRuntime.createProjectionFactory runtime invPosCodec

        let invPolRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignment,
                ItemLocationId,
                ManageInventory.InventoryPolicy.Model.InventoryPolicyEvent
             >
                runtime

        let invPolCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryPolicy.Model.InventoryPolicyEvent>

        let invPolToArsId =
            function
            | ManageInventory.InventoryPolicy.Model.InventoryPolicyAssignmentUpdated _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryPolicyAssignmentUpdated.Id

        let invPolDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryPolicy"
                invPolToArsId
                (invPolCodec.Encode >> Result.mapError string)
                traceCodec

        let invPolProj = ModuleRuntime.createProjectionFactory runtime invPolCodec

        let invHealthRepo =
            ModuleRuntime.createRepo<
                ManageInventory.InventoryHealth.Model.InventoryHealthAssessment,
                InventoryHealthAssessmentId,
                ManageInventory.InventoryHealth.Model.InventoryHealthEvent
             >
                runtime

        let invHealthCodec = Medhavi.Foundation.Codec.json<ManageInventory.InventoryHealth.Model.InventoryHealthEvent>

        let invHealthToArsId =
            function
            | ManageInventory.InventoryHealth.Model.InventoryHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.inventoryHealthAssessmentPublished.Id

        let invHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "InventoryHealth"
                invHealthToArsId
                (invHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let invHealthProj = ModuleRuntime.createProjectionFactory runtime invHealthCodec

        let! (inventoryCtx: ManageInventory.Context.ManageInventoryContext) =
            ManageInventory.Context.create
                invPosRepo
                invPosDeps
                invPosProj
                invPolRepo
                invPolDeps
                invPolProj
                invHealthRepo
                invHealthDeps
                invHealthProj
                ManageInventory.InventoryPolicy.Policies.InventoryPolicyGovernancePolicy.defaultPolicy
                ManageInventory.InventoryHealth.Policies.InventoryHealthAssessmentPolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
                config.DefaultLocationId
            |> TaskResult.mapError(mapAppStartup "ManageInventory")

        runtime.RegisterStop(fun _ -> task { inventoryCtx.Dispose() })

        // 4. Manage Capacity (CA-S-004)
        let capPosRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityPosition.Model.CapacityPositionAssessment,
                PhysicalResourceId,
                ManageCapacity.CapacityPosition.Model.CapacityPositionEvent
             >
                runtime

        let capPosCodec = Medhavi.Foundation.Codec.json<ManageCapacity.CapacityPosition.Model.CapacityPositionEvent>

        let capPosToArsId =
            function
            | ManageCapacity.CapacityPosition.Model.CapacityPositionAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.capacityPositionAssessmentChanged.Id

        let capPosDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CapacityPosition"
                capPosToArsId
                (capPosCodec.Encode >> Result.mapError string)
                traceCodec

        let capPosProj = ModuleRuntime.createProjectionFactory runtime capPosCodec

        let capHealthRepo =
            ModuleRuntime.createRepo<
                ManageCapacity.CapacityHealth.Model.CapacityHealthAssessment,
                CapacityHealthAssessmentId,
                ManageCapacity.CapacityHealth.Model.CapacityHealthEvent
             >
                runtime

        let capHealthCodec = Medhavi.Foundation.Codec.json<ManageCapacity.CapacityHealth.Model.CapacityHealthEvent>

        let capHealthToArsId =
            function
            | ManageCapacity.CapacityHealth.Model.CapacityHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.capacityHealthAssessmentPublished.Id

        let capHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CapacityHealth"
                capHealthToArsId
                (capHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let capHealthProj = ModuleRuntime.createProjectionFactory runtime capHealthCodec

        let! (capacityCtx: ManageCapacity.ManageCapacityContext) =
            ManageCapacity.Context.create
                capPosRepo
                capPosDeps
                capPosProj
                capHealthRepo
                capHealthDeps
                capHealthProj
                ManageCapacity.CapacityPosition.Policies.defaultPolicy
                ManageCapacity.CapacityHealth.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultResourceId
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
            |> TaskResult.mapError(mapAppStartup "ManageCapacity")

        runtime.RegisterStop(fun _ -> task { capacityCtx.Dispose() })

        // 5. Collaborate with Suppliers (CA-S-005)
        let supCommitRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitment,
                SupplierCommitmentId,
                CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentEvent
             >
                runtime

        let supCommitCodec =
            Medhavi.Foundation.Codec.json<CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentEvent>

        let supCommitToArsId =
            function
            | CollaborateWithSuppliers.SupplierCommitment.Model.SupplierCommitmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCommitmentChanged.Id

        let supCommitDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCommitment"
                supCommitToArsId
                (supCommitCodec.Encode >> Result.mapError string)
                traceCodec

        let supCommitProj = ModuleRuntime.createProjectionFactory runtime supCommitCodec

        let supAssessRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessment,
                SupplierId,
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentEvent
             >
                runtime

        let supAssessCodec =
            Medhavi.Foundation.Codec.json<
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentEvent
             >

        let supAssessToArsId =
            function
            | CollaborateWithSuppliers.SupplierCommitmentAssessment.Model.SupplierCommitmentAssessmentChanged _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCommitmentAssessmentChanged.Id

        let supAssessDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCommitmentAssessment"
                supAssessToArsId
                (supAssessCodec.Encode >> Result.mapError string)
                traceCodec

        let supAssessProj = ModuleRuntime.createProjectionFactory runtime supAssessCodec

        let supHealthRepo =
            ModuleRuntime.createRepo<
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessment,
                SupplierCollaborationHealthAssessmentId,
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent
             >
                runtime

        let supHealthCodec =
            Medhavi.Foundation.Codec.json<
                CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthEvent
             >

        let supHealthToArsId =
            function
            | CollaborateWithSuppliers.SupplierCollaborationHealth.Model.SupplierCollaborationHealthAssessmentPublished _ ->
                ArsIdentifiers.EnterpriseEvents.supplierCollaborationHealthAssessmentPublished.Id

        let supHealthDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplierCollaborationHealth"
                supHealthToArsId
                (supHealthCodec.Encode >> Result.mapError string)
                traceCodec

        let supHealthProj = ModuleRuntime.createProjectionFactory runtime supHealthCodec

        let! (supplierCtx: CollaborateWithSuppliers.CollaborateWithSuppliersContext) =
            CollaborateWithSuppliers.Context.create
                supCommitRepo
                supCommitDeps
                supCommitProj
                supAssessRepo
                supAssessDeps
                supAssessProj
                supHealthRepo
                supHealthDeps
                supHealthProj
                CollaborateWithSuppliers.SupplierCommitmentAssessment.Policies.defaultPolicy
                CollaborateWithSuppliers.SupplierCollaborationHealth.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultSupplierId
                config.DefaultItemId
                config.DefaultPlanningScopeId
                config.DefaultPeriodId
            |> TaskResult.mapError(mapAppStartup "CollaborateWithSuppliers")

        runtime.RegisterStop(fun _ -> task { supplierCtx.Dispose() })

        // 6. Procure Materials (CA-S-006) — uses ACL.toArsEventId directly (no inline aliasing lambdas)
        let procRecRepo =
            ModuleRuntime.createRepo<
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendation,
                ProcurementRequirementId,
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendationEvent
             >
                runtime

        let procRecCodec =
            Medhavi.Foundation.Codec.json<
                ProcureMaterials.ProcurementRecommendation.Model.ProcurementRecommendationEvent
             >

        let procRecDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProcurementRecommendation"
                ProcureMaterials.ProcurementRecommendation.ACL.toArsEventId
                (procRecCodec.Encode >> Result.mapError string)
                traceCodec

        let procRecProj = ModuleRuntime.createProjectionFactory runtime procRecCodec

        let procPlanRepo =
            ModuleRuntime.createRepo<
                ProcureMaterials.ProcurementPlan.Model.ProcurementPlan,
                ProcurementPlanId,
                ProcureMaterials.ProcurementPlan.Model.ProcurementPlanEvent
             >
                runtime

        let procPlanCodec = Medhavi.Foundation.Codec.json<ProcureMaterials.ProcurementPlan.Model.ProcurementPlanEvent>

        let procPlanDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProcurementPlan"
                ProcureMaterials.ProcurementPlan.ACL.toArsEventId
                (procPlanCodec.Encode >> Result.mapError string)
                traceCodec

        let procPlanProj = ModuleRuntime.createProjectionFactory runtime procPlanCodec

        let! (procureCtx: ProcureMaterials.ProcureMaterialsContext) =
            ProcureMaterials.Context.create
                procRecRepo
                procRecDeps
                procRecProj
                procPlanRepo
                procPlanDeps
                procPlanProj
                ProcureMaterials.ProcurementRecommendation.Policies.defaultConfig
                ProcureMaterials.ProcurementPlan.Policies.defaultConfig
                knowledge
                ports
                config.DefaultProcurementReqId
                config.DefaultProcurementPlanId
                config.DefaultItemId
                config.DefaultLocationId
                config.DefaultPlanningScopeId
                defaultCycleId
                defaultAuthority
            |> TaskResult.mapError(mapAppStartup "ProcureMaterials")

        runtime.RegisterStop(fun _ -> task { procureCtx.Dispose() })

        // 7. Schedule Production (CA-S-007)
        let schedRepo =
            ModuleRuntime.createRepo<
                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleAggregate,
                string,
                ScheduleProduction.ProductionSchedule.Model.ProductionScheduleEvent
             >
                runtime

        let schedCodec =
            Medhavi.Foundation.Codec.json<ScheduleProduction.ProductionSchedule.Model.ProductionScheduleEvent>

        let schedDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "ProductionSchedule"
                ScheduleProduction.ProductionSchedule.ACL.toArsEventId
                (schedCodec.Encode >> Result.mapError string)
                traceCodec

        let schedProj = ModuleRuntime.createProjectionFactory runtime schedCodec

        let pubSchedRepo =
            ModuleRuntime.createRepo<
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleAggregate,
                string,
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleEvent
             >
                runtime

        let pubSchedCodec =
            Medhavi.Foundation.Codec.json<
                ScheduleProduction.PublishedProductionSchedule.Model.PublishedProductionScheduleEvent
             >

        let pubSchedDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PublishedProductionSchedule"
                ScheduleProduction.PublishedProductionSchedule.ACL.toArsEventId
                (pubSchedCodec.Encode >> Result.mapError string)
                traceCodec

        let pubSchedProj = ModuleRuntime.createProjectionFactory runtime pubSchedCodec

        let! (scheduleCtx: ScheduleProduction.ScheduleProductionContext) =
            ScheduleProduction.Context.create
                schedRepo
                schedDeps
                schedProj
                pubSchedRepo
                pubSchedDeps
                pubSchedProj
                knowledge
                ports
                config.DefaultResourceId
                config.DefaultPeriodId
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ScheduleProduction")

        runtime.RegisterStop(fun _ -> task { scheduleCtx.Dispose() })

        // 8. Manage Distribution (CA-S-008)
        let distRecRepo =
            ModuleRuntime.createRepo<
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationAggregate,
                DistributionRequirementId,
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationEvent
             >
                runtime

        let distRecCodec =
            Medhavi.Foundation.Codec.json<
                ManageDistribution.DistributionRecommendation.Model.DistributionRecommendationEvent
             >

        let distRecDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DistributionRecommendation"
                ManageDistribution.DistributionRecommendation.ACL.toArsEventId
                (distRecCodec.Encode >> Result.mapError string)
                traceCodec

        let distRecProj = ModuleRuntime.createProjectionFactory runtime distRecCodec

        let distPlanRepo =
            ModuleRuntime.createRepo<
                ManageDistribution.DistributionPlan.Model.DistributionPlanAggregate,
                DistributionPlanId,
                ManageDistribution.DistributionPlan.Model.DistributionPlanEvent
             >
                runtime

        let distPlanCodec =
            Medhavi.Foundation.Codec.json<ManageDistribution.DistributionPlan.Model.DistributionPlanEvent>

        let distPlanDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "DistributionPlan"
                ManageDistribution.DistributionPlan.ACL.toArsEventId
                (distPlanCodec.Encode >> Result.mapError string)
                traceCodec

        let distPlanProj = ModuleRuntime.createProjectionFactory runtime distPlanCodec

        let! (distributionCtx: ManageDistribution.Context.ManageDistributionContext) =
            ManageDistribution.Context.create
                distRecRepo
                distRecDeps
                distRecProj
                ManageDistribution.DistributionRecommendation.Policies.defaultDistributionPolicy
                distPlanRepo
                distPlanDeps
                distPlanProj
                ManageDistribution.DistributionPlan.Policies.defaultDistributionPlanPublicationPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
                defaultCycleId
            |> TaskResult.mapError(mapAppStartup "ManageDistribution")

        runtime.RegisterStop(fun _ -> task { distributionCtx.Dispose() })

        // 9. Sense Supply Changes (CA-S-009)
        let senseRepo =
            ModuleRuntime.createRepo<
                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeAssessmentAggregate,
                SupplyChangeAssessmentId,
                SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeEvent
             >
                runtime

        let senseCodec =
            Medhavi.Foundation.Codec.json<SenseSupplyChanges.SupplyChangeAssessment.Model.SupplyChangeEvent>

        let senseDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyChangeAssessment"
                SenseSupplyChanges.SupplyChangeAssessment.ACL.toArsEventId
                (senseCodec.Encode >> Result.mapError string)
                traceCodec

        let senseProj = ModuleRuntime.createProjectionFactory runtime senseCodec

        let! (senseCtx: SenseSupplyChanges.Context.SenseSupplyChangesContext) =
            SenseSupplyChanges.Context.create
                senseRepo
                senseDeps
                senseProj
                SenseSupplyChanges.SupplyChangeAssessment.Policies.defaultPolicy
                knowledge
                ports
            |> TaskResult.mapError(mapAppStartup "SenseSupplyChanges")

        runtime.RegisterStop(fun _ -> task { senseCtx.Dispose() })

        // 10. Evaluate Supply Quality (CA-S-010)
        let qualRepo =
            ModuleRuntime.createRepo<
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessment,
                SupplyQualityAssessmentId,
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentEvent
             >
                runtime

        let qualCodec =
            Medhavi.Foundation.Codec.json<
                EvaluateSupplyQuality.SupplyQualityAssessment.Model.SupplyQualityAssessmentEvent
             >

        let qualDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyQualityAssessment"
                EvaluateSupplyQuality.SupplyQualityAssessment.ACL.toArsEventId
                (qualCodec.Encode >> Result.mapError string)
                traceCodec

        let qualProj = ModuleRuntime.createProjectionFactory runtime qualCodec

        let! (qualityCtx: EvaluateSupplyQuality.Context.EvaluateSupplyQualityContext) =
            EvaluateSupplyQuality.Context.create
                qualRepo
                qualDeps
                qualProj
                EvaluateSupplyQuality.SupplyQualityAssessment.Policies.defaultPolicy
                knowledge
                ports
            |> TaskResult.mapError(mapAppStartup "EvaluateSupplyQuality")

        runtime.RegisterStop(fun _ -> task { qualityCtx.Dispose() })

        // 11. Detect Supply Exceptions (CA-S-011)
        let excRepo =
            ModuleRuntime.createRepo<
                DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionAssessment,
                SupplyExceptionId,
                DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionEvent
             >
                runtime

        let excCodec =
            Medhavi.Foundation.Codec.json<DetectSupplyExceptions.SupplyExceptionAssessment.Model.SupplyExceptionEvent>

        let excDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyExceptionAssessment"
                DetectSupplyExceptions.SupplyExceptionAssessment.ACL.toArsEventId
                (excCodec.Encode >> Result.mapError string)
                traceCodec

        let excProj = ModuleRuntime.createProjectionFactory runtime excCodec

        let! (exceptionCtx: DetectSupplyExceptions.Context.DetectSupplyExceptionsContext) =
            DetectSupplyExceptions.Context.create
                excRepo
                excDeps
                excProj
                DetectSupplyExceptions.SupplyExceptionAssessment.Policies.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "DetectSupplyExceptions")

        runtime.RegisterStop(fun _ -> task { exceptionCtx.Dispose() })

        // 12. Explain Supply Decisions (CA-S-012) — BN-S-110 notification node publishes via EventTransport with explicit error propagation.
        let explRepo =
            ModuleRuntime.createRepo<
                ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanation,
                SupplyExplanationId,
                ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanationEvent
             >
                runtime

        let explCodec =
            Medhavi.Foundation.Codec.json<ExplainSupplyDecisions.SupplyExplanation.Model.SupplyExplanationEvent>

        let explDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyExplanation"
                ExplainSupplyDecisions.SupplyExplanation.ACL.toArsEventId
                (explCodec.Encode >> Result.mapError string)
                traceCodec

        let explProj = ModuleRuntime.createProjectionFactory runtime explCodec
        let notifCodec = Medhavi.Foundation.Codec.json<SupplyExplanationNotification>

        let dispatchNotification (notif: SupplyExplanationNotification) : Task<unit> =
            task {
                match notifCodec.Encode notif with
                | Ok json ->
                    let envelope =
                        Envelope.Create(
                            eventType = ArsIdentifiers.BusinessNotifications.supplyExplanationRecorded.Id,
                            domainCode = "S",
                            aggregateType = "SupplyExplanationNotification",
                            aggregateId = notif.ExplanationId,
                            occurrenceNumber = 1L,
                            capabilityId = ArsIdentifiers.Capabilities.explainSupply.Id,
                            dataJson = json
                        )

                    match!
                        platform.EventTransport.Publish
                            "category-SupplyExplanationNotification"
                            [ envelope ]
                            ExpectedRevision.Any
                            CancellationToken.None
                    with
                    | Ok _ -> return ()
                    | Error pf ->
                        return
                            raise(
                                InvalidOperationException(
                                    $"[Supply] BN-S-110 notification publish failed for '{notif.ExplanationId}': {pf.Message}"
                                )
                            )
                | Error err ->
                    return
                        raise(
                            InvalidOperationException(
                                $"[Supply] BN-S-110 notification encode failed for '{notif.ExplanationId}': {err}"
                            )
                        )
            }

        let! (explainCtx: ExplainSupplyDecisions.Context.ExplainSupplyDecisionsContext) =
            ExplainSupplyDecisions.Context.create
                explRepo
                explDeps
                knowledge
                explProj
                ExplainSupplyDecisions.SupplyExplanation.Policies.defaultExplanationPolicy
                explainPorts
                dispatchNotification
            |> TaskResult.mapError(mapAppStartup "ExplainSupplyDecisions")

        runtime.RegisterStop(fun _ -> task { explainCtx.Dispose() })

        // 13. Learn From Supply (CA-S-013) — uses ACL.toArsEventId directly (no inline aliasing lambda)
        let learnRepo =
            ModuleRuntime.createRepo<
                LearnFromSupply.SupplyLearning.Model.SupplyLearning,
                SupplyLearningId,
                LearnFromSupply.SupplyLearning.Model.SupplyLearningEvent
             >
                runtime

        let learnCodec = Medhavi.Foundation.Codec.json<LearnFromSupply.SupplyLearning.Model.SupplyLearningEvent>

        let learnDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "SupplyLearning"
                LearnFromSupply.SupplyLearning.ACL.toArsEventId
                (learnCodec.Encode >> Result.mapError string)
                traceCodec

        let learnProj = ModuleRuntime.createProjectionFactory runtime learnCodec

        let! (learnCtx: LearnFromSupply.SupplyLearningContext) =
            LearnFromSupply.Context.create
                learnRepo
                learnDeps
                knowledge
                learnProj
                LearnFromSupply.SupplyLearning.Policies.defaultLearningPolicy
            |> TaskResult.mapError(mapAppStartup "LearnFromSupply")

        runtime.RegisterStop(fun _ -> task { learnCtx.Dispose() })

        let api: SupplyModuleApi =
            {
                UnderstandSupplyApi = understandCtx.Commands.Understanding
                SupplyDataRecordApi = understandCtx.Commands.Records
                SupplyUnderstandingQueries = adaptQuery PlanningScopeId.create understandCtx.UnderstandingQueries
                SupplyDataRecordQueries = adaptQuery SupplyDataRecordId.create understandCtx.RecordQueries
                SupplyPlanApi = planCtx.Commands.Plan
                SupplyPlanQueries = adaptQuery SupplyPlanId.create planCtx.PlanQueries
                ManageInventoryApis = inventoryCtx.Commands
                InventoryPositionQueries = adaptQuery ItemLocationId.create inventoryCtx.PositionQueries
                InventoryPolicyQueries = adaptQuery ItemLocationId.create inventoryCtx.PolicyQueries
                InventoryHealthQueries = adaptQuery InventoryHealthAssessmentId.create inventoryCtx.HealthQueries
                ManageCapacityApis = capacityCtx.Commands
                CapacityPositionQueries = adaptQuery PhysicalResourceId.create capacityCtx.PositionQueries
                CapacityHealthQueries = adaptQuery CapacityHealthAssessmentId.create capacityCtx.HealthQueries
                CollaborateWithSuppliersApis = supplierCtx.Commands
                SupplierCommitmentQueries = adaptQuery SupplierCommitmentId.create supplierCtx.CommitmentQueries
                SupplierAssessmentQueries = adaptQuery SupplierId.create supplierCtx.AssessmentQueries
                SupplierHealthQueries =
                    adaptQuery SupplierCollaborationHealthAssessmentId.create supplierCtx.HealthQueries
                ProcureMaterialsApis = procureCtx.Commands
                ProcurementRecommendationQueries =
                    adaptQuery ProcurementRequirementId.create procureCtx.RecommendationQueries
                ProcurementPlanQueries = adaptQuery ProcurementPlanId.create procureCtx.PlanQueries
                ScheduleProductionApis = scheduleCtx.Commands
                ProductionScheduleQueries = adaptQuery Ok scheduleCtx.ScheduleQueries
                PublishedScheduleQueries = adaptQuery Ok scheduleCtx.PublishedQueries
                ManageDistributionApis = distributionCtx.Commands
                DistributionRecommendationQueries =
                    adaptQuery DistributionRequirementId.create distributionCtx.RecommendationQueries
                DistributionPlanQueries = adaptQuery DistributionPlanId.create distributionCtx.PlanQueries
                SupplyChangeApi =
                    {
                        Assess = senseCtx.Commands.Assess
                        Archive = senseCtx.Commands.Archive
                    }
                SupplyChangeQueries = adaptQuery SupplyChangeAssessmentId.create senseCtx.Queries
                SupplyQualityApi =
                    {
                        Evaluate = qualityCtx.Commands.Evaluate
                    }
                SupplyQualityQueries = adaptQuery SupplyQualityAssessmentId.create qualityCtx.Queries
                SupplyExceptionApi = exceptionCtx.Commands.Exceptions
                SupplyExceptionQueries = adaptQuery SupplyExceptionId.create exceptionCtx.Queries
                SupplyExplanationApi = explainCtx.Commands.Explanation
                SupplyExplanationQueries = adaptQuery SupplyExplanationId.create explainCtx.Queries
                SupplyLearningApi = learnCtx.Commands
                SupplyLearningQueries = adaptQuery SupplyLearningId.create learnCtx.Queries
            }

        return
            {
                Name = "Supply"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
