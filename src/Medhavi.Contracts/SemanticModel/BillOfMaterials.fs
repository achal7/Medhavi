// =============================================================================
// Traceability: SE-C-018 Bill of Materials and BOMLine read-side contracts
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

type BomLine =
    { LineId: string
      SequenceNumber: int option
      ComponentItemId: string
      QuantityPerParent: decimal
      UnitOfMeasureId: string }

type BillOfMaterials =
    { Id: string
      ParentItemId: string
      VersionNumber: int
      EffectiveDate: string option
      EndDate: string option
      Lines: BomLine list
      State: string }
