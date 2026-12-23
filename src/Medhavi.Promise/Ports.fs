namespace Medhavi.Promise

open System
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type ItemExistsPort = ItemId -> TaskResult<bool, ApplicationError>
type LocationExistsPort = LocationId -> TaskResult<bool, ApplicationError>
type CustomerExistsPort = CustomerId -> TaskResult<bool, ApplicationError>
type PlanningScopeExistsPort = PlanningScopeId -> TaskResult<bool, ApplicationError>
type PhysicalResourceExistsPort = PhysicalResourceId -> TaskResult<bool, ApplicationError>
type SourceReliabilityPort = string -> TaskResult<decimal, ApplicationError>

/// Customer commercial profile fact queried from Core/Customer domain
type CustomerProfileFact =
    {
        CustomerId: CustomerId
        CustomerTier: string
        CreditLimit: decimal
        CreditHoldActive: bool
        DefaultSlaDays: int
        AllowSplitShipments: bool
        MaxSplitShipmentPackages: int
        AllowProductSubstitution: bool
        SubstitutionMarginFloorPct: decimal
        DailyPenaltyRatePct: decimal
        MaxPenaltyCapPct: decimal
    }

/// Network inventory availability fact across distribution centers
type NetworkInventoryFact =
    {
        Location: LocationId
        Item: ItemId
        AvailableQuantity: Quantity
        BatchOrLotNumber: string option
    }

/// Scheduled inbound replenishment purchase order or transfer
type InboundReplenishmentFact =
    {
        SupplyId: string
        Item: ItemId
        DestinationLocation: LocationId
        ReplenishmentQuantity: Quantity
        ExpectedArrivalDate: Timestamp
    }

/// Work-center capacity slot fact for manufacturing CTP evaluation
type CapacitySlotFact =
    {
        Resource: PhysicalResourceId
        ShiftDate: Timestamp
        TotalPlannedCapacityHours: decimal
        AlreadyReservedHours: decimal
        AvailableCapacityHours: decimal
    }

/// Bill of Materials component fact for CTP assembly explosion
type BomComponentFact =
    {
        ParentItem: ItemId
        ComponentItem: ItemId
        UsageQuantity: decimal
        ScrapFactor: decimal
        LeadTimeDays: int
    }

/// Certified transportation lane fact with transit lead time, tariffs, and carbon emissions
type TransportationLaneFact =
    {
        Origin: LocationId
        Destination: LocationId
        FulfillmentMode: FulfillmentMode
        TransitLeadTimeDays: int
        FreightCostPerUnit: decimal
        CarbonEmissionsKgPerUnit: decimal
    }

/// Item cost and margin baselines
type ItemCostFact =
    {
        Item: ItemId
        StandardCogs: decimal
        ListPrice: decimal
    }

/// Supply disruption signal fact streamed from Nexus/Supply
type SupplyDisruptionSignalFact =
    {
        SignalId: string
        DisruptionType: PromiseDisruptionType
        AffectedItem: ItemId option
        AffectedLocation: LocationId option
        EstimatedDelayDays: decimal
        Severity: PromiseRiskTier
        DetectedAt: Timestamp
    }

/// Item strategic priority & ABC/XYZ segmentation fact from Demand Intelligence (CA-D-006 / CA-D-004)
type ItemPlanningPriorityFact =
    {
        Item: ItemId
        PriorityTier: string
        PriorityScore: decimal
        AbcSegment: string option
        XyzSegment: string option
    }

type GetCustomerProfileFactPort = CustomerId -> TaskResult<CustomerProfileFact option, ApplicationError>
type GetNetworkInventoryFactsPort = ItemId -> TaskResult<NetworkInventoryFact list, ApplicationError>
type GetInboundReplenishmentFactsPort = ItemId -> LocationId -> TaskResult<InboundReplenishmentFact list, ApplicationError>
type GetCapacitySlotFactsPort = PhysicalResourceId -> Timestamp -> Timestamp -> TaskResult<CapacitySlotFact list, ApplicationError>
type GetBomComponentFactsPort = ItemId -> TaskResult<BomComponentFact list, ApplicationError>
type GetTransportationLaneFactPort = LocationId -> LocationId -> TaskResult<TransportationLaneFact option, ApplicationError>
type GetItemCostFactPort = ItemId -> TaskResult<ItemCostFact option, ApplicationError>
type GetActiveDisruptionSignalsPort = PlanningScopeId -> TaskResult<SupplyDisruptionSignalFact list, ApplicationError>

/// Decoupled read-only commitment summary fact for cross-capability assessment (DDD aggregate isolation).
type CommitmentSummaryFact =
    {
        CommitmentId: OrderCommitmentId
        CommittedDeliveryDate: Timestamp
    }

type GetCommitmentSummaryPort = OrderCommitmentId -> TaskResult<CommitmentSummaryFact option, ApplicationError>

type GetItemPlanningPriorityPort = ItemId -> TaskResult<ItemPlanningPriorityFact option, ApplicationError>

/// Aggregated functional ports for Promise Intelligence
type PromisePorts =
    {
        ItemExists: ItemExistsPort
        LocationExists: LocationExistsPort
        CustomerExists: CustomerExistsPort
        PlanningScopeExists: PlanningScopeExistsPort
        PhysicalResourceExists: PhysicalResourceExistsPort
        SourceReliability: SourceReliabilityPort
        GetCustomerProfileFact: GetCustomerProfileFactPort
        GetNetworkInventoryFacts: GetNetworkInventoryFactsPort
        GetInboundReplenishmentFacts: GetInboundReplenishmentFactsPort
        GetCapacitySlotFacts: GetCapacitySlotFactsPort
        GetBomComponentFacts: GetBomComponentFactsPort
        GetTransportationLaneFact: GetTransportationLaneFactPort
        GetItemCostFact: GetItemCostFactPort
        GetActiveDisruptionSignals: GetActiveDisruptionSignalsPort
        GetItemPlanningPriority: GetItemPlanningPriorityPort
        GetCommitmentSummary: GetCommitmentSummaryPort
    }
