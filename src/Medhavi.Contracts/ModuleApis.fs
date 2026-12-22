/// Flat, domain-free public module API records exposed by each BC's Module.bootstrap.
/// Medhavi.Nexus depends ONLY on these Contracts records (plus Foundation.Contracts PlatformDeps/HostedModule)
/// and never touches internal BC Models, Policies, Ports, or Contexts.
namespace Medhavi.Contracts

open Medhavi.Contracts.Core
open Medhavi.Contracts.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Contracts.Supply
open Medhavi.Contracts.Promise

type ApiPair<'Commands, 'Queries> =
    {
        Commands: 'Commands
        Queries: 'Queries
    }

type CoreModuleApi =
    {
        ExceptionManagement: ApiPair<ExceptionApi, ExceptionQueries>
        ItemTransitionManagement: ApiPair<ItemTransitionApi, ItemTransitionQueries>
        EnterprisePicture: ApiPair<EnterprisePictureApi, EnterprisePictureQueries>
    }

/// Read-only flat reference catalog summary exposed by Medhavi.MasterData.Module.bootstrap.
type MasterDataItemRefDto =
    {
        ItemId: string
        StandardCogs: decimal
        ListPrice: decimal
        ShelfLifeDays: int
    }

type MasterDataBomEdgeDto =
    {
        ParentItem: string
        ComponentItem: string
        UsageQuantity: decimal
        ScrapFactor: decimal
    }

type MasterDataLaneRefDto =
    {
        LaneId: string
        Origin: string
        Destination: string
        TransitLeadTimeDays: int
        TransitTimeHours: decimal
    }

type MasterDataCatalogSummaryDto =
    {
        CatalogVersion: int
        ContentFingerprint: string
        ItemCount: int
        BomEdgeCount: int
        LocationCount: int
        ResourceCount: int
        SupplierCount: int
        LaneCount: int
        DataSourceCount: int
        PublishedAt: System.DateTimeOffset
    }

type MasterDataModuleApi =
    {
        GetSummary: unit -> System.Threading.Tasks.Task<MasterDataCatalogSummaryDto>
        GetItems: unit -> System.Threading.Tasks.Task<MasterDataItemRefDto list>
        GetBomEdges: unit -> System.Threading.Tasks.Task<MasterDataBomEdgeDto list>
        GetLanes: unit -> System.Threading.Tasks.Task<MasterDataLaneRefDto list>
        GetSourceReliability: string -> System.Threading.Tasks.Task<Result<decimal, ApiError>>
    }

type DemandModuleApi =
    {
        DemandManagement: ApiPair<DemandApi, DemandQueries>
        DemandObservation: ApiPair<DemandObservationApi, DemandObservationQueries>
        DemandUnderstanding: ApiPair<DemandUnderstandingApi, DemandUnderstandingQueries>
        ForecastDemand: ApiPair<ForecastPublicationApi, ForecastPublicationQueries>
        SenseDemand: ApiPair<DemandBehaviorAssessmentApi, DemandBehaviorAssessmentQueries>
        DetectDemandExceptions: ApiPair<DemandExceptionApi, DemandExceptionQueries>
        SegmentDemand: ApiPair<PlanningClassificationApi, PlanningClassificationQueries>
        ClassifyDemand: ApiPair<DemandBehaviorClassificationApi, DemandBehaviorClassificationQueries>
        PrioritizeDemand: ApiPair<PlanningPriorityApi, PlanningPriorityQueries>
        EvaluateDemandQuality: ApiPair<ForecastQualityApi, ForecastQualityQueries>
        ExplainDemand: ApiPair<DemandExplanationApi, DemandExplanationQueries>
        LearnFromDemand: ApiPair<DemandLearningApi, DemandLearningQueries>
        ModelDemandInterventions: ApiPair<DemandInterventionApi, DemandInterventionQueries>
        Policies: DemandPolicyApi
    }

type SupplyModuleApi =
    {
        UnderstandSupplyApi: SupplyUnderstandingApi
        SupplyDataRecordApi: SupplyDataRecordApi
        SupplyUnderstandingQueries: SupplyUnderstandingQueries
        SupplyDataRecordQueries: SupplyDataRecordQueries
        SupplyPlanApi: SupplyPlanApi
        SupplyPlanQueries: SupplyPlanQueries
        ManageInventoryApis: ManageInventoryApis
        InventoryPositionQueries: InventoryPositionQueries
        InventoryPolicyQueries: InventoryPolicyQueries
        InventoryHealthQueries: InventoryHealthQueries
        ManageCapacityApis: ManageCapacityApis
        CapacityPositionQueries: CapacityPositionQueries
        CapacityHealthQueries: CapacityHealthQueries
        CollaborateWithSuppliersApis: CollaborateWithSuppliersApis
        SupplierCommitmentQueries: SupplierCommitmentQueries
        SupplierAssessmentQueries: SupplierCommitmentAssessmentQueries
        SupplierHealthQueries: SupplierCollaborationHealthQueries
        ProcureMaterialsApis: ProcureMaterialsApis
        ProcurementRecommendationQueries: ProcurementRecommendationQueries
        ProcurementPlanQueries: ProcurementPlanQueries
        ScheduleProductionApis: ScheduleProductionApis
        ProductionScheduleQueries: ProductionScheduleQueries
        PublishedScheduleQueries: PublishedProductionScheduleQueries
        ManageDistributionApis: ManageDistributionApis
        DistributionRecommendationQueries: DistributionRecommendationQueries
        DistributionPlanQueries: DistributionPlanQueries
        SupplyChangeApi: SupplyChangeApi
        SupplyChangeQueries: SupplyChangeQueries
        SupplyQualityApi: SupplyQualityApi
        SupplyQualityQueries: SupplyQualityQueries
        SupplyExceptionApi: SupplyExceptionApi
        SupplyExceptionQueries: SupplyExceptionQueries
        SupplyExplanationApi: SupplyExplanationApi
        SupplyExplanationQueries: SupplyExplanationQueries
        SupplyLearningApi: SupplyLearningApi
        SupplyLearningQueries: SupplyLearningQueries
    }

type PromiseModuleApi =
    {
        OrderBook: OrderBookApi
        CustomerProfiles: CustomerPromiseProfileApi
        OrderBookQueries: OrderBookQueries
        CustomerProfileQueries: CustomerPromiseProfileQueries
        Allocation: AllocationApi
        AllocationQueries: AllocationQueries
        Reservation: ReservationApi
        ReservationQueries: ReservationQueries
        Evaluation: PromiseEvaluationApi
        Commitments: CommitmentApi
        CommitmentQueries: CommitmentQueries
        Explanation: PromiseExplanationApi
        ExplanationQueries: PromiseExplanationQueries
        Risk: PromiseRiskApi
        RiskQueries: PromiseRiskQueries
        Backorder: BackorderApi
        BackorderQueries: BackorderQueries
        ExceptionApi: PromiseExceptionApi
        ExceptionQueries: PromiseExceptionQueries
        Quality: PromiseQualityApi
        QualityQueries: PromiseQualityQueries
        Learning: PromiseLearningApi
        LearningQueries: PromiseLearningQueries
    }
