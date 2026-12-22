/// Opaque Bounded-Context Hosting Boundary for Medhavi.Promise and exposes flat Medhavi.Contracts.PromiseModuleApi via HostedModule.
module Medhavi.Promise.Module

open System
open System.Threading
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Promise
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.SharedKernel.BusinessNotifications
open Medhavi.Promise

type PromiseConfig = { DefaultPlanningScopeId: string }

type private PromiseMdMsg =
    | PrMdSet of MasterDataCatalogPublishedNotification
    | PrMdTryGet of AsyncReplyChannel<MasterDataCatalogPublishedNotification option>
    | PrMdStop of AsyncReplyChannel<unit>

let private createLocalMasterDataReader (runtime: ModuleRuntime.ModuleRuntime) (platform: PlatformDeps) =
    let codec = Medhavi.Foundation.Codec.json<MasterDataCatalogPublishedNotification>

    let agent =
        MailboxProcessor<PromiseMdMsg>.Start(fun inbox ->
            let rec loop (current: MasterDataCatalogPublishedNotification option) =
                async {
                    match! inbox.Receive() with
                    | PrMdStop ch ->
                        ch.Reply()
                        return ()
                    | PrMdSet snap ->
                        let next =
                            match current with
                            | Some prev when prev.CatalogVersion > snap.CatalogVersion -> current
                            | _ -> Some snap
                        return! loop next
                    | PrMdTryGet ch ->
                        ch.Reply current
                        return! loop current
                }

            loop None)

    let applyEnv (env: EnvelopedEvent) : Result<unit, PortFailure> =
        if env.Envelope.EventType = MasterDataNotificationContracts.catalogPublished.NotificationId then
            match codec.Decode env.Envelope.DataJson with
            | Ok snap ->
                agent.Post(PrMdSet snap)
                Ok()
            | Error err -> Error(PortFailure.SerializationFailure("BN-M-001", string err))
        else
            Ok()

    let _sub =
        runtime.RegisterDeferredSubscription
            "Promise.MasterDataSnapshot"
            (SubscriptionMode.Stream "category-MasterDataCatalogSnapshot")
            (fun env _ctx -> Task.FromResult(applyEnv env))

    runtime.RegisterStop(fun _ -> agent.PostAndAsyncReply PrMdStop |> Async.StartAsTask)

    fun () ->
        task {
            match! agent.PostAndAsyncReply PrMdTryGet |> Async.StartAsTask with
            | Some snap -> return Some snap
            | None ->
                match! platform.EventTransport.ReadStream "category-MasterDataCatalogSnapshot" None None CancellationToken.None with
                | Ok events ->
                    for ev in events do
                        applyEnv ev |> ignore
                    return! agent.PostAndAsyncReply PrMdTryGet |> Async.StartAsTask
                | Error _ -> return None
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

let bootstrap
    (config: PromiseConfig)
    (platform: PlatformDeps)
    : TaskResult<HostedModule<PromiseModuleApi>, StartupError> =
    taskResult {
        let! (scopeId: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration("Promise", $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime "Promise" platform
        let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext "Promise"
        let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
        let getMasterData = createLocalMasterDataReader runtime platform

        let mapAppStartup (cap: string) (err: ApplicationError) =
            StartupError.InfrastructureFailure("Promise", PortFailure.Unavailable(cap, err.Message))

        // Cross-BC ports backed by autonomous local BN-M-001 replicated read model (O2 ratified).
        let ports: PromisePorts =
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
                CustomerExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.Customers |> List.contains(CustomerId.value id)
                            | None -> return false
                        }
                PlanningScopeExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.PlanningScopes |> List.contains(PlanningScopeId.value id)
                            | None -> return false
                        }
                PhysicalResourceExists =
                    fun id ->
                        task {
                            match! getMasterData() with
                            | Some snap -> return snap.Resources |> List.contains(PhysicalResourceId.value id)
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
                                                $"[Promise] SourceReliability not registered for source '{src}' in MasterData catalog (BR-M-007)."
                                            )
                                        )
                            | None ->
                                return
                                    raise(
                                        InvalidOperationException(
                                            $"[Promise] MasterData BN-M-001 snapshot unavailable while resolving SourceReliability('{src}')."
                                        )
                                    )
                        }
                GetCustomerProfileFact = fun _ -> task { return None }
                GetNetworkInventoryFacts = fun _ -> task { return [] }
                GetInboundReplenishmentFacts = fun _ _ -> task { return [] }
                GetCapacitySlotFacts = fun _ _ _ -> task { return [] }
                GetBomComponentFacts =
                    fun parentId ->
                        task {
                            match! getMasterData() with
                            | None -> return []
                            | Some snap ->
                                let parentKey = ItemId.value parentId

                                return
                                    snap.Boms
                                    |> List.filter(fun b -> b.ParentItem = parentKey)
                                    |> List.choose(fun b ->
                                        match ItemId.create b.ComponentItem with
                                        | Ok compId ->
                                            Some
                                                {
                                                    ParentItem = parentId
                                                    ComponentItem = compId
                                                    UsageQuantity = b.UsageQuantity
                                                    ScrapFactor = b.ScrapFactor
                                                    LeadTimeDays = 0
                                                }
                                        | Error _ -> None)
                        }
                GetTransportationLaneFact = fun _ _ -> task { return None }
                GetItemCostFact =
                    fun itemId ->
                        task {
                            match! getMasterData() with
                            | None -> return None
                            | Some snap ->
                                return
                                    snap.Items
                                    |> List.tryFind(fun i -> i.ItemId = ItemId.value itemId)
                                    |> Option.map(fun i ->
                                        {
                                            Item = itemId
                                            StandardCogs = i.StandardCogs
                                            ListPrice = i.ListPrice
                                        })
                        }
                GetActiveDisruptionSignals = fun _ -> task { return [] }
                GetItemPlanningPriority = fun _ -> task { return None }
                GetCommitmentSummary = fun _ -> task { return None }
            }

        // 1. Understand Orders (CA-P-001)
        let obRepo =
            ModuleRuntime.createRepo<
                UnderstandOrders.OrderBookSnapshot.Model.OrderBookSnapshot,
                OrderBookSnapshotId,
                UnderstandOrders.OrderBookSnapshot.Model.OrderBookEvent
             >
                runtime

        let obCodec = Medhavi.Foundation.Codec.json<UnderstandOrders.OrderBookSnapshot.Model.OrderBookEvent>

        let obDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "OrderBookSnapshot"
                UnderstandOrders.OrderBookSnapshot.ACL.toArsEventId
                (obCodec.Encode >> Result.mapError string)
                traceCodec

        let obProj = ModuleRuntime.createProjectionFactory runtime obCodec

        let cpRepo =
            ModuleRuntime.createRepo<
                UnderstandOrders.CustomerPromiseProfile.Model.CustomerPromiseProfile,
                CustomerId,
                UnderstandOrders.CustomerPromiseProfile.Model.CustomerProfileEvent
             >
                runtime

        let cpCodec = Medhavi.Foundation.Codec.json<UnderstandOrders.CustomerPromiseProfile.Model.CustomerProfileEvent>

        let cpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "CustomerPromiseProfile"
                UnderstandOrders.CustomerPromiseProfile.ACL.toArsEventId
                (cpCodec.Encode >> Result.mapError string)
                traceCodec

        let cpProj = ModuleRuntime.createProjectionFactory runtime cpCodec

        let! (understandCtx: UnderstandOrders.Context.UnderstandOrdersContext) =
            UnderstandOrders.Context.create
                obRepo
                obDeps
                obProj
                UnderstandOrders.OrderBookSnapshot.Policies.OrderValidationPolicy.defaultPolicy
                UnderstandOrders.OrderBookSnapshot.Policies.OrderLifecyclePolicy.defaultPolicy
                cpRepo
                cpDeps
                cpProj
                UnderstandOrders.CustomerPromiseProfile.Policies.CustomerProfilePolicy.defaultPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "UnderstandOrders")

        runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

        // 2. Allocate Supply (CA-P-002)
        let alRepo =
            ModuleRuntime.createRepo<
                AllocateSupply.AllocationPool.Model.AllocationPool,
                AllocationPoolId,
                AllocateSupply.AllocationPool.Model.AllocationPoolEvent
             >
                runtime

        let alCodec = Medhavi.Foundation.Codec.json<AllocateSupply.AllocationPool.Model.AllocationPoolEvent>

        let alDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "AllocationPool"
                AllocateSupply.AllocationPool.ACL.toArsEventId
                (alCodec.Encode >> Result.mapError string)
                traceCodec

        let alProj = ModuleRuntime.createProjectionFactory runtime alCodec

        let! (allocCtx: AllocateSupply.Context.AllocateSupplyContext) =
            AllocateSupply.Context.create
                alRepo
                alDeps
                alProj
                AllocateSupply.AllocationPool.Policies.defaultAllocationGovernancePolicy
                AllocateSupply.AllocationPool.Policies.defaultChannelOverdrawPolicy
                AllocateSupply.AllocationPool.Policies.defaultDynamicPriorityPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "AllocateSupply")

        runtime.RegisterStop(fun _ -> task { allocCtx.Dispose() })

        // 3. Reserve Inventory (CA-P-003)
        let resRepo =
            ModuleRuntime.createRepo<
                ReserveInventory.TemporaryReservation.Model.TemporaryReservation,
                TemporaryReservationId,
                ReserveInventory.TemporaryReservation.Model.TemporaryReservationEvent
             >
                runtime

        let resCodec =
            Medhavi.Foundation.Codec.json<ReserveInventory.TemporaryReservation.Model.TemporaryReservationEvent>

        let resDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "TemporaryReservation"
                ReserveInventory.TemporaryReservation.ACL.toArsEventId
                (resCodec.Encode >> Result.mapError string)
                traceCodec

        let resProj = ModuleRuntime.createProjectionFactory runtime resCodec

        let! (resCtx: ReserveInventory.Context.ReserveInventoryContext) =
            ReserveInventory.Context.create
                resRepo
                resDeps
                resProj
                ReserveInventory.TemporaryReservation.Policies.defaultTemporaryReservationPolicy
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "ReserveInventory")

        runtime.RegisterStop(fun _ -> task { resCtx.Dispose() })

        // 4. Evaluate ATP (CA-P-004)
        let atpCodec = Medhavi.Foundation.Codec.json<EvaluateATP.Model.PromiseEvaluationEvent>

        let atpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EvaluateATP"
                EvaluateATP.ACL.toArsEventId
                (atpCodec.Encode >> Result.mapError string)
                traceCodec

        let! (atpCtx: EvaluateATP.Context.EvaluateATPContext) =
            EvaluateATP.Context.create
                atpDeps
                EvaluateATP.Policies.defaultMultiOptionPolicy
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EvaluateATP")

        runtime.RegisterStop(fun _ -> task { atpCtx.Dispose() })

        // 5. Evaluate CTP (CA-P-005)
        let ctpCodec = Medhavi.Foundation.Codec.json<EvaluateCTP.Model.CTPEvent>

        let ctpDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "EvaluateCTP"
                EvaluateCTP.ACL.toArsEventId
                (ctpCodec.Encode >> Result.mapError string)
                traceCodec

        let! (ctpCtx: EvaluateCTP.Context.EvaluateCTPContext) =
            EvaluateCTP.Context.create
                ctpDeps
                EvaluateCTP.Policies.defaultCTPPolicy
                EvaluateATP.Policies.defaultMultiOptionPolicy
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EvaluateCTP")

        runtime.RegisterStop(fun _ -> task { ctpCtx.Dispose() })

        // 6. Establish Commitments (CA-P-006) — strictly owns its own OrderCommitment repository (no sharing!).
        let commRepo =
            ModuleRuntime.createRepo<
                EstablishCommitments.OrderCommitment.Model.OrderCommitment,
                OrderCommitmentId,
                EstablishCommitments.OrderCommitment.Model.OrderCommitmentEvent
             >
                runtime

        let commCodec = Medhavi.Foundation.Codec.json<EstablishCommitments.OrderCommitment.Model.OrderCommitmentEvent>

        let commDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "OrderCommitment"
                EstablishCommitments.OrderCommitment.ACL.toArsEventId
                (commCodec.Encode >> Result.mapError string)
                traceCodec

        let commProj = ModuleRuntime.createProjectionFactory runtime commCodec

        let explRepo =
            ModuleRuntime.createRepo<
                EstablishCommitments.PromiseExplanation.Model.PromiseExplanation,
                PromiseExplanationId,
                EstablishCommitments.PromiseExplanation.Model.PromiseExplanationEvent
             >
                runtime

        let explCodec =
            Medhavi.Foundation.Codec.json<EstablishCommitments.PromiseExplanation.Model.PromiseExplanationEvent>

        let explDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseExplanation"
                EstablishCommitments.PromiseExplanation.ACL.toArsEventId
                (explCodec.Encode >> Result.mapError string)
                traceCodec

        let explProj = ModuleRuntime.createProjectionFactory runtime explCodec

        let! (commCtx: EstablishCommitments.Context.EstablishCommitmentsContext) =
            EstablishCommitments.Context.create
                commRepo
                commDeps
                commProj
                EstablishCommitments.OrderCommitment.Policies.defaultCommitmentPolicy
                explRepo
                explDeps
                explProj
                knowledge
                ports
                config.DefaultPlanningScopeId
            |> TaskResult.mapError(mapAppStartup "EstablishCommitments")

        runtime.RegisterStop(fun _ -> task { commCtx.Dispose() })

        // 7. Assess Promise Risk (CA-P-007) — decoupled from EstablishCommitments repo (uses PromisePorts).
        let riskRepo =
            ModuleRuntime.createRepo<
                AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskAssessment,
                PromiseRiskAssessmentId,
                AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskEvent
             >
                runtime

        let riskCodec = Medhavi.Foundation.Codec.json<AssessPromiseRisk.PromiseRiskAssessment.Model.PromiseRiskEvent>

        let riskDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseRiskAssessment"
                AssessPromiseRisk.PromiseRiskAssessment.ACL.toArsEventId
                (riskCodec.Encode >> Result.mapError string)
                traceCodec

        let riskProj = ModuleRuntime.createProjectionFactory runtime riskCodec

        let! (riskCtx: AssessPromiseRisk.Context.AssessPromiseRiskContext) =
            AssessPromiseRisk.Context.create
                riskRepo
                riskDeps
                riskProj
                AssessPromiseRisk.PromiseRiskAssessment.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "AssessPromiseRisk")

        runtime.RegisterStop(fun _ -> task { riskCtx.Dispose() })

        // 8. Manage Backorders (CA-P-008)
        let boRepo =
            ModuleRuntime.createRepo<
                ManageBackorders.BackorderRecord.Model.BackorderRecord,
                BackorderId,
                ManageBackorders.BackorderRecord.Model.BackorderEvent
             >
                runtime

        let boCodec = Medhavi.Foundation.Codec.json<ManageBackorders.BackorderRecord.Model.BackorderEvent>

        let boDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "BackorderRecord"
                ManageBackorders.BackorderRecord.ACL.toArsEventId
                (boCodec.Encode >> Result.mapError string)
                traceCodec

        let boProj = ModuleRuntime.createProjectionFactory runtime boCodec

        let! (boCtx: ManageBackorders.Context.ManageBackordersContext) =
            ManageBackorders.Context.create
                boRepo
                boDeps
                boProj
                ManageBackorders.BackorderRecord.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "ManageBackorders")

        runtime.RegisterStop(fun _ -> task { boCtx.Dispose() })

        // 9. Resolve Exceptions (CA-P-009) — decoupled from EstablishCommitments repo (uses PromisePorts).
        let excRepo =
            ModuleRuntime.createRepo<
                ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionAssessment,
                PromiseExceptionId,
                ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionEvent
             >
                runtime

        let excCodec =
            Medhavi.Foundation.Codec.json<ResolveExceptions.PromiseExceptionAssessment.Model.PromiseExceptionEvent>

        let excDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseExceptionAssessment"
                ResolveExceptions.PromiseExceptionAssessment.ACL.toArsEventId
                (excCodec.Encode >> Result.mapError string)
                traceCodec

        let excProj = ModuleRuntime.createProjectionFactory runtime excCodec

        let! (excCtx: ResolveExceptions.Context.ResolveExceptionsContext) =
            ResolveExceptions.Context.create
                excRepo
                excDeps
                excProj
                ResolveExceptions.PromiseExceptionAssessment.Policies.defaultPolicy
                knowledge
                ports
                scopeId
            |> TaskResult.mapError(mapAppStartup "ResolveExceptions")

        runtime.RegisterStop(fun _ -> task { excCtx.Dispose() })

        // 10. Measure Performance (CA-P-010)
        let qaRepo =
            ModuleRuntime.createRepo<
                MeasurePerformance.PromiseQualityAssessment.Model.PromiseQualityAssessment,
                PromiseQualityAssessmentId,
                MeasurePerformance.PromiseQualityAssessment.Model.CommitmentQualityEvent
             >
                runtime

        let qaCodec =
            Medhavi.Foundation.Codec.json<MeasurePerformance.PromiseQualityAssessment.Model.CommitmentQualityEvent>

        let qaDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseQualityAssessment"
                MeasurePerformance.PromiseQualityAssessment.ACL.toArsEventId
                (qaCodec.Encode >> Result.mapError string)
                traceCodec

        let qaProj = ModuleRuntime.createProjectionFactory runtime qaCodec

        let! (qaCtx: MeasurePerformance.Context.MeasurePerformanceContext) =
            MeasurePerformance.Context.create
                qaRepo
                qaDeps
                qaProj
                MeasurePerformance.PromiseQualityAssessment.Policies.SlaMeasurementPolicy.defaultPolicy
                knowledge
            |> TaskResult.mapError(mapAppStartup "MeasurePerformance")

        runtime.RegisterStop(fun _ -> task { qaCtx.Dispose() })

        // 11. Learn From Promises (CA-P-011)
        let lnRepo =
            ModuleRuntime.createRepo<
                LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationModel,
                PromiseLearningId,
                LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationEvent
             >
                runtime

        let lnCodec =
            Medhavi.Foundation.Codec.json<LearnFromPromises.PromiseCalibrationModel.Model.PromiseCalibrationEvent>

        let lnDeps =
            ModuleRuntime.createTransportDeps
                runtime
                "PromiseCalibrationModel"
                LearnFromPromises.PromiseCalibrationModel.ACL.toArsEventId
                (lnCodec.Encode >> Result.mapError string)
                traceCodec

        let lnProj = ModuleRuntime.createProjectionFactory runtime lnCodec

        let! (lnCtx: LearnFromPromises.Context.LearnFromPromisesContext) =
            LearnFromPromises.Context.create
                lnRepo
                lnDeps
                lnProj
                LearnFromPromises.PromiseCalibrationModel.Policies.PromisingModelCalibrationPolicy.defaultPolicy
                knowledge
            |> TaskResult.mapError(mapAppStartup "LearnFromPromises")

        runtime.RegisterStop(fun _ -> task { lnCtx.Dispose() })

        let evaluateAtp (req: EvaluateATPOptionsReq) : Task<Result<ATPFeasibilityAssessmentDto, ApiError>> =
            taskResult {
                let! assessment = atpCtx.Commands.Evaluate req |> TaskResult.mapError AclHelpers.mapAppErrorToApiError

                return EvaluateATP.Projections.mapAssessmentToDto assessment
            }

        let evaluateCtp (req: EvaluateCTPOptionsReq) : Task<Result<CTPFeasibilityAssessmentDto, ApiError>> =
            taskResult {
                let! assessment = ctpCtx.Commands.Evaluate req |> TaskResult.mapError AclHelpers.mapAppErrorToApiError

                return EvaluateCTP.Projections.mapToDto assessment
            }

        let api: PromiseModuleApi =
            {
                OrderBook = understandCtx.Commands.OrderBook
                CustomerProfiles = understandCtx.Commands.CustomerProfiles
                OrderBookQueries = adaptQuery OrderBookSnapshotId.create understandCtx.OrderBookQueries
                CustomerProfileQueries = adaptQuery CustomerId.create understandCtx.CustomerProfileQueries
                Allocation = allocCtx.Commands.Allocation
                AllocationQueries = adaptQuery AllocationPoolId.create allocCtx.AllocationQueries
                Reservation = resCtx.Commands.Reservations
                ReservationQueries = adaptQuery TemporaryReservationId.create resCtx.ReservationQueries
                Evaluation =
                    {
                        EvaluateATP = evaluateAtp
                        EvaluateCTP = evaluateCtp
                    }
                Commitments = commCtx.Commands.Commitment
                CommitmentQueries = adaptQuery OrderCommitmentId.create commCtx.CommitmentQueries
                Explanation = commCtx.Commands.Explanation
                ExplanationQueries = adaptQuery PromiseExplanationId.create commCtx.ExplanationQueries
                Risk = riskCtx.Commands.Risk
                RiskQueries = adaptQuery PromiseRiskAssessmentId.create riskCtx.RiskQueries
                Backorder = boCtx.Commands.Backorders
                BackorderQueries = adaptQuery BackorderId.create boCtx.BackorderQueries
                ExceptionApi = excCtx.Commands.Exception
                ExceptionQueries = adaptQuery PromiseExceptionId.create excCtx.ExceptionQueries
                Quality = qaCtx.Commands
                QualityQueries = adaptQuery PromiseQualityAssessmentId.create qaCtx.QualityQueries
                Learning = lnCtx.Commands
                LearningQueries = adaptQuery PromiseLearningId.create lnCtx.LearningQueries
            }

        return
            {
                Name = "Promise"
                Api = api
                Start = runtime.Start
                Health = runtime.Health
                Stop = runtime.Stop
            }
    }
