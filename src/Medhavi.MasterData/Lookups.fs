module Medhavi.SharedKernel.Lookups

open System.Threading.Tasks
open Medhavi.SemanticModel

let sourceReliability (source: string) : Task<decimal> =
    task {
        match source with
        | "SAP-ERP-EMEA" -> return 0.98m
        | "WMS-WEST" -> return 0.96m
        | "EDI-GATEWAY-01" -> return 0.95m
        | "PORTAL-B2B" -> return 0.92m
        | _ -> return 0.90m
    }

let getRevenueContribution (_entityType: string) (entityId: string) : Task<decimal option> =
    task {
        if entityId.Contains("ACME") || entityId.Contains("GLOBAL") || entityId.Contains("1TB") then
            return Some 0.85m
        else
            return Some 0.50m
    }

let getStrategicImportance (_entityType: string) (entityId: string) : Task<decimal option> =
    task {
        if entityId.Contains("NORDIC") || entityId.Contains("POWER") then
            return Some 0.90m
        else
            return Some 0.60m
    }

let getRiskExposure (_entityType: string) (entityId: string) : Task<decimal option> =
    task { if entityId.Contains("BATTERY") then return Some 0.75m else return Some 0.30m }

let getContractualObligation (_entityType: string) (entityId: string) : Task<decimal option> =
    task {
        if entityId.Contains("ORD") || entityId.Contains("GLOBAL") then
            return Some 0.95m
        else
            return Some 0.40m
    }

let getExpectedDataCount (_seriesKey: string) (fromTime: Timestamp) (toTime: Timestamp) : Task<int> =
    task {
        let span = (Timestamp.value toTime) - (Timestamp.value fromTime)
        return max 1 (int span.TotalDays)
    }
