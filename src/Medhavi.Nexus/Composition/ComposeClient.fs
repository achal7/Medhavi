/// Pure pass-through wiring from NexusHost's flat Medhavi.Contracts ModuleApis into Medhavi.Client.DomainServices.
module Medhavi.Nexus.Composition.ComposeClient

open Microsoft.Extensions.DependencyInjection
open Medhavi.Common
open Medhavi.Contracts.Client
open Medhavi.Contracts.Traceability
open Medhavi.Client
open Medhavi.Nexus.Composition.ComposeHost

let addApplicationServices
    (configuration: ClientConfiguration)
    (host: NexusHost)
    (traceability: TraceabilityQueryService)
    (services: IServiceCollection)
    : IServiceCollection =
    let coreApi = host.Core.Api
    let demandApi = host.Demand.Api
    let supplyApi = host.Supply.Api
    let promiseApi = host.Promise.Api

    services.AddSingleton<Clock>(system) |> ignore
    services.AddSingleton<ClientConfiguration>(configuration) |> ignore

    let coreServices: CoreDomainServices =
        {
            DemandManagement =
                {
                    Commands = demandApi.DemandManagement.Commands
                    Queries = demandApi.DemandManagement.Queries
                }
            ExceptionManagement =
                {
                    Commands = coreApi.ExceptionManagement.Commands
                    Queries = coreApi.ExceptionManagement.Queries
                }
            ItemTransitionManagement =
                {
                    Commands = coreApi.ItemTransitionManagement.Commands
                    Queries = coreApi.ItemTransitionManagement.Queries
                }
            EnterprisePicture =
                {
                    Commands = coreApi.EnterprisePicture.Commands
                    Queries = coreApi.EnterprisePicture.Queries
                }
            Traceability = { Queries = traceability }
            MasterData = None
        }

    let demandServices: DemandDomainServices =
        {
            UnderstandDemand =
                {
                    Observation =
                        {
                            Commands = demandApi.DemandObservation.Commands
                            Queries = demandApi.DemandObservation.Queries
                        }
                    Understanding =
                        {
                            Commands = demandApi.DemandUnderstanding.Commands
                            Queries = demandApi.DemandUnderstanding.Queries
                        }
                }
            ForecastDemand =
                {
                    Commands = demandApi.ForecastDemand.Commands
                    Queries = demandApi.ForecastDemand.Queries
                }
            SenseDemand =
                {
                    Commands = demandApi.SenseDemand.Commands
                    Queries = demandApi.SenseDemand.Queries
                }
            DetectDemandExceptions =
                {
                    Commands = demandApi.DetectDemandExceptions.Commands
                    Queries = demandApi.DetectDemandExceptions.Queries
                }
            SegmentDemand =
                {
                    Commands = demandApi.SegmentDemand.Commands
                    Queries = demandApi.SegmentDemand.Queries
                }
            ClassifyDemand =
                {
                    Commands = demandApi.ClassifyDemand.Commands
                    Queries = demandApi.ClassifyDemand.Queries
                }
            PrioritizeDemand =
                {
                    Commands = demandApi.PrioritizeDemand.Commands
                    Queries = demandApi.PrioritizeDemand.Queries
                }
            EvaluateDemandQuality =
                {
                    Commands = demandApi.EvaluateDemandQuality.Commands
                    Queries = demandApi.EvaluateDemandQuality.Queries
                }
            ExplainDemand =
                {
                    Commands = demandApi.ExplainDemand.Commands
                    Queries = demandApi.ExplainDemand.Queries
                }
            LearnFromDemand =
                {
                    Commands = demandApi.LearnFromDemand.Commands
                    Queries = demandApi.LearnFromDemand.Queries
                }
            ModelDemandInterventions =
                {
                    Commands = demandApi.ModelDemandInterventions.Commands
                    Queries = demandApi.ModelDemandInterventions.Queries
                }
            Policies = demandApi.Policies
        }

    let supplyServices: SupplyDomainServices =
        {
            UnderstandSupply =
                {
                    SupplyUnderstandingApi = supplyApi.UnderstandSupplyApi
                    SupplyDataRecordApi = supplyApi.SupplyDataRecordApi
                    SupplyUnderstandingQueries = supplyApi.SupplyUnderstandingQueries
                    SupplyDataRecordQueries = supplyApi.SupplyDataRecordQueries
                }
            PlanSupply =
                {
                    SupplyPlanApi = supplyApi.SupplyPlanApi
                    SupplyPlanQueries = supplyApi.SupplyPlanQueries
                }
            ManageInventory =
                {
                    ManageInventoryApis = supplyApi.ManageInventoryApis
                    InventoryPositionQueries = supplyApi.InventoryPositionQueries
                    InventoryPolicyQueries = supplyApi.InventoryPolicyQueries
                    InventoryHealthQueries = supplyApi.InventoryHealthQueries
                }
            ManageCapacity =
                {
                    ManageCapacityApis = supplyApi.ManageCapacityApis
                    CapacityPositionQueries = supplyApi.CapacityPositionQueries
                    CapacityHealthQueries = supplyApi.CapacityHealthQueries
                }
            CollaborateWithSuppliers =
                {
                    CollaborateWithSuppliersApis = supplyApi.CollaborateWithSuppliersApis
                    SupplierCommitmentQueries = supplyApi.SupplierCommitmentQueries
                    SupplierAssessmentQueries = supplyApi.SupplierAssessmentQueries
                    SupplierHealthQueries = supplyApi.SupplierHealthQueries
                }
            ProcureMaterials =
                {
                    ProcureMaterialsApis = supplyApi.ProcureMaterialsApis
                    ProcurementRecommendationQueries = supplyApi.ProcurementRecommendationQueries
                    ProcurementPlanQueries = supplyApi.ProcurementPlanQueries
                }
            ScheduleProduction =
                {
                    ScheduleProductionApis = supplyApi.ScheduleProductionApis
                    ProductionScheduleQueries = supplyApi.ProductionScheduleQueries
                    PublishedScheduleQueries = supplyApi.PublishedScheduleQueries
                }
            ManageDistribution =
                {
                    ManageDistributionApis = supplyApi.ManageDistributionApis
                    DistributionRecommendationQueries = supplyApi.DistributionRecommendationQueries
                    DistributionPlanQueries = supplyApi.DistributionPlanQueries
                }
            SenseSupplyChanges =
                {
                    SupplyChangeApi = supplyApi.SupplyChangeApi
                    SupplyChangeQueries = supplyApi.SupplyChangeQueries
                }
            EvaluateSupplyQuality =
                {
                    SupplyQualityApi = supplyApi.SupplyQualityApi
                    SupplyQualityQueries = supplyApi.SupplyQualityQueries
                }
            DetectSupplyExceptions =
                {
                    SupplyExceptionApi = supplyApi.SupplyExceptionApi
                    SupplyExceptionQueries = supplyApi.SupplyExceptionQueries
                }
            ExplainSupplyDecisions =
                {
                    SupplyExplanationApi = supplyApi.SupplyExplanationApi
                    SupplyExplanationQueries = supplyApi.SupplyExplanationQueries
                }
            LearnFromSupply =
                {
                    SupplyLearningApi = supplyApi.SupplyLearningApi
                    SupplyLearningQueries = supplyApi.SupplyLearningQueries
                }
        }

    let promiseServices: PromiseDomainServices =
        {
            UnderstandOrders =
                {
                    OrderBook = promiseApi.OrderBook
                    CustomerProfiles = promiseApi.CustomerProfiles
                    OrderBookQueries = promiseApi.OrderBookQueries
                    CustomerProfileQueries = promiseApi.CustomerProfileQueries
                }
            AllocateSupply =
                {
                    Allocation = promiseApi.Allocation
                    AllocationQueries = promiseApi.AllocationQueries
                }
            ReserveInventory =
                {
                    Reservation = promiseApi.Reservation
                    ReservationQueries = promiseApi.ReservationQueries
                }
            EvaluatePromise = { Evaluation = promiseApi.Evaluation }
            EstablishCommitments =
                {
                    Commitments = promiseApi.Commitments
                    CommitmentQueries = promiseApi.CommitmentQueries
                    Explanation = promiseApi.Explanation
                    ExplanationQueries = promiseApi.ExplanationQueries
                }
            AssessPromiseRisk =
                {
                    Risk = promiseApi.Risk
                    RiskQueries = promiseApi.RiskQueries
                }
            ManageBackorders =
                {
                    Backorder = promiseApi.Backorder
                    BackorderQueries = promiseApi.BackorderQueries
                }
            ResolveExceptions =
                {
                    ExceptionApi = promiseApi.ExceptionApi
                    ExceptionQueries = promiseApi.ExceptionQueries
                }
            MeasurePerformance =
                {
                    Quality = promiseApi.Quality
                    QualityQueries = promiseApi.QualityQueries
                }
            LearnFromPromises =
                {
                    Learning = promiseApi.Learning
                    LearningQueries = promiseApi.LearningQueries
                }
        }

    let domainServices: DomainServices =
        {
            Core = coreServices
            Demand = demandServices
            Supply = supplyServices
            Promise = promiseServices
        }

    services.AddSingleton<CoreDomainServices>(coreServices) |> ignore
    services.AddSingleton<DemandDomainServices>(demandServices) |> ignore
    services.AddSingleton<SupplyDomainServices>(supplyServices) |> ignore
    services.AddSingleton<PromiseDomainServices>(promiseServices) |> ignore
    services.AddSingleton<DomainServices>(domainServices) |> ignore

    services
