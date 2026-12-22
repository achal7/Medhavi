/// Opt-in development/demo data seeder (gated behind Seed:Enabled = true).
/// Calls ONLY flat Medhavi.Contracts ModuleApi records via NexusHost.
/// Zero ExecutionContextHolder, zero Task.Delay sleeps (uses event-driven QueryService.SubscribeApiEvents).
/// NOTE: Cross-BC CorrelationId propagation across exemplar seed chains awaits Phase 2B migration
/// of capability APIs to explicit ExecutionContext (runCapabilityWithContext).
module Medhavi.Nexus.Composition.DemoSeeder

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open System.Threading
open System.Threading.Tasks
open Medhavi.Contracts
open Medhavi.Contracts.Core
open Medhavi.Contracts.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Contracts.Supply
open Medhavi.Contracts.Promise
open Medhavi.Nexus.Composition.ComposeHost

type EnterprisePictureSeed =
    { PlanningScopeId: string
      DemandReferences: string list
      SupplyReferences: string list
      InventoryReferences: string list
      CompositionTime: DateTimeOffset
      Publish: bool
      VersionNumber: int
      PublicationTime: DateTimeOffset }

type CoreSeedDocument =
    { Demands: RecordDemandReq list
      Exceptions: ExceptionEvidenceReq list
      ItemTransitions: RecognizeItemTransitionReq list
      EnterprisePictures: EnterprisePictureSeed list }

type UnderstandingSeed =
    { PlanningScopeId: string
      EvidencePictureVersion: int64
      Publish: bool
      IsPeriodicRefresh: bool }

type HistoricalPairSeed = { Quantity: decimal; Price: decimal }

type ForecastCycleSeed =
    { PlanningScopeId: string
      HorizonStart: DateTimeOffset
      HorizonEnd: DateTimeOffset
      InitiationReason: string
      ChampionModelId: string option
      ProduceProjection: bool
      Publish: bool }

type QualityEvaluationSeed =
    { ScopeId: string
      EvaluationPeriodStart: DateTimeOffset
      EvaluationPeriodEnd: DateTimeOffset
      CompletenessScore: decimal
      Publish: bool
      Observations: ObservationPairDto list }

type InterventionSeed =
    { ImpactId: string
      InterventionReference: string
      Item: string
      Location: string
      InterventionType: string
      InterventionMagnitude: decimal
      TemporalValidityStart: DateTimeOffset
      TemporalValidityEnd: DateTimeOffset
      BaselineDemand: decimal option
      Publish: bool
      HistoricalPairs: HistoricalPairSeed list }

type DemandSeedDocument =
    { Observations: ReceiveObservationReq list
      Understanding: UnderstandingSeed list
      SensingBaselines: InitializeBaselineReq list option
      SensingSignals: EvaluateDemandSignalReq list option
      ForecastCycles: ForecastCycleSeed list option
      QualityEvaluations: QualityEvaluationSeed list option
      Interventions: InterventionSeed list option }

type SupplySeedDocument =
    { Records: ReceiveSupplyDataReq list
      Understanding: UnderstandingSeed list }

type PromiseSeedDocument =
    { CustomerProfiles: ConfigureCustomerPromiseProfileReq list
      AllocationPools: InitializeAllocationPoolReq list
      OrderBookSnapshots: IngestOrderRequest list }

let private jsonOptions =
    let opt = JsonSerializerOptions(PropertyNameCaseInsensitive = true)
    opt.Converters.Add(JsonFSharpConverter())
    opt

