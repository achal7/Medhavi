namespace Medhavi.Demand

open System.Threading.Tasks
open Medhavi.SemanticModel

type Queries =
    {
        GetItemPriorityAndSegment: ItemId -> Task<(string * decimal * string option * string option) option>
    }
