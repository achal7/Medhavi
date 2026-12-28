namespace Medhavi.Demand

open System
open System.Threading.Tasks
open Medhavi.Common
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel

type IsItemExists = ItemId -> TaskResult<bool, ApplicationError>
type IsHighPriorityItem = ItemId -> TaskResult<bool, ApplicationError>
type IsLocationExists = LocationId -> TaskResult<bool, ApplicationError>
type IsPlanningScopeExists = PlanningScopeId -> TaskResult<bool, ApplicationError>
type SourceReliability = string -> TaskResult<decimal, ApplicationError>
/// Accepted historical demand observation fact (SE-D-001) replacing SE-C-013 open orders for history consumers.
type HistoricalObservationFact =
    {
        ObservationId: DemandObservationId
        Item: ItemId
        Location: LocationId
        Quantity: Quantity
        BusinessTime: Timestamp
    }

type GetHistoricalObservations =
    PlanningScopeId -> TimeSpan -> Timestamp -> TaskResult<HistoricalObservationFact list, ApplicationError>
type GetPublishedDemands = PlanningScopeId -> TaskResult<int * DemandId list, ApplicationError>
type GetTotalSeriesCount = PlanningScopeId -> TaskResult<int, ApplicationError>
type GetRevenueContribution = string -> string -> TaskResult<decimal option, ApplicationError>
type GetStrategicImportance = string -> string -> TaskResult<decimal option, ApplicationError>
type GetRiskExposure = string -> string -> TaskResult<decimal option, ApplicationError>
type GetContractualObligation = string -> string -> TaskResult<decimal option, ApplicationError>
type GetBaseline = ItemId -> LocationId -> TaskResult<(decimal * decimal) option, ApplicationError>
type GetAnalogItem = ItemId -> TaskResult<ItemId option, ApplicationError>
type TryGetLatestForecastAgeHours = ItemId -> LocationId -> Timestamp -> TaskResult<int option, ApplicationError>
type TryEstimateRefreshWapeImprovement = ItemId -> LocationId -> TaskResult<decimal option, ApplicationError>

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

type GetPictureDemandFactsPort = PlanningScopeId -> TaskResult<PictureFacts, ApplicationError>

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
    ItemId -> LocationId -> Timestamp -> Timestamp -> TaskResult<PublishedInterventionFact list, ApplicationError>

type GetPublishedInterventionsBatchPort =
    (ItemId * LocationId) list -> Timestamp -> Timestamp -> TaskResult<PublishedInterventionFact list, ApplicationError>

/// Clean Demand Domain Query Ports (Zero Notification Ports; all events dispatched via Envelope Store)
type DemandPorts =
    {
        IsItemExists: IsItemExists
        IsLocationExists: IsLocationExists
        IsPlanningScopeExists: IsPlanningScopeExists
        SourceReliability: SourceReliability
        GetHistoricalObservations: GetHistoricalObservations
        GetPublishedDemands: GetPublishedDemands
        GetRevenueContribution: GetRevenueContribution
        GetStrategicImportance: GetStrategicImportance
        GetRiskExposure: GetRiskExposure
        GetContractualObligation: GetContractualObligation
        GetPictureDemandFacts: GetPictureDemandFactsPort
        GetBaseline: GetBaseline
        IsHighPriority: IsHighPriorityItem
        GetAnalogItem: GetAnalogItem
        IsScenarioAdjustmentActive: IsScenarioAdjustmentActivePort
        TryGetLatestForecastAgeHours: TryGetLatestForecastAgeHours
        TryEstimateRefreshWapeImprovement: TryEstimateRefreshWapeImprovement
        GetPublishedInterventions: GetPublishedInterventionsPort
        GetPublishedInterventionsBatch: GetPublishedInterventionsBatchPort
    }
