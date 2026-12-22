namespace Medhavi.SharedKernel

open System.Threading.Tasks
open Medhavi.SemanticModel

type SemanticModelQueries =
    {
        ItemExists: ItemId -> Task<bool>
        LocationExists: LocationId -> Task<bool>
        CustomerExists: CustomerId -> Task<bool>
    }
