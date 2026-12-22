/// Pure APS forecast consumption, bucketing, and future net-gap algorithms (extracted from ComposeNexus.fs:147-280, 834-875).
/// Zero I/O, zero silent Timestamp.now() fallbacks, zero failwith.
module Medhavi.Supply.PlanningNetting

open System
open Medhavi.SemanticModel

type ForecastBucketLine =
    { Item: ItemId
      Location: LocationId
      BucketStart: DateTimeOffset
      BucketEnd: DateTimeOffset
      Mean: decimal }

type FirmDemandLine =
    { Item: ItemId
      Location: LocationId
      Quantity: Quantity
      NeedDate: Timestamp }

/// Resolves the 1-based bucket index for a given need timestamp against ordered forecast buckets.
let private resolveBucketIndex
    (orderedBuckets: (int * DateTimeOffset * DateTimeOffset) list)
    (needDt: DateTimeOffset)
    : int =
    match orderedBuckets with
    | [] -> 1
    | _ ->
        let firstStart = orderedBuckets |> List.head |> (fun (_, s, _) -> s)
        let lastIdx, _, lastEnd = orderedBuckets |> List.last

        orderedBuckets
        |> List.tryFind(fun (_, bStart, bEnd) -> needDt >= bStart && needDt <= bEnd)
        |> Option.map(fun (idx, _, _) -> idx)
        |> Option.defaultWith(fun () ->
            if needDt < firstStart then
                1
            else
                let weeksAfter = max 1 (int(Math.Ceiling((needDt - lastEnd).TotalDays / 7.0)))
                lastIdx + weeksAfter)

/// APS Forecast Consumption / Netting: firm orders consume forecast inside each bucket;
/// effective gross requirement = firmQty + max 0 (forecastQty - firmQty) = max forecastQty firmQty.
/// When no forecast lines exist, groups firm demands chronologically by 7-day buckets from the earliest demand.
let consumeForecastWithFirmDemands
    (forecastLines: ForecastBucketLine list)
    (firmDemands: FirmDemandLine list)
    : Result<DemandForecastFact list, string> =
    match forecastLines with
    | [] ->
        match firmDemands with
        | [] -> Ok []
        | xs ->
            let minDate = xs |> List.map(fun f -> Timestamp.value f.NeedDate) |> List.min

            xs
            |> List.map(fun f ->
                let needDt = Timestamp.value f.NeedDate
                let bucketIdx = max 1 (int((needDt - minDate).TotalDays / 7.0) + 1)

                { Item = f.Item
                  Location = f.Location
                  PeriodBucket = bucketIdx
                  Quantity = f.Quantity
                  NeedDate = f.NeedDate })
            |> List.sortBy(fun f -> (f.PeriodBucket, ItemId.value f.Item, LocationId.value f.Location))
            |> Ok
    | lines ->
        let orderedBuckets =
            lines
            |> List.map(fun l -> l.BucketStart, l.BucketEnd)
            |> List.distinctBy fst
            |> List.sortBy fst
            |> List.mapi(fun idx (bStart, bEnd) -> (idx + 1, bStart, bEnd))

        let bucketIndexByStart =
            orderedBuckets |> List.map(fun (idx, bStart, _) -> (bStart, idx)) |> Map.ofList

        let bucketEndByIndex =
            orderedBuckets |> List.map(fun (idx, _, bEnd) -> (idx, bEnd)) |> Map.ofList

        let forecastByKey =
            lines
            |> List.choose(fun l ->
                Map.tryFind l.BucketStart bucketIndexByStart
                |> Option.map(fun bucketIdx -> ((l.Item, l.Location, bucketIdx), l.Mean)))
            |> List.groupBy fst
            |> List.map(fun (k, entries) -> (k, entries |> List.sumBy snd))
            |> Map.ofList

        let firmByKey =
            firmDemands
            |> List.map(fun f ->
                let bIdx = resolveBucketIndex orderedBuckets (Timestamp.value f.NeedDate)
                ((f.Item, f.Location, bIdx), (Quantity.value f.Quantity, f.NeedDate)))
            |> List.groupBy fst
            |> List.map(fun (k, entries) ->
                let totalQty = entries |> List.sumBy(fun (_, (q, _)) -> q)
                let latestNeed = entries |> List.map(fun (_, (_, ts)) -> ts) |> List.max
                (k, (totalQty, latestNeed)))
            |> Map.ofList

        let allKeys =
            (forecastByKey |> Map.toList |> List.map fst) @ (firmByKey |> Map.toList |> List.map fst)
            |> List.distinct

        let folder acc ((item, loc, bucketIdx) as k) =
            match acc with
            | Error e -> Error e
            | Ok items ->
                let forecastQty = Map.tryFind k forecastByKey |> Option.defaultValue 0.0m
                let firmOpt = Map.tryFind k firmByKey
                let firmQty = firmOpt |> Option.map fst |> Option.defaultValue 0.0m
                let effectiveQty = max forecastQty firmQty

                if effectiveQty <= 0.0m then
                    Ok items
                else
                    let needDateRes =
                        match Map.tryFind bucketIdx bucketEndByIndex with
                        | Some bEnd ->
                            Timestamp.create bEnd |> Result.mapError(fun e -> $"Invalid bucket end timestamp: {e}")
                        | None ->
                            match firmOpt with
                            | Some(_, ts) -> Ok ts
                            | None -> Error $"Missing bucket end timestamp for bucket {bucketIdx}."

                    match needDateRes, Quantity.create effectiveQty with
                    | Ok needDate, Ok qty ->
                        Ok(
                            { Item = item
                              Location = loc
                              PeriodBucket = bucketIdx
                              Quantity = qty
                              NeedDate = needDate }
                            :: items
                        )
                    | Error e, _ -> Error e
                    | _, Error e -> Error $"Invalid netted quantity {effectiveQty}: {e}"

        allKeys
        |> List.fold folder (Ok [])
        |> Result.map(List.sortBy(fun f -> (f.PeriodBucket, ItemId.value f.Item, LocationId.value f.Location)))

/// Pure window net-gap computation: max 0 (windowDemand - max 0 (onHand - allocated + inboundSupply)).
let computeFutureNetGap
    (item: ItemId)
    (loc: LocationId)
    (fromTs: Timestamp)
    (span: TimeSpan)
    (forecast: DemandForecastFact list)
    (onHand: decimal)
    (allocated: decimal)
    (inboundSupply: decimal)
    : decimal =
    let horizonStart = Timestamp.value fromTs
    let horizonEnd = horizonStart.Add(span)

    let windowDemand =
        forecast
        |> List.filter(fun f ->
            f.Item = item
            && f.Location = loc
            && Timestamp.value f.NeedDate >= horizonStart
            && Timestamp.value f.NeedDate <= horizonEnd)
        |> List.sumBy(fun f -> Quantity.value f.Quantity)

    max 0.0m (windowDemand - max 0.0m (onHand - allocated + inboundSupply))
