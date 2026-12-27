/// CA-P-005 Evaluate Capable-to-Promise Algorithms
/// Traces to: BA-P-003 Capable-to-Promise Manufacturing Scheduling
module Medhavi.Promise.EvaluateCTP.Algorithms

open System
open Medhavi.Foundation.Failure
open Medhavi.SemanticModel
open Medhavi.Promise
open Model
open Policies

let private addDays (ts: Timestamp) (days: float) (label: string) : Result<Timestamp, DomainError> =
    Timestamp.create((Timestamp.value ts).AddDays days)
    |> Result.mapError(fun err -> DomainError.validation $"{label}: {err}")

let calculateCtpSchedule
    (policy: CapableToPromisePolicy)
    (bomComponents: BomComponentFact list)
    (capacitySlots: CapacitySlotFact list)
    (requestedQty: Quantity)
    (evaluationDate: Timestamp)
    : Result<bool * Timestamp * int * string list * string option, DomainError> =

    let qtyVal = Quantity.value requestedQty

    // 1. Critical-path BOM component lead time
    let maxComponentLeadDays =
        if bomComponents.IsEmpty then 0
        else bomComponents |> List.map (fun b -> b.LeadTimeDays) |> List.max

    let componentStockouts =
        bomComponents
        |> List.filter (fun b -> b.LeadTimeDays > 14)
        |> List.map (fun b -> $"LongLeadTimeComponent: {ItemId.value b.ComponentItem} ({b.LeadTimeDays} days)")

    // 2. Required assembly hours
    let requiredHours =
        let baseHours = qtyVal * policy.StandardAssemblyHoursPerUnit
        let withBuffer = baseHours * (1.0m + (policy.CapacityBufferPct / 100.0m))
        Math.Max(policy.MinShiftHoursPerJob, Math.Round(withBuffer, 2))

    // 3. Find earliest available capacity slot after component arrival
    match addDays evaluationDate (float maxComponentLeadDays) "ComponentArrivalDate" with
    | Error err -> Error err
    | Ok compArrivalDate ->
        let eligibleSlots =
            capacitySlots
            |> List.filter (fun s ->
                Timestamp.value s.ShiftEndDate > Timestamp.value compArrivalDate
                && s.AvailableCapacityHours >= requiredHours)
            |> List.sortBy (fun s -> Timestamp.value s.ShiftDate)

        match eligibleSlots with
        | firstSlot :: _ ->
            let startDt =
                let slotStart = Timestamp.value firstSlot.ShiftDate
                let arrivalDt = Timestamp.value compArrivalDate
                if slotStart >= arrivalDt then slotStart else arrivalDt

            Timestamp.create(startDt.AddDays 1.0)
            |> Result.mapError(fun err -> DomainError.validation $"ProductionFinishDate: {err}")
            |> Result.map(fun finishDate ->
                let totalLeadDays =
                    maxComponentLeadDays
                    + int (Math.Ceiling((Timestamp.value finishDate - Timestamp.value evaluationDate).TotalDays))

                true, finishDate, totalLeadDays, componentStockouts, None)

        | [] ->
            let bottleneck =
                if capacitySlots.IsEmpty then Some "NoPlannedShifts"
                else
                    let minAvail = capacitySlots |> List.minBy (fun s -> s.AvailableCapacityHours)
                    Some (PhysicalResourceId.value minAvail.Resource)

            addDays compArrivalDate 14.0 "FallbackProductionFinishDate"
            |> Result.map(fun fallbackFinish ->
                false, fallbackFinish, maxComponentLeadDays + 14, ("CapacityDeficit" :: componentStockouts), bottleneck)

