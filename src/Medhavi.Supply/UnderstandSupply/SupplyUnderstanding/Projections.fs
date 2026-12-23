namespace Medhavi.Supply.UnderstandSupply.SupplyUnderstanding

open Medhavi.SemanticModel
open Medhavi.Contracts.Supply

type Projection = Map<PlanningScopeId, SupplyUnderstandingDto>

module Projection =
    let private mapContinuity =
        function
        | Model.Known Model.ContinuityStatus.Stable -> InterpretationStatus.Known SupplyContinuityStatus.Stable
        | Model.Known Model.ContinuityStatus.AtRisk -> InterpretationStatus.Known SupplyContinuityStatus.AtRisk
        | Model.Known Model.ContinuityStatus.Disrupted -> InterpretationStatus.Known SupplyContinuityStatus.Disrupted
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private mapCapacity =
        function
        | Model.Known Model.CapacityAdequacyStatus.Sufficient -> InterpretationStatus.Known CapacityAdequacyStatus.Sufficient
        | Model.Known Model.CapacityAdequacyStatus.Constrained -> InterpretationStatus.Known CapacityAdequacyStatus.Constrained
        | Model.Known Model.CapacityAdequacyStatus.Critical -> InterpretationStatus.Known CapacityAdequacyStatus.Critical
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private mapInventory =
        function
        | Model.Known Model.InventoryPositionStatus.Healthy -> InterpretationStatus.Known InventoryPositionStatus.Healthy
        | Model.Known Model.InventoryPositionStatus.AtRisk -> InterpretationStatus.Known InventoryPositionStatus.AtRisk
        | Model.Known Model.InventoryPositionStatus.Critical -> InterpretationStatus.Known InventoryPositionStatus.Critical
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private mapSupplier =
        function
        | Model.Known Model.SupplierCommitmentPostureStatus.HighConfidence -> InterpretationStatus.Known SupplierCommitmentPostureStatus.HighConfidence
        | Model.Known Model.SupplierCommitmentPostureStatus.MediumConfidence -> InterpretationStatus.Known SupplierCommitmentPostureStatus.MediumConfidence
        | Model.Known Model.SupplierCommitmentPostureStatus.LowConfidence -> InterpretationStatus.Known SupplierCommitmentPostureStatus.LowConfidence
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private mapRisk =
        function
        | Model.Known Model.OverallSupplyRiskLevel.Low -> InterpretationStatus.Known OverallSupplyRiskLevel.Low
        | Model.Known Model.OverallSupplyRiskLevel.Medium -> InterpretationStatus.Known OverallSupplyRiskLevel.Medium
        | Model.Known Model.OverallSupplyRiskLevel.High -> InterpretationStatus.Known OverallSupplyRiskLevel.High
        | Model.Known Model.OverallSupplyRiskLevel.Critical -> InterpretationStatus.Known OverallSupplyRiskLevel.Critical
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private mapConfidence =
        function
        | Model.Known Model.ConfidenceLevel.High -> InterpretationStatus.Known SupplyUnderstandingConfidenceLevel.High
        | Model.Known Model.ConfidenceLevel.Medium -> InterpretationStatus.Known SupplyUnderstandingConfidenceLevel.Medium
        | Model.Known Model.ConfidenceLevel.Low -> InterpretationStatus.Known SupplyUnderstandingConfidenceLevel.Low
        | Model.Incomplete reason -> InterpretationStatus.Incomplete reason

    let private emptyInterpretation: Model.Interpretation =
        { Continuity = Model.InterpretationStatus.Incomplete "Not initialized"
          ContinuityDrivers = []
          CapacityAdequacy = Model.InterpretationStatus.Incomplete "Not initialized"
          Bottlenecks = []
          InventoryPosition = Model.InterpretationStatus.Incomplete "Not initialized"
          StockoutRiskItems = []
          ExcessInventoryItems = []
          SupplierPosture = Model.InterpretationStatus.Incomplete "Not initialized"
          CriticalDependencies = []
          OverallRisk = Model.InterpretationStatus.Incomplete "Not initialized"
          RiskDrivers = []
          Confidence = Model.InterpretationStatus.Incomplete "Not initialized"
          ConfidenceFactors = []
          ReasonCodes = [] }

    let private mapInterpretation (domainInter: Model.Interpretation) : SupplyInterpretation =
        { Continuity = mapContinuity domainInter.Continuity
          ContinuityDrivers = domainInter.ContinuityDrivers
          CapacityAdequacy = mapCapacity domainInter.CapacityAdequacy
          Bottlenecks = domainInter.Bottlenecks
          InventoryPosition = mapInventory domainInter.InventoryPosition
          StockoutRiskItems = domainInter.StockoutRiskItems
          ExcessInventoryItems = domainInter.ExcessInventoryItems
          SupplierPosture = mapSupplier domainInter.SupplierPosture
          CriticalDependencies = domainInter.CriticalDependencies
          OverallRisk = mapRisk domainInter.OverallRisk
          RiskDrivers = domainInter.RiskDrivers
          Confidence = mapConfidence domainInter.Confidence
          ConfidenceFactors = domainInter.ConfidenceFactors
          ReasonCodes = domainInter.ReasonCodes }

    /// Map domain aggregate state to DTO.
    let mapToDto (su: Model.SupplyUnderstanding) : SupplyUnderstandingDto =
        let currentVersion = su.Versions |> List.sortByDescending(fun v -> v.VersionNumber) |> List.tryHead

        let interp = currentVersion |> Option.map(fun v -> v.Interpretation) |> Option.defaultValue emptyInterpretation

        { PlanningScopeId = PlanningScopeId.value su.PlanningScopeId
          VersionNumber = currentVersion |> Option.map(fun v -> v.VersionNumber) |> Option.defaultValue 0
          Interpretation = mapInterpretation interp
          EvidencePictureVersion = currentVersion |> Option.map(fun v -> v.EvidencePictureVersion) |> Option.defaultValue 0L
          TransactionTime = currentVersion |> Option.map(fun v -> Timestamp.value v.TransactionTime) |> Option.defaultValue System.DateTimeOffset.UtcNow
          LastPublishedTime =
            su.Versions
            |> List.tryFind(fun v -> v.State = Model.VersionState.Published)
            |> Option.bind(fun v -> v.PublicationTime)
            |> Option.map Timestamp.value
          State = currentVersion |> Option.map(fun v -> v.State.ToString()) |> Option.defaultValue "Draft" }

    let initial: Projection = Map.empty

    /// Pure projection fold (catamorphism).
    let apply (state: Projection) (event: Model.SupplyUnderstandingEvent) : Projection =
        match event with
        | Model.SupplyUnderstandingRevised(su, _)
        | Model.SupplyUnderstandingPublished(su, _, _) -> state |> Map.add su.PlanningScopeId (mapToDto su)

    /// Seed projection from existing aggregates.
    let seedFromAggregates (aggregates: Model.SupplyUnderstanding list) : Projection =
        aggregates |> List.fold(fun state agg -> Map.add agg.PlanningScopeId (mapToDto agg) state) initial
