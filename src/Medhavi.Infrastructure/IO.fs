module Medhavi.Infrastructure.IO

open System
open System.IO

let getCsvPath fileName = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "csv", fileName)

let readCsvFile fileName : Result<string, string> =
    let path = getCsvPath fileName

    if System.IO.File.Exists(path) then
        Ok(System.IO.File.ReadAllText(path))
    else
        let fallbackPath = System.IO.Path.Combine("src", "Medhavi.Integration", "csv", fileName)

        if System.IO.File.Exists(fallbackPath) then
            Ok(System.IO.File.ReadAllText(fallbackPath))
        else
            let upFallbackPath = System.IO.Path.Combine("..", fallbackPath)

            if System.IO.File.Exists(upFallbackPath) then
                Ok(System.IO.File.ReadAllText(upFallbackPath))
            else
                let doubleUpFallbackPath = System.IO.Path.Combine("..", "..", fallbackPath)

                if System.IO.File.Exists(doubleUpFallbackPath) then
                    Ok(System.IO.File.ReadAllText(doubleUpFallbackPath))
                else
                    Error(sprintf "CSV file not found: %s (Checked %s and fallbacks)" fileName path)

let resolveDataFilePath (filename: string) : string option =
    let rec ancestorCandidates (dir: DirectoryInfo) =
        if isNull dir then
            []
        else
            let directData = Path.Combine(dir.FullName, "Data", filename)
            let nexusData = Path.Combine(dir.FullName, "src", "Medhavi.Nexus", "Data", filename)
            [ directData; nexusData ] @ ancestorCandidates dir.Parent

    let baseCandidates =
        [ AppContext.BaseDirectory; Directory.GetCurrentDirectory() ]
        |> List.filter(fun p -> not(String.IsNullOrWhiteSpace p) && Directory.Exists p)
        |> List.collect(fun p ->
            let dir = DirectoryInfo p

            [
                Path.Combine(dir.FullName, "Data", filename)
                Path.Combine(dir.FullName, filename)
            ]
            @ ancestorCandidates dir)

    baseCandidates |> List.tryFind File.Exists
