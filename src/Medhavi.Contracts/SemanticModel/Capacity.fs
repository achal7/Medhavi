// =============================================================================
// Traceability: SE-C-026 Capacity read-side contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

/// Flat representation of an output quantity over a time period.
type Capacity =
    { CapacityMeasureId: string
      OutputQuantity: decimal
      UnitOfMeasureId: string
      TimePeriodMinutes: decimal }