let private loadJson<'T> (dataRoot: string) (filename: string) : 'T option =
    let filePath = Path.Combine(dataRoot, filename)

    try
        if File.Exists filePath then
            let json = File.ReadAllText filePath
            Some(JsonSerializer.Deserialize<'T>(json, jsonOptions))
        else
            eprintfn $"[DemoSeeder] Seed file not found: {filePath}"
            None
    with ex ->
        eprintfn $"[DemoSeeder] Failed to read/parse {filename}: {ex.Message}"
        None

/// Event-driven bounded wait on a QueryService projection (zero Task.Delay).
let private awaitProjection<'Entity, 'Id>
    (queries: QueryService<'Entity, 'Id>)
    (predicate: unit -> Task<bool>)
    (timeout: TimeSpan)
    (ct: CancellationToken)
    : Task<bool> =
    task {
        let tcs = TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously)
        use linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct)
        linkedCts.CancelAfter(timeout)

        use _reg =
            linkedCts.Token.Register(fun () -> tcs.TrySetResult false |> ignore)

        let checkAgent =
            MailboxProcessor<unit>.Start(fun inbox ->
                let rec loop () =
                    async {
                        do! inbox.Receive()

                        if not tcs.Task.IsCompleted then
                            try
                                let! satisfied = predicate() |> Async.AwaitTask

                                if satisfied then
                                    tcs.TrySetResult true |> ignore
                            with ex ->
                                eprintfn $"[DemoSeeder] Projection wait check failed: {ex.Message}"

                        return! loop()
                    }

                loop())

        use _sub = queries.SubscribeApiEvents(fun _ -> checkAgent.Post())
        checkAgent.Post()
        return! tcs.Task
    }

let private seedCoreData
    (demandApi: DemandApi)
    (coreApi: CoreModuleApi)
    (doc: CoreSeedDocument)
    : Task<unit> =
    task {
        printfn "[DemoSeeder] Seeding Core/Demand facts..."

        for req in doc.Demands do
            match! demandApi.Record req with
            | Ok dto -> printfn $"  [OK] Demand recorded: {dto.Id} ({dto.Item}, Qty: {dto.Quantity})"
            | Error err -> printfn $"  [FAIL] Demand record error for {req.DemandId}: {err.Message}"

        for req in doc.Exceptions do
            match! coreApi.ExceptionManagement.Commands.ProcessEvidence req with
            | Ok dto -> printfn $"  [OK] Exception registered: {dto.ExceptionId} ({dto.Classification})"
            | Error err -> printfn $"  [FAIL] Exception error for {req.ConstraintReference}: {err.Message}"

        for req in doc.ItemTransitions do
            match! coreApi.ItemTransitionManagement.Commands.Recognize req with
            | Ok dto -> printfn $"  [OK] Item transition recognized: {dto.TransitionId}"
            | Error err -> printfn $"  [FAIL] Item transition error for {req.SupersededItem}: {err.Message}"

        for pic in doc.EnterprisePictures do
            let composeReq: ComposePictureVersionReq =
                { PlanningScopeId = pic.PlanningScopeId
                  DemandReferences = pic.DemandReferences
                  SupplyReferences = pic.SupplyReferences
                  InventoryReferences = pic.InventoryReferences
                  CompositionTime = pic.CompositionTime }

            match! coreApi.EnterprisePicture.Commands.Compose composeReq with
            | Ok epDto ->
                printfn $"  [OK] Enterprise Picture composed: {epDto.PlanningScopeId} (Versions: {epDto.Versions.Length})"
            | Error err ->
                printfn $"  [FAIL] Enterprise Picture compose error for {pic.PlanningScopeId}: {err.Message}"
    }

let private publishCoreEnterprisePictures
    (epicApi: EnterprisePictureApi)
    (doc: CoreSeedDocument)
    : Task<unit> =
    task {
        for pic in doc.EnterprisePictures do
            if pic.Publish then
                let publishReq: PublishPictureVersionReq =
                    { PlanningScopeId = pic.PlanningScopeId
                      VersionNumber = pic.VersionNumber
                      PublicationTime = pic.PublicationTime }

                match! epicApi.Publish publishReq with
                | Ok pubDto ->
                    printfn $"  [OK] Enterprise Picture published: {pubDto.PlanningScopeId} (v{pic.VersionNumber})"
                | Error err ->
                    printfn $"  [FAIL] Enterprise Picture publish error for {pic.PlanningScopeId}: {err.Message}"
    }

