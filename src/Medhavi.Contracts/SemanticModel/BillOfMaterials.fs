// =============================================================================
// Traceability: SE-C-018 Bill of Materials and BOMLine read-side contracts
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

open System

type BomLine =
    {
        LineId: string
        SequenceNumber: int option
        ComponentItemId: string
        QuantityPerParent: decimal
    }

type BillOfMaterials =
    {
        Id: string
        ParentItemId: string
        VersionNumber: int
        EffectiveDate: DateTimeOffset option
        EndDate: DateTimeOffset option
        Lines: BomLine list
        State: string
    }
