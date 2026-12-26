// =============================================================================
// Traceability: SE-C-037 Enterprise Governed Vocabulary Entry contract
// =============================================================================
namespace Medhavi.Contracts.SemanticModel

/// Flat representation of a governed vocabulary entry (SE-C-037).
type VocabularyEntry =
    {
        CategoryId: string
        Id: string
        Name: string
        State: string
    }
