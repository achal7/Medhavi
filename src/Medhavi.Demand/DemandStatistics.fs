/// Pure statistical helpers for Demand Intelligence.
module Medhavi.Demand.DemandStatistics

open System

type DemandSampleStatistics =
    { AverageDemand: decimal
      DemandStdDev: decimal
      ObservationCount: int }

/// Computes exact arithmetic mean and population standard deviation over accepted demand observations.
/// Returns None for an empty sample (never fabricates zero demand).
let compute (quantities: decimal list) : DemandSampleStatistics option =
    match quantities with
    | [] -> None
    | xs ->
        let count = xs.Length
        let mean = List.average xs

        let variance =
            xs
            |> List.averageBy(fun q ->
                let diff = q - mean
                diff * diff)

        let stdDev = decimal(Math.Sqrt(float variance))

        Some
            { AverageDemand = mean
              DemandStdDev = stdDev
              ObservationCount = count }
