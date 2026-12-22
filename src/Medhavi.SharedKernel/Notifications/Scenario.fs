namespace Medhavi.SharedKernel.BusinessNotifications

open Medhavi.SemanticModel

/// External SE-C-039: Scenario Adjustment Published Notification (consumed by CA-D-011 Model Demand Interventions).
type ScenarioAdjustmentPublishedNotification =
    { AdjustmentId: string
      Item: ItemId
      Location: LocationId
      InterventionType: string
      Magnitude: decimal
      TemporalValidityStart: Timestamp
      TemporalValidityEnd: Timestamp
      IsActive: bool }
