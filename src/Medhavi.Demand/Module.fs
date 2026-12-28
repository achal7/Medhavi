module Medhavi.Demand.Module

open System
open System.Threading
open Medhavi.Common
open Medhavi.Contracts
open Medhavi.Contracts.Demand
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Execution
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Observation
open Medhavi.SemanticModel
open Medhavi.Demand
open Medhavi.Demand.BoundaryHelpers

type DemandConfig =
    {
        EntityBusinessAttributesDocumentKey: string
        DefaultPlanningScopeId: string
        DefaultLocationId: string
        DefaultItemId: string
    }

let bootstrap
    (config: DemandConfig)
    (platform: PlatformEnvironment)
    (ct: CancellationToken)
    : TaskResult<HostedModule<DemandModuleApi>, StartupError> =
    taskResult {
        let moduleName = "Demand"

        if ct.IsCancellationRequested then
            return!
                TaskResult.fail(
                    StartupError.InfrastructureFailure(
                        moduleName,
                        ApplicationError.cancelled "Demand bootstrap cancelled."
                    )
                )

        if String.IsNullOrWhiteSpace config.EntityBusinessAttributesDocumentKey then
            return!
                TaskResult.fail(
                    StartupError.InvalidConfiguration(
                        moduleName,
                        "EntityBusinessAttributesDocumentKey cannot be empty."
                    )
                )

        let attrDocKey = config.EntityBusinessAttributesDocumentKey.Trim()

        let! attrRawOpt =
            platform.ReadOnlyDocs.ReadDocument attrDocKey ct
            |> TaskResult.mapError(fun pf -> StartupError.InfrastructureFailure(moduleName, pf))

        let! attrRawJson =
            match attrRawOpt with
            | Some json -> TaskResult.return' json
            | None ->
                TaskResult.fail(
                    StartupError.InvalidReferenceData(
                        moduleName,
                        [
                            $"Required entity business attributes document '{attrDocKey}' was not found."
                        ]
                    )
                )

        let! bizAttrs =
            EntityBusinessAttributes.decodeAndValidate attrDocKey attrRawJson
            |> Result.mapError(fun errs -> StartupError.InvalidReferenceData(moduleName, errs))
            |> TaskResult.ofResult

        let! (_: PlanningScopeId) =
            PlanningScopeId.create config.DefaultPlanningScopeId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultPlanningScopeId: {e}"))
            |> TaskResult.ofResult

        let! (_: LocationId) =
            LocationId.create config.DefaultLocationId
            |> Result.mapError(fun e ->
                StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultLocationId: {e}"))
            |> TaskResult.ofResult

        let! (_: ItemId) =
            ItemId.create config.DefaultItemId
            |> Result.mapError(fun e -> StartupError.InvalidConfiguration(moduleName, $"Invalid DefaultItemId: {e}"))
            |> TaskResult.ofResult

        let runtime = ModuleRuntime.createModuleRuntime moduleName platform

        let bootstrapBody () : TaskResult<HostedModule<DemandModuleApi>, StartupError> =
            taskResult {
                let knowledge = platform.Knowledge |> KnowledgeRepresentation.withContext moduleName
                let traceCodec = Medhavi.Foundation.Codec.json<DecisionTrace>
                let masterDataReplica = ExternalReadModels.createMasterDataRefReplica runtime
                let pictureReplica = ExternalReadModels.createEnterprisePictureReplica runtime

                let mapAppStartup (_cap: string) (err: ApplicationError) =
                    StartupError.InfrastructureFailure(moduleName, err)

                let wireAggregate (capName: string) (toArsEventId: _ -> string) =
                    let codec = Medhavi.Foundation.Codec.json<'Evt>

                    let deps =
                        ModuleRuntime.createTransportDeps
                            runtime
                            capName
                            toArsEventId
                            (codec.Encode >> Result.mapError string)
                            traceCodec

                    let proj = ModuleRuntime.createProjectionFactory runtime codec
                    (deps, proj)

                // Demand owns its policy store via opaque PolicyStorageOps.
                let! (policyStore: DemandPolicyStore.DemandPolicyStoreInstance) =
                    DemandPolicyStore.create platform.PolicyStorage platform.Clock ct

                runtime.RegisterStop policyStore.Stop
                let readers = policyStore.Readers

                // Hoist repos read by LocalFactProviders above port construction.
                let obsRepo =
                    ModuleRuntime.createRepo<
                        UnderstandDemand.DemandObservation.Model.DemandObservation,
                        DemandObservationId,
                        UnderstandDemand.DemandObservation.Model.ObservationEvent
                     >
                        runtime

                let dmRepo =
                    ModuleRuntime.createRepo<Medhavi.SemanticModel.Demand, DemandId, DemandManagement.Model.DemandEvent>
                        runtime

                let ivRepo =
                    ModuleRuntime.createRepo<
                        ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpact,
                        DemandInterventionImpactId,
                        ModelDemandInterventions.DemandInterventionImpact.Model.DemandInterventionImpactEvent
                     >
                        runtime

                let fcRepo =
                    ModuleRuntime.createRepo<
                        ForecastDemand.ForecastPublication.Model.ForecastPublication,
                        ForecastPublicationId,
                        ForecastDemand.ForecastPublication.Model.ForecastPublicationEvent
                     >
                        runtime

                let eqRepo =
                    ModuleRuntime.createRepo<
                        EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityAssessment,
                        ForecastQualityAssessmentId,
                        EvaluateDemandQuality.ForecastQualityAssessment.Model.ForecastQualityEvent
                     >
                        runtime

                let segRepo =
                    ModuleRuntime.createRepo<
                        SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationAssignment,
                        PlanningClassificationAssignmentId,
                        SegmentDemand.PlanningClassificationAssignment.Model.PlanningClassificationEvent
                     >
                        runtime

                let priRepo =
                    ModuleRuntime.createRepo<
                        PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityAssignment,
                        PlanningPriorityAssignmentId,
                        PrioritizeDemand.PlanningPriorityAssignment.Model.PlanningPriorityEvent
                     >
                        runtime

                let ports =
                    LocalFactProviders.createDemandPorts
                        {
                            MasterDataReplica = masterDataReplica
                            PictureReplica = pictureReplica
                            BusinessAttributes = bizAttrs
                            ObservationRepo = obsRepo
                            DemandRepo = dmRepo
                            InterventionRepo = ivRepo
                            ForecastRepo = fcRepo
                            QualityRepo = eqRepo
                            ClassificationRepo = segRepo
                            PriorityRepo = priRepo
                        }

                // 1. Understand Demand (CA-D-001)
                let obsDeps, obsProj =
                    wireAggregate "DemandObservation" UnderstandDemand.DemandObservation.ACL.toArsEventId

                let undRepo =
                    ModuleRuntime.createRepo<
                        UnderstandDemand.DemandUnderstanding.Model.DemandUnderstanding,
                        PlanningScopeId,
                        UnderstandDemand.DemandUnderstanding.Model.DemandUnderstandingEvent
                     >
                        runtime

                let undDeps, undProj =
                    wireAggregate "DemandUnderstanding" UnderstandDemand.DemandUnderstanding.ACL.toArsEventId

                let! (understandCtx: UnderstandDemand.Context) =
                    UnderstandDemand.Context.create
                        obsRepo
                        obsDeps
                        obsProj
                        readers.DataAcceptance
                        undRepo
                        undDeps
                        undProj
                        readers.Materiality
                        readers.Cadence
                        knowledge
                        ports
                        config.DefaultPlanningScopeId
                        ct
                    |> TaskResult.mapError(mapAppStartup "UnderstandDemand")

                runtime.RegisterStop(fun _ -> task { understandCtx.Dispose() })

                // 2. Demand Management (CA-D-012)
                let dmDeps, dmProj = wireAggregate "DemandManagement" DemandManagement.ACL.toArsEventId

                let! (dmCtx: DemandManagement.Context) =
                    DemandManagement.Context.create
                        dmRepo
                        dmDeps
                        knowledge
                        dmProj
                        ports
                        DemandManagement.Policies.DemandManagementPolicy.defaultPolicy
                        ct
                    |> TaskResult.mapError(mapAppStartup "DemandManagement")

                runtime.RegisterStop(fun _ -> task { dmCtx.Dispose() })

                // 3. Model Demand Interventions (CA-D-011)
                let ivDeps, ivProj =
                    wireAggregate
                        "ModelDemandInterventions"
                        ModelDemandInterventions.DemandInterventionImpact.ACL.toArsEventId

                let! (interventionCtx: ModelDemandInterventions.Context) =
                    ModelDemandInterventions.Context.create
                        ivRepo
                        ivDeps
                        knowledge
                        ivProj
                        readers.InterventionModelingGovernance
                        ports
                        config.DefaultItemId
                        config.DefaultLocationId
                        ct
                    |> TaskResult.mapError(mapAppStartup "ModelDemandInterventions")

                runtime.RegisterStop(fun _ -> task { interventionCtx.Dispose() })

                // 4. Forecast Demand (CA-D-002)
                let fcDeps, fcProj = wireAggregate "ForecastDemand" ForecastDemand.ForecastPublication.ACL.toArsEventId

                let! (forecastCtx: ForecastDemand.Context) =
                    ForecastDemand.Context.create
                        fcRepo
                        fcDeps
                        knowledge
                        fcProj
                        readers.ForecastModelGovernance
                        readers.UnforecastableSeries
                        readers.ForecastPublicationGovernance
                        readers.ForecastOverrideAuthorization
                        readers.ForecastModelParameters
                        dmCtx.Queries
                        ports
                        config.DefaultPlanningScopeId
                        ct
                    |> TaskResult.mapError(mapAppStartup "ForecastDemand")

                runtime.RegisterStop(fun _ -> task { forecastCtx.Dispose() })

                // 5. Evaluate Demand Quality (CA-D-007)
                let eqDeps, eqProj =
                    wireAggregate
                        "EvaluateDemandQuality"
                        EvaluateDemandQuality.ForecastQualityAssessment.ACL.toArsEventId

                let! (evaluateCtx: EvaluateDemandQuality.Context) =
                    EvaluateDemandQuality.Context.create
                        eqRepo
                        eqDeps
                        knowledge
                        eqProj
                        readers.ForecastMeasurement
                        dmCtx.Queries
                        ports
                        forecastCtx.Queries.GetById
                        ct
                    |> TaskResult.mapError(mapAppStartup "EvaluateDemandQuality")

                runtime.RegisterStop(fun _ -> task { evaluateCtx.Dispose() })

                // 6. Sense Demand (CA-D-003)
                let senseRepo =
                    ModuleRuntime.createRepo<
                        SenseDemand.DemandBehaviorAssessment.Model.DemandBehaviorAssessment,
                        DemandBehaviorAssessmentId,
                        SenseDemand.DemandBehaviorAssessment.Model.DemandBehaviorEvent
                     >
                        runtime

                let senseDeps, senseProj =
                    wireAggregate "SenseDemand" SenseDemand.DemandBehaviorAssessment.ACL.toArsEventId

                let! (senseCtx: SenseDemand.Context) =
                    SenseDemand.Context.create
                        senseRepo
                        senseDeps
                        knowledge
                        senseProj
                        readers.DemandSensing
                        readers.ForecastRefreshTrigger
                        ports
                        ct
                    |> TaskResult.mapError(mapAppStartup "SenseDemand")

                runtime.RegisterStop(fun _ -> task { senseCtx.Dispose() })

                // 7. Segment Demand (CA-D-004)
                let segDeps, segProj =
                    wireAggregate "SegmentDemand" SegmentDemand.PlanningClassificationAssignment.ACL.toArsEventId

                let! (segmentCtx: SegmentDemand.Context) =
                    SegmentDemand.Context.create
                        segRepo
                        segDeps
                        knowledge
                        segProj
                        readers.Segmentation
                        readers.SegmentationOverride
                        dmCtx.Queries
                        ports
                        ct
                    |> TaskResult.mapError(mapAppStartup "SegmentDemand")

                runtime.RegisterStop(fun _ -> task { segmentCtx.Dispose() })

                // 8. Classify Demand (CA-D-005)
                let clsRepo =
                    ModuleRuntime.createRepo<
                        ClassifyDemand.DemandBehaviorAssignment.Model.DemandBehaviorAssignment,
                        DemandBehaviorAssignmentId,
                        ClassifyDemand.DemandBehaviorAssignment.Model.DemandBehaviorEvent
                     >
                        runtime

                let clsDeps, clsProj =
                    wireAggregate "ClassifyDemand" ClassifyDemand.DemandBehaviorAssignment.ACL.toArsEventId

                let! (classifyCtx: ClassifyDemand.Context) =
                    ClassifyDemand.Context.create
                        clsRepo
                        clsDeps
                        knowledge
                        clsProj
                        readers.Classification
                        readers.ClassificationOverride
                        dmCtx.Queries
                        ports
                        config.DefaultLocationId
                        ct
                    |> TaskResult.mapError(mapAppStartup "ClassifyDemand")

                runtime.RegisterStop(fun _ -> task { classifyCtx.Dispose() })

                // 9. Prioritize Demand (CA-D-006)
                let priDeps, priProj =
                    wireAggregate "PrioritizeDemand" PrioritizeDemand.PlanningPriorityAssignment.ACL.toArsEventId

                let! (prioritizeCtx: PrioritizeDemand.Context) =
                    PrioritizeDemand.Context.create
                        priRepo
                        priDeps
                        knowledge
                        priProj
                        readers.Prioritization
                        readers.PrioritizationOverride
                        ports
                        ct
                    |> TaskResult.mapError(mapAppStartup "PrioritizeDemand")

                runtime.RegisterStop(fun _ -> task { prioritizeCtx.Dispose() })

                // 10. Detect Demand Exceptions (CA-D-008)
                let detRepo =
                    ModuleRuntime.createRepo<
                        DetectDemandExceptions.DemandExceptionEvidence.Model.DemandExceptionEvidenceAggregate,
                        DemandExceptionEvidenceId,
                        DetectDemandExceptions.DemandExceptionEvidence.Model.DemandExceptionEvent
                     >
                        runtime

                let detDeps, detProj =
                    wireAggregate
                        "DetectDemandExceptions"
                        DetectDemandExceptions.DemandExceptionEvidence.ACL.toArsEventId

                let! (detectCtx: DetectDemandExceptions.Context) =
                    DetectDemandExceptions.Context.create
                        detRepo
                        detDeps
                        knowledge
                        detProj
                        readers.DemandExceptionEvidence
                        evaluateCtx.Queries.GetAll
                        config.DefaultPlanningScopeId
                        ct
                    |> TaskResult.mapError(mapAppStartup "DetectDemandExceptions")

                runtime.RegisterStop(fun _ -> task { detectCtx.Dispose() })

                // 11. Explain Demand (CA-D-009) — incremental watermark trace index
                let expRepo =
                    ModuleRuntime.createRepo<
                        ExplainDemand.DemandExplanation.Model.DemandExplanation,
                        DemandExplanationId,
                        ExplainDemand.DemandExplanation.Model.DemandExplanationEvent
                     >
                        runtime

                let expDeps, expProj = wireAggregate "ExplainDemand" ExplainDemand.DemandExplanation.ACL.toArsEventId

                let explainPorts, stopExplainIndex =
                    LocalFactProviders.createExplainDemandPorts platform.EventTransport traceCodec

                runtime.RegisterStop(fun _ -> task { stopExplainIndex() })

                let! (explainCtx: ExplainDemand.Context) =
                    ExplainDemand.Context.create
                        expRepo
                        expDeps
                        knowledge
                        expProj
                        readers.ExplanationGovernance
                        explainPorts
                        ct
                    |> TaskResult.mapError(mapAppStartup "ExplainDemand")

                runtime.RegisterStop(fun _ -> task { explainCtx.Dispose() })

                // 12. Learn From Demand (CA-D-010)
                let lrnRepo =
                    ModuleRuntime.createRepo<
                        LearnFromDemand.DemandLearning.Model.DemandLearning,
                        DemandLearningId,
                        LearnFromDemand.DemandLearning.Model.DemandLearningEvent
                     >
                        runtime

                let lrnDeps, lrnProj = wireAggregate "LearnFromDemand" LearnFromDemand.DemandLearning.ACL.toArsEventId

                let! (learnCtx: LearnFromDemand.Context) =
                    LearnFromDemand.Context.create
                        lrnRepo
                        lrnDeps
                        knowledge
                        lrnProj
                        readers.LearningAnalysis
                        ports
                        evaluateCtx.Queries.GetAll
                        detectCtx.Queries.GetAll
                        segmentCtx.Queries.GetAll
                        forecastCtx.Queries.GetAll
                        ct
                    |> TaskResult.mapError(mapAppStartup "LearnFromDemand")

                runtime.RegisterStop(fun _ -> task { learnCtx.Dispose() })

                let api: DemandModuleApi =
                    {
                        DemandManagement =
                            {
                                Commands = dmCtx.Commands
                                Queries = adaptQuery DemandId.create dmCtx.Queries.BaseQueries
                            }
                        DemandObservation =
                            {
                                Commands = understandCtx.Commands.Observations
                                Queries = adaptQuery DemandObservationId.create understandCtx.ObservationQueries
                            }
                        DemandUnderstanding =
                            {
                                Commands = understandCtx.Commands.Understanding
                                Queries = adaptQuery PlanningScopeId.create understandCtx.UnderstandingQueries
                            }
                        ForecastDemand =
                            {
                                Commands = forecastCtx.Commands
                                Queries = adaptQuery ForecastPublicationId.create forecastCtx.Queries
                            }
                        SenseDemand =
                            {
                                Commands = senseCtx.Commands
                                Queries = adaptQuery DemandBehaviorAssessmentId.create senseCtx.Queries
                            }
                        DetectDemandExceptions =
                            {
                                Commands = detectCtx.Commands
                                Queries = adaptQuery DemandExceptionEvidenceId.create detectCtx.Queries
                            }
                        SegmentDemand =
                            {
                                Commands = segmentCtx.Commands
                                Queries = adaptQuery PlanningClassificationAssignmentId.create segmentCtx.Queries
                            }
                        ClassifyDemand =
                            {
                                Commands = classifyCtx.Commands
                                Queries = adaptQuery DemandBehaviorAssignmentId.create classifyCtx.Queries
                            }
                        PrioritizeDemand =
                            {
                                Commands = prioritizeCtx.Commands
                                Queries = adaptQuery PlanningPriorityAssignmentId.create prioritizeCtx.Queries
                            }
                        EvaluateDemandQuality =
                            {
                                Commands = evaluateCtx.Commands
                                Queries = adaptQuery ForecastQualityAssessmentId.create evaluateCtx.Queries
                            }
                        ExplainDemand =
                            {
                                Commands = explainCtx.Commands
                                Queries = adaptQuery DemandExplanationId.create explainCtx.Queries
                            }
                        LearnFromDemand =
                            {
                                Commands = learnCtx.Commands
                                Queries = adaptQuery DemandLearningId.create learnCtx.Queries
                            }
                        ModelDemandInterventions =
                            {
                                Commands = interventionCtx.Commands
                                Queries = adaptQuery DemandInterventionImpactId.create interventionCtx.Queries
                            }
                        Policies = policyStore.Api
                    }

                return
                    {
                        Name = "Demand"
                        Api = api
                        Start = runtime.Start
                        Health = runtime.Health
                        Stop = runtime.Stop
                    }
            }

        return!
            task {
                try
                    match! bootstrapBody() with
                    | Ok hosted -> return Ok hosted
                    | Error err ->
                        do! runtime.Stop ct
                        return Error err
                with ex ->
                    do! runtime.Stop ct

                    return
                        Error(
                            StartupError.InfrastructureFailure(
                                moduleName,
                                ApplicationError.Infrastructure(
                                    InfrastructureError.Database $"Demand bootstrap failed unexpectedly: {ex.Message}"
                                )
                            )
                        )
            }
    }