let private seedDemandObservationsAndBaselines
    (demandApi: DemandModuleApi)
    (doc: DemandSeedDocument)
    (ct: CancellationToken)
    : Task<unit> =
    task {
        match doc.SensingBaselines with
        | Some baselines when not(List.isEmpty baselines) ->
            for bReq in baselines do
                match! demandApi.SenseDemand.Commands.InitializeBaseline bReq with
                | Ok dto -> printfn $"  [OK] Baseline initialized: {dto.Item} @ {dto.Location}"
                | Error err -> printfn $"  [FAIL] Baseline init error for {bReq.Item}: {err.Message}"
        | _ -> ()

        for req in doc.Observations do
            match! demandApi.DemandObservation.Commands.Receive req with
            | Ok dto -> printfn $"  [OK] Observation received: {dto.ObservationId}"
            | Error err -> printfn $"  [FAIL] Observation receive error for {req.ObservationId}: {err.Message}"

        let expectedIds = doc.Observations |> List.map(fun r -> r.ObservationId) |> Set.ofList

        let! _ =
            awaitProjection
                demandApi.DemandObservation.Queries
                (fun () ->
                    task {
                        let! currentObs = demandApi.DemandObservation.Queries.GetAll()
                        let states = currentObs |> List.map(fun o -> o.ObservationId, o.LifecycleState) |> Map.ofList

                        return
                            expectedIds
                            |> Set.forall(fun id ->
                                match Map.tryFind id states with
                                | Some st when st <> "Received" -> true
                                | _ -> false)
                    })
                (TimeSpan.FromSeconds 3.0)
                ct

        let! currentObs = demandApi.DemandObservation.Queries.GetAll()
        let obsStates = currentObs |> List.map(fun o -> o.ObservationId, o.LifecycleState) |> Map.ofList

        for req in doc.Observations do
            match Map.tryFind req.ObservationId obsStates with
            | None
            | Some "Received" ->
                let evalReq: EvaluateObservationReq =
                    { ObservationId = req.ObservationId
                      EvaluationTime = req.ObservationTime.AddMinutes(5.0) }

                match! demandApi.DemandObservation.Commands.Evaluate evalReq with
                | Ok dto -> printfn $"  [OK] Observation evaluated: {dto.ObservationId} -> {dto.LifecycleState}"
                | Error err -> printfn $"  [FAIL] Observation evaluate error for {req.ObservationId}: {err.Message}"
            | Some _ -> ()
    }

