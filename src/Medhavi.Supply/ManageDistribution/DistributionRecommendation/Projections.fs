namespace Medhavi.Supply.ManageDistribution.DistributionRecommendation

open Medhavi.SemanticModel
open Medhavi.Contracts.Supply
open Medhavi.Supply
open Model

/// SE-S-080 — Distribution Recommendation Projections
/// Traces to: Supply Intelligence Specification §4.3.1 (SE-S-080)
type Projection = Map<DistributionRequirementId, DistributionRecommendationDto>

module Projection =
    let private mapLifecycleState = function
        | DistributionRecommendationLifecycleState.Active -> Medhavi.Contracts.Supply.DistributionRecommendationLifecycleState.Active
        | DistributionRecommendationLifecycleState.Superseded -> Medhavi.Contracts.Supply.DistributionRecommendationLifecycleState.Superseded
        | DistributionRecommendationLifecycleState.Withdrawn -> Medhavi.Contracts.Supply.DistributionRecommendationLifecycleState.Withdrawn

    let private mapStrategy = function
        | DistributionStrategy.PreferredSource -> DistributionStrategyType.PreferredSource
        | DistributionStrategy.AlternateSource -> DistributionStrategyType.AlternateSource
        | DistributionStrategy.CrossDock -> DistributionStrategyType.CrossDock
        | DistributionStrategy.Deferral -> DistributionStrategyType.Deferral

    let private mapAllocationPolicy = function
        | AllocationPolicy.FairShare -> AllocationPolicyType.FairShare
        | AllocationPolicy.PriorityBased -> AllocationPolicyType.PriorityBased
        | AllocationPolicy.ServiceLevelPriority -> AllocationPolicyType.ServiceLevelPriority

    let private mapDeploymentPriority = function
        | DeploymentPriority.ServiceProtection -> DeploymentPriorityType.ServiceProtection
        | DeploymentPriority.PromotionSupport -> DeploymentPriorityType.PromotionSupport
        | DeploymentPriority.NewProductLaunch -> DeploymentPriorityType.NewProductLaunch
        | DeploymentPriority.SeasonalPositioning -> DeploymentPriorityType.SeasonalPositioning
        | DeploymentPriority.InventoryBalancing -> DeploymentPriorityType.InventoryBalancing

    let private mapFeasibility = function
        | DistributionFeasibility.FullyFeasible -> DistributionFeasibilityStatus.FullyFeasible
        | DistributionFeasibility.ConditionallyFeasible -> DistributionFeasibilityStatus.ConditionallyFeasible
        | DistributionFeasibility.Infeasible -> DistributionFeasibilityStatus.Infeasible

    let private mapConfidence = function
        | DistributionConfidence.High -> DistributionConfidenceLevel.High
        | DistributionConfidence.Medium -> DistributionConfidenceLevel.Medium
        | DistributionConfidence.Low -> DistributionConfidenceLevel.Low

    let private mapSourceLocation (s: SourceLocationAllocation) : SourceLocationAllocationDto =
        { LocationId = LocationId.value s.Location
          Quantity = Quantity.value s.Quantity
          DepartureTiming = Timestamp.value s.DepartureTiming }

    let private mapLaneUsage (l: LaneUsage) : LaneUsageDto =
        { LaneId = TransportationLaneId.value l.Lane
          TransitTimeHours = l.TransitTimeHours
          LaneCapacityUtilization = l.LaneCapacityUtilization }

    let private mapConstraint (c: FeasibilityConstraint) : FeasibilityConstraintDto =
        { ConstraintType = c.ConstraintType
          Description = c.Description
          AffectedDimension = c.AffectedDimension }

    let private mapRisk (r: RiskSignal) : RiskSignalDto =
        { RiskType = r.RiskType
          Severity = sprintf "%A" r.Severity
          Description = r.Description
          AffectedMovementCount = r.AffectedMovementCount }

    let toDto (recAgg: DistributionRecommendationAggregate) : DistributionRecommendationDto =
        let reqId = DistributionRequirementId.value recAgg.RequirementReference
        { RecommendationId = sprintf "%s#v%d" reqId recAgg.VersionNumber
          RequirementReference = reqId
          PlanningScopeId = PlanningScopeId.value recAgg.PlanningScopeId
          VersionNumber = recAgg.VersionNumber
          LifecycleState = mapLifecycleState recAgg.LifecycleState
          ItemId = ItemId.value recAgg.Item
          RequiredQuantity = Quantity.value recAgg.RequiredQuantity
          DestinationLocationId = LocationId.value recAgg.DestinationLocation
          RequiredDeliveryDate = Timestamp.value recAgg.RequiredDeliveryDate
          SourceLocations = recAgg.SourceLocations |> List.map mapSourceLocation
          LanesUsed = recAgg.LanesUsed |> List.map mapLaneUsage
          DepartureTiming = Timestamp.value recAgg.DepartureTiming
          ExpectedArrivalTiming = Timestamp.value recAgg.ExpectedArrivalTiming
          Strategy = mapStrategy recAgg.Strategy
          AllocationPolicyUsed = recAgg.AllocationPolicyUsed |> Option.map mapAllocationPolicy
          AllocatedQuantity = recAgg.AllocationOutcome |> Option.map (fun a -> Quantity.value a.AllocatedQuantity)
          DeferredQuantity = recAgg.AllocationOutcome |> Option.map (fun a -> Quantity.value a.DeferredQuantity)
          DeferralReason = recAgg.AllocationOutcome |> Option.bind (fun a -> a.DeferralReason)
          DeploymentPriority = mapDeploymentPriority recAgg.DeploymentPriority
          FeasibilityStatus = mapFeasibility recAgg.Feasibility.Overall
          FeasibilityConstraints = recAgg.FeasibilityConstraints |> List.map mapConstraint
          ConfidenceLevel = mapConfidence recAgg.Confidence.Overall
          StabilityScore = recAgg.Stability.StabilityScore
          ChangeCount = recAgg.Stability.ChangeCount
          RiskSignals = recAgg.RiskSignals |> List.map mapRisk
          ReasonCodes = recAgg.ReasonCodes |> List.map (sprintf "%A")
          DecisionRationale = recAgg.DecisionRationale
          DecisionEvidenceReferences = recAgg.DecisionEvidenceReferences
          CreatedTimestamp = Timestamp.value recAgg.CreatedTimestamp
          SupersededVersionId = recAgg.SupersededByVersion |> Option.map (fun v -> $"%s{reqId}#v%d{v}") }

    /// Projects active distribution recommendation to read-only fact for DistributionPlan baseline composition (AB-S-071)
    let toActiveRecommendationFact (recAgg: DistributionRecommendationAggregate) : ActiveDistributionRecommendationFact =
        { RequirementId = recAgg.RequirementReference
          VersionNumber = recAgg.VersionNumber
          ItemId = recAgg.Item
          DestinationLocation = recAgg.DestinationLocation
          RequiredQuantity = recAgg.RequiredQuantity
          RequiredArrivalDate = recAgg.RequiredDeliveryDate
          SourceLocations = recAgg.SourceLocations |> List.map (fun s -> (s.Location, s.Quantity, s.DepartureTiming))
          LanesUsed = recAgg.LanesUsed |> List.map (fun l -> (l.Lane, l.TransitTimeHours, l.LaneCapacityUtilization))
          DepartureTiming = recAgg.DepartureTiming
          ExpectedArrivalTiming = recAgg.ExpectedArrivalTiming
          Strategy = recAgg.Strategy
          AlternativeStrategy = recAgg.AlternativeStrategy
          Feasibility = recAgg.Feasibility.Overall
          Confidence = recAgg.Confidence.Overall
          StabilityScore = recAgg.Stability.StabilityScore
          StabilityChangeCount = recAgg.Stability.ChangeCount
          HasFeasibilityViolations =
            recAgg.FeasibilityConstraints
            |> List.exists (fun c -> c.ConstraintType = "Hard" || c.ConstraintType = "Violation")
          HasFeasibilityConditions =
            recAgg.Feasibility.Overall = DistributionFeasibility.ConditionallyFeasible }

    let seedFromAggregates (aggregates: DistributionRecommendationAggregate list) : Projection =
        aggregates
        |> List.map (fun a -> a.RequirementReference, toDto a)
        |> Map.ofList

    let apply (state: Projection) (event: DistributionRecommendationEvent) : Projection =
        match event with
        | DistributionRecommendationCreated(recAgg, _) ->
            state |> Map.add recAgg.RequirementReference (toDto recAgg)
        | DistributionRecommendationWithdrawn(recAgg, _) ->
            state |> Map.add recAgg.RequirementReference (toDto recAgg)
