namespace Medhavi.Demand

open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type IsItemExists = ItemId -> TaskResult<bool, ApplicationError>
type IsHighPriorityItem = ItemId -> TaskResult<bool, ApplicationError>
type IsLocationExists = LocationId -> TaskResult<bool, ApplicationError>
type IsPlanningScopeExists = PlanningScopeId -> TaskResult<bool, ApplicationError>
type SourceReliability = string -> TaskResult<decimal, ApplicationError>
type GetHistoricalDemands = PlanningScopeId -> int -> TaskResult<DemandId list, ApplicationError>
type GetPublishedDemands = PlanningScopeId -> TaskResult<int * DemandId list, ApplicationError>
type GetTotalSeriesCount = PlanningScopeId -> TaskResult<int, ApplicationError>
type GetRevenueContribution = string -> string -> Task<decimal option>
type GetStrategicImportance = string -> string -> Task<decimal option>
type GetRiskExposure = string -> string -> Task<decimal option>
type GetContractualObligation = string -> string -> Task<decimal option>
type GetExpectedDataCount = string -> Timestamp -> Timestamp -> Task<int>
type GetBaseline = ItemId -> LocationId -> TaskResult<(decimal * decimal) option, ApplicationError>
type GetAnalogItem = ItemId -> TaskResult<ItemId option, ApplicationError>
type TryGetLatestForecastAgeHours = ItemId -> LocationId -> Timestamp -> Task<int option>
type TryEstimateRefreshWapeImprovement = ItemId -> LocationId -> Task<decimal option>

type IsScenarioAdjustmentActivePort = ScenarioAdjustmentId -> TaskResult<bool, ApplicationError>

/// Pure domain fact representing a demand pinned in a Published Enterprise Picture version (BR-D-400).
/// Replaces Contracts DemandDto so pure domain Behaviors never depend on Medhavi.Contracts.
type PictureDemandFact =
    {
        DemandId: DemandId
        Item: ItemId
        Location: LocationId
        Quantity: Quantity
        NeedWindowPreferred: Timestamp option
        NeedWindowLatest: Timestamp
    }

/// SE-C-013 demand facts referenced by a Published Enterprise Picture version (BR-D-400).
/// The demand facts of the latest Published Enterprise Picture for a Planning Scope.
type PictureFacts =
    {
        PictureVersion: int
        Demands: PictureDemandFact list
    }

type GetPictureDemandFactsPort = PlanningScopeId -> Task<PictureFacts>

/// SE-D-018 published demand intervention lift fact for CA-D-002 forecast projection.
type PublishedInterventionFact =
    {
        ImpactId: DemandInterventionImpactId
        Item: ItemId
        Location: LocationId
        AssessedDemandLift: Quantity
        LiftConfidence: decimal
        TemporalValidityStart: Timestamp
        TemporalValidityEnd: Timestamp
    }

type GetPublishedInterventionsPort =
    ItemId -> LocationId -> Timestamp -> Timestamp -> Task<PublishedInterventionFact list>

/// Clean Demand Domain Query Ports (Zero Notification Ports; all events dispatched via Envelope Store)
type DemandPorts =
    {
        IsItemExists: IsItemExists
        IsLocationExists: IsLocationExists
        IsPlanningScopeExists: IsPlanningScopeExists
        SourceReliability: SourceReliability
        GetHistoricalDemands: GetHistoricalDemands
        GetPublishedDemands: GetPublishedDemands
        GetTotalSeriesCount: GetTotalSeriesCount
        GetRevenueContribution: GetRevenueContribution
        GetStrategicImportance: GetStrategicImportance
        GetRiskExposure: GetRiskExposure
        GetContractualObligation: GetContractualObligation
        GetExpectedDataCount: GetExpectedDataCount
        GetPictureDemandFacts: GetPictureDemandFactsPort
        GetBaseline: GetBaseline
        IsHighPriority: IsHighPriorityItem
        GetAnalogItem: GetAnalogItem
        IsScenarioAdjustmentActive: IsScenarioAdjustmentActivePort
        TryGetLatestForecastAgeHours: TryGetLatestForecastAgeHours
        TryEstimateRefreshWapeImprovement: TryEstimateRefreshWapeImprovement
        GetPublishedInterventions: GetPublishedInterventionsPort
    }