let private seedDemandDownstream
    (demandApi: DemandModuleApi)
    (doc: DemandSeedDocument)
    (ct: CancellationToken)
    : Task<unit> =
    task {
        match doc.SensingSignals with
        | Some signals when not(List.isEmpty signals) ->
            for sReq in signals do
                match! demandApi.SenseDemand.Commands.EvaluateSignal sReq with
                | Ok dto -> printfn $"  [OK] Signal evaluated: {dto.Item} @ {dto.Location} -> {dto.CurrentState}"
                | Error err -> printfn $"  [FAIL] Signal evaluate error for {sReq.Item}: {err.Message}"
        | _ -> ()

        for und in doc.Understanding do
            let! existingRes = demandApi.DemandUnderstanding.Queries.GetById und.PlanningScopeId

            match existingRes with
            | Ok(Some existing) when existing.State = "Published" ->
                printfn $"  [OK] Demand Understanding already published: {existing.PlanningScopeId} (v{existing.VersionNumber})"
            | _ ->
                let revReq: ReviseDemandUnderstandingReq =
                    { PlanningScopeId = und.PlanningScopeId
                      EvidencePictureVersion = und.EvidencePictureVersion }

                match! demandApi.DemandUnderstanding.Commands.Revise revReq with
                | Ok dto ->
                    printfn $"  [OK] Demand Understanding revised: {dto.PlanningScopeId} (v{dto.VersionNumber}, {dto.State})"

                    if und.Publish && dto.State = "Draft" then
                        let! _ =
                            awaitProjection
                                demandApi.DemandUnderstanding.Queries
                                (fun () ->
                                    task {
                                        match! demandApi.DemandUnderstanding.Queries.GetById und.PlanningScopeId with
                                        | Ok(Some r) -> return r.State <> "Draft"
                                        | _ -> return false
                                    })
                                (TimeSpan.FromMilliseconds 500.0)
                                ct

                        match! demandApi.DemandUnderstanding.Queries.GetById und.PlanningScopeId with
                        | Ok(Some r) when r.State = "Published" -> ()
                        | _ ->
                            let pubReq: PublishDemandUnderstandingReq =
                                { PlanningScopeId = und.PlanningScopeId
                                  IsPeriodicRefresh = und.IsPeriodicRefresh }

                            match! demandApi.DemandUnderstanding.Commands.Publish pubReq with
                            | Ok pubDto -> printfn $"  [OK] Demand Understanding published: {pubDto.PlanningScopeId}"
                            | Error err -> printfn $"  [FAIL] Demand Understanding publish error: {err.Message}"
                | Error err -> printfn $"  [FAIL] Demand Understanding revise error: {err.Message}"

        match doc.Interventions with
        | Some interventions when not(List.isEmpty interventions) ->
            for iv in interventions do
                let req: AssessInterventionImpactReq =
                    { ImpactId = iv.ImpactId
                      InterventionReference = iv.InterventionReference
                      Item = iv.Item
                      Location = iv.Location
                      InterventionType = iv.InterventionType
                      InterventionMagnitude = iv.InterventionMagnitude
                      TemporalValidityStart = iv.TemporalValidityStart
                      TemporalValidityEnd = iv.TemporalValidityEnd
                      HistoricalPairs = iv.HistoricalPairs |> List.map(fun p -> (p.Quantity, p.Price))
                      BaselineDemand = iv.BaselineDemand }

                match! demandApi.ModelDemandInterventions.Commands.AssessImpact req with
                | Error err -> printfn $"  [FAIL] Intervention error for {iv.ImpactId}: {err.Message}"
                | Ok ivDto ->
                    printfn $"  [OK] Intervention assessed: {ivDto.ImpactId}"

                    if iv.Publish then
                        match! demandApi.ModelDemandInterventions.Commands.PublishImpact { ImpactId = iv.ImpactId } with
                        | Ok pubIv -> printfn $"  [OK] Intervention published: {pubIv.ImpactId}"
                        | Error err -> printfn $"  [FAIL] Intervention publish error for {iv.ImpactId}: {err.Message}"
        | _ -> ()

        match doc.ForecastCycles with
        | Some cycles when not(List.isEmpty cycles) ->
            for fc in cycles do
                let initReq: InitiateForecastCycleReq =
                    { PlanningScopeId = fc.PlanningScopeId
                      HorizonStart = fc.HorizonStart
                      HorizonEnd = fc.HorizonEnd
                      InitiationReason = fc.InitiationReason }

                match! demandApi.ForecastDemand.Commands.InitiateCycle initReq with
                | Error err -> printfn $"  [FAIL] Forecast InitiateCycle error: {err.Message}"
                | Ok fpDto ->
                    match fc.ChampionModelId with
                    | Some modelId when not(String.IsNullOrWhiteSpace modelId) ->
                        let! _ =
                            demandApi.ForecastDemand.Commands.SelectChampionModel
                                { PublicationId = fpDto.PublicationId
                                  ChampionModelId = modelId
                                  WapeImprovementPercentage = None
                                  EvaluationPeriodsCount = Some 6 }
                        ()
                    | _ -> ()

                    if fc.ProduceProjection then
                        match! demandApi.ForecastDemand.Commands.ProduceProjection { PublicationId = fpDto.PublicationId } with
                        | Error err -> printfn $"  [FAIL] Forecast ProduceProjection error: {err.Message}"
                        | Ok projDto ->
                            if fc.Publish then
                                match! demandApi.ForecastDemand.Commands.Publish { PublicationId = projDto.PublicationId } with
                                | Ok pubDto -> printfn $"  [OK] Forecast published: {pubDto.PublicationId}"
                                | Error err -> printfn $"  [FAIL] Forecast publish error: {err.Message}"
        | _ -> ()

        match doc.QualityEvaluations with
        | Some evals when not(List.isEmpty evals) ->
            for qe in evals do
                let req: EvaluateForecastQualityReq =
                    { ScopeId = qe.ScopeId
                      EvaluationPeriodStart = qe.EvaluationPeriodStart
                      EvaluationPeriodEnd = qe.EvaluationPeriodEnd
                      ForecastPublicationId = None
                      Observations = qe.Observations
                      CompletenessScore = qe.CompletenessScore }

                match! demandApi.EvaluateDemandQuality.Commands.EvaluateQuality req with
                | Error err -> printfn $"  [FAIL] Quality EvaluateQuality error: {err.Message}"
                | Ok qaDto ->
                    if qe.Publish && not(List.isEmpty qaDto.Versions) then
                        let latestVer = qaDto.Versions |> List.map(fun v -> v.VersionNumber) |> List.max

                        match!
                            demandApi.EvaluateDemandQuality.Commands.PublishAssessment
                                { ScopeId = qe.ScopeId
                                  EvaluationPeriodStart = qe.EvaluationPeriodStart
                                  EvaluationPeriodEnd = qe.EvaluationPeriodEnd
                                  VersionNumber = latestVer }
                        with
                        | Ok pubQa -> printfn $"  [OK] Quality published: {pubQa.AssessmentId} (v{latestVer})"
                        | Error err -> printfn $"  [FAIL] Quality publish error: {err.Message}"
        | _ -> ()
    }

