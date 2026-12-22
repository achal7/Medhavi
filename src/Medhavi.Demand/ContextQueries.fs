module Medhavi.Demand.ContextQueries

open System.Threading.Tasks
open Medhavi.SemanticModel

let resolveItemPriorityAndSegment
    (priorityCtx: PrioritizeDemand.Context.PlanningPriorityContext)
    (segmentCtx: SegmentDemand.Context.PlanningClassificationContext)
    (itemId: ItemId)
    : Task<(string * decimal * string option * string option) option> =
    task {
        let itemStr = ItemId.value itemId
        let! priorities = priorityCtx.Queries.GetAll()
        let! segments = segmentCtx.Queries.GetAll()
        let pOpt = priorities |> List.tryFind(fun p -> p.EntityId = itemStr)

        let abcOpt =
            segments
            |> List.tryFind(fun s -> s.EntityId = itemStr && s.ClassificationType = "ABC")
            |> Option.map(fun s -> s.CurrentClassification)

        let xyzOpt =
            segments
            |> List.tryFind(fun s -> s.EntityId = itemStr && s.ClassificationType = "XYZ")
            |> Option.map(fun s -> s.CurrentClassification)

        match pOpt, abcOpt with
        | Some p, _ -> return Some(p.CurrentPriority, p.PriorityScore, abcOpt, xyzOpt)
        | None, Some abc ->
            let inferredTier, inferredScore =
                match abc with
                | "A" -> ("High", 80.0m)
                | "B" -> ("Medium", 55.0m)
                | _ -> ("Low", 30.0m)

            return Some(inferredTier, inferredScore, abcOpt, xyzOpt)
        | None, None -> return None
    }