let private seedSupplyData
    (supplyApi: SupplyModuleApi)
    (doc: SupplySeedDocument)
    (ct: CancellationToken)
    : Task<unit> =
    task {
        for req in doc.Records do
            match! supplyApi.SupplyDataRecordApi.Receive req with
            | Ok dto -> printfn $"  [OK] Supply record received: {dto.RecordId}"
            | Error err -> printfn $"  [FAIL] Supply record error for {req.RecordId}: {err.Message}"

        let expectedIds = doc.Records |> List.map(fun r -> r.RecordId) |> Set.ofList

        let! _ =
            awaitProjection
                supplyApi.SupplyDataRecordQueries
                (fun () ->
                    task {
                        let! current = supplyApi.SupplyDataRecordQueries.GetAll()
                        let states = current |> List.map(fun r -> r.RecordId, r.LifecycleState) |> Map.ofList

                        return
                            expectedIds
                            |> Set.forall(fun id ->
                                match Map.tryFind id states with
                                | Some st when st <> "Received" -> true
                                | _ -> false)
                    })
                (TimeSpan.FromSeconds 3.0)
                ct

        for und in doc.Understanding do
            let revReq: ReviseSupplyUnderstandingReq =
                { PlanningScopeId = und.PlanningScopeId
                  EvidencePictureVersion = und.EvidencePictureVersion }

            match! supplyApi.UnderstandSupplyApi.Revise revReq with
            | Ok dto ->
                printfn $"  [OK] Supply Understanding revised: {dto.PlanningScopeId} (v{dto.VersionNumber})"

                if und.Publish then
                    let! _ =
                        awaitProjection
                            supplyApi.SupplyUnderstandingQueries
                            (fun () ->
                                task {
                                    match! supplyApi.SupplyUnderstandingQueries.GetById und.PlanningScopeId with
                                    | Ok(Some s) -> return s.VersionNumber >= dto.VersionNumber && s.State <> "Draft"
                                    | _ -> return false
                                })
                            (TimeSpan.FromMilliseconds 500.0)
                            ct

                    match! supplyApi.SupplyUnderstandingQueries.GetById und.PlanningScopeId with
                    | Ok(Some s) when s.State = "Published" ->
                        printfn $"  [OK] Supply Understanding published: {s.PlanningScopeId} (v{s.VersionNumber})"
                    | _ ->
                        let pubReq: PublishSupplyUnderstandingReq =
                            { PlanningScopeId = und.PlanningScopeId
                              IsPeriodicRefresh = und.IsPeriodicRefresh }

                        match! supplyApi.UnderstandSupplyApi.Publish pubReq with
                        | Ok pubDto -> printfn $"  [OK] Supply Understanding published: {pubDto.PlanningScopeId} (v{pubDto.VersionNumber})"
                        | Error err -> printfn $"  [FAIL] Supply Understanding publish error: {err.Message}"
            | Error err -> printfn $"  [FAIL] Supply Understanding revise error: {err.Message}"
    }

let private seedPromiseData
    (promiseApi: PromiseModuleApi)
    (doc: PromiseSeedDocument)
    : Task<unit> =
    task {
        for req in doc.CustomerProfiles do
            match! promiseApi.CustomerProfiles.Configure req with
            | Ok dto -> printfn $"  [OK] Customer profile configured: {dto.CustomerId}"
            | Error err -> printfn $"  [FAIL] Customer profile error for {req.CustomerId}: {err.Message}"

        for req in doc.AllocationPools do
            match! promiseApi.Allocation.InitializePool req with
            | Ok dto -> printfn $"  [OK] Allocation pool initialized: {dto.PoolId}"
            | Error err -> printfn $"  [FAIL] Allocation pool error for {req.PoolId}: {err.Message}"

        for req in doc.OrderBookSnapshots do
            match! promiseApi.OrderBook.Ingest req with
            | Ok dto ->
                printfn $"  [OK] Order book ingested: {dto.SnapshotId}"

                for line in req.Lines do
                    let valReq: ValidateOrderLineReq =
                        { SnapshotId = req.SnapshotId
                          OrderLineId = line.OrderLineId
                          EvaluationTime = DateTimeOffset.UtcNow }

                    match! promiseApi.OrderBook.Validate valReq with
                    | Ok _ -> printfn $"  [OK] Order line validated: {line.OrderLineId}"
                    | Error err -> printfn $"  [FAIL] Order line validation error for {line.OrderLineId}: {err.Message}"
            | Error err -> printfn $"  [FAIL] Order book ingestion error for {req.SnapshotId}: {err.Message}"
    }

let seed (host: NexusHost) (ct: CancellationToken) : Task<unit> =
    task {
        printfn "========================================================="
        printfn "  Medhavi.Nexus Opt-In Demo Seeding (Seed:Enabled = true)"
        printfn "========================================================="

        let coreDocOpt = loadJson<CoreSeedDocument> host.DataRoot "CoreSeedData.json"
        let demandDocOpt = loadJson<DemandSeedDocument> host.DataRoot "DemandSeedData.json"

        match coreDocOpt with
        | Some coreDoc -> do! seedCoreData host.Demand.Api.DemandManagement.Commands host.Core.Api coreDoc
        | None -> ()

        match demandDocOpt with
        | Some demandDoc -> do! seedDemandObservationsAndBaselines host.Demand.Api demandDoc ct
        | None -> ()

        match coreDocOpt with
        | Some coreDoc -> do! publishCoreEnterprisePictures host.Core.Api.EnterprisePicture.Commands coreDoc
        | None -> ()

        match demandDocOpt with
        | Some demandDoc ->
            let expectedScopes =
                demandDoc.Understanding |> List.map(fun u -> u.PlanningScopeId) |> Set.ofList

            let! _ =
                awaitProjection
                    host.Demand.Api.DemandUnderstanding.Queries
                    (fun () ->
                        task {
                            let! all = host.Demand.Api.DemandUnderstanding.Queries.GetAll()
                            let published = all |> List.filter(fun u -> u.State = "Published") |> List.map(fun u -> u.PlanningScopeId) |> Set.ofList
                            return Set.isSubset expectedScopes published
                        })
                    (TimeSpan.FromSeconds 2.0)
                    ct

            do! seedDemandDownstream host.Demand.Api demandDoc ct
        | None -> ()

        match loadJson<SupplySeedDocument> host.DataRoot "SupplySeedData.json" with
        | Some supplyDoc -> do! seedSupplyData host.Supply.Api supplyDoc ct
        | None -> ()

        match loadJson<PromiseSeedDocument> host.DataRoot "PromiseSeedData.json" with
        | Some promiseDoc -> do! seedPromiseData host.Promise.Api promiseDoc
        | None -> ()

        printfn "[DemoSeeder] Opt-in seeding finished."
        printfn "========================================================="
    }
