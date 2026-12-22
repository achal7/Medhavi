namespace Medhavi.Client.Components

open System
open Medhavi.Client.ViewComposition.Component

[<RequireQualifiedAccess>]
type FieldKind =
    | TextField
    | TextAreaField
    | DecimalField of minVal: decimal * step: decimal
    | IntField of minVal: int
    | SelectField of options: string list
    | DateTimeField
    | BoolField

type ActionFieldSpec =
    { Key: string
      Label: string
      Kind: FieldKind
      Required: bool
      InitialValue: ParameterValue option
      Placeholder: string }

type ActionFormSpec =
    { SchemaId: string
      Title: string
      SubmitLabel: string
      Fields: ActionFieldSpec list }

module ActionParameterSchemas =

    let private parseTargetParts (targets: string list) : string option * string * string =
        match targets |> List.filter (not << String.IsNullOrWhiteSpace) with
        | [ single ] ->
            if single.Contains("@") then
                let parts = single.Split('@')
                Some single, parts.[0], (if parts.Length > 1 then parts.[1] else "")
            elif single.Contains("#") then
                let parts = single.Split('#')
                Some single, parts.[0], (if parts.Length > 1 then parts.[1] else "")
            else
                Some single, "", ""
        | _ -> None, "", ""

    let private textField key label required initial placeholder =
        { Key = key
          Label = label
          Kind = FieldKind.TextField
          Required = required
          InitialValue = initial |> Option.map StringValue
          Placeholder = placeholder }

    let private textAreaField key label required initial placeholder =
        { Key = key
          Label = label
          Kind = FieldKind.TextAreaField
          Required = required
          InitialValue = initial |> Option.map StringValue
          Placeholder = placeholder }

    let private decimalField key label minVal step required initial placeholder =
        { Key = key
          Label = label
          Kind = FieldKind.DecimalField(minVal, step)
          Required = required
          InitialValue = initial |> Option.map DecimalValue
          Placeholder = placeholder }

    let private selectField key label options required initial =
        { Key = key
          Label = label
          Kind = FieldKind.SelectField options
          Required = required
          InitialValue = initial |> Option.map StringValue
          Placeholder = "" }

    let private dateTimeField key label required initial =
        { Key = key
          Label = label
          Kind = FieldKind.DateTimeField
          Required = required
          InitialValue = initial |> Option.map DateTimeValue
          Placeholder = "" }

    let private boolField key label initial =
        { Key = key
          Label = label
          Kind = FieldKind.BoolField
          Required = false
          InitialValue = Some(BooleanValue initial)
          Placeholder = "" }

    let tryFindForm (schemaId: string) (targets: string list) (planningScopeId: string option) : ActionFormSpec option =
        let targetOpt, itemPart, locPart = parseTargetParts targets
        let scopeDefault = planningScopeId |> Option.filter (not << String.IsNullOrWhiteSpace)
        let todayUtc = DateTimeOffset(DateTimeOffset.UtcNow.Date, TimeSpan.Zero)

        match schemaId with
        | "demand-observation-confirm-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Confirm Demand Observation"
                  SubmitLabel = "Confirm Observation"
                  Fields =
                    [ textAreaField
                          "Reason"
                          "Confirmation Reason"
                          true
                          None
                          "Enter verification rationale (e.g. Verified against ERP shipment record)..." ] }

        | "demand-observation-dismiss-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Dismiss Observation as Noise"
                  SubmitLabel = "Dismiss Observation"
                  Fields =
                    [ textAreaField
                          "Reason"
                          "Dismissal Reason"
                          true
                          None
                          "Enter dismissal rationale (e.g. Duplicate POS batch or unverified promotional anomaly)..." ] }

        | "demand-sensing-baseline-form" ->
            let itemInit = if String.IsNullOrWhiteSpace itemPart then None else Some itemPart
            let locInit = if String.IsNullOrWhiteSpace locPart then None else Some locPart

            Some
                { SchemaId = schemaId
                  Title = "Initialize Demand Sensing Baseline"
                  SubmitLabel = "Initialize Baseline"
                  Fields =
                    [ textField "Item" "Item ID" true itemInit "e.g. Drive-1TB"
                      textField "Location" "Location ID" true locInit "e.g. FrankfurtDC"
                      decimalField
                          "BaselineMean"
                          "Baseline Mean (Optional: blank derives from Accepted Observations)"
                          0.0m
                          10.0m
                          false
                          None
                          "Auto-derived if blank"
                      decimalField
                          "BaselineStdDev"
                          "Baseline StdDev (Optional: blank derives from Accepted Observations)"
                          0.0m
                          5.0m
                          false
                          None
                          "Auto-derived if blank" ] }

        | "demand-sensing-signal-form" ->
            let itemInit = if String.IsNullOrWhiteSpace itemPart then None else Some itemPart
            let locInit = if String.IsNullOrWhiteSpace locPart then None else Some locPart

            Some
                { SchemaId = schemaId
                  Title = "Evaluate Demand Signal"
                  SubmitLabel = "Evaluate Signal"
                  Fields =
                    [ textField "Item" "Item ID" true itemInit "e.g. Drive-1TB"
                      textField "Location" "Location ID" true locInit "e.g. FrankfurtDC"
                      decimalField "Quantity" "Observed Signal Quantity" 0.0m 10.0m true None "Enter observed demand quantity..."
                      textField
                          "CorroboratingSources"
                          "Corroborating Sources (comma-separated)"
                          false
                          None
                          "e.g. SAP-ERP-EMEA, EDI-TITAN-CLOUD"
                      boolField "IsHighPriority" "High-Priority Item" false ] }

        | "forecast-initiate-cycle-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Initiate Forecast Cycle"
                  SubmitLabel = "Initiate Cycle"
                  Fields =
                    [ textField "PlanningScopeId" "Planning Scope ID" true scopeDefault "e.g. GlobalSupplyChain"
                      dateTimeField "HorizonStart" "Horizon Start (UTC)" true (Some todayUtc)
                      dateTimeField "HorizonEnd" "Horizon End (UTC)" true (Some(todayUtc.AddDays(30.0)))
                      textAreaField
                          "InitiationReason"
                          "Initiation Reason"
                          true
                          None
                          "Enter business reason for initiating this forecast cycle..." ] }

        | "forecast-select-champion-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Select Champion Forecast Model"
                  SubmitLabel = "Select Champion"
                  Fields =
                    [ selectField
                          "ChampionModelId"
                          "Champion Model"
                          [ "AutoSelect"; "HoltWinters"; "CrostonSba"; "LinearTrend"; "SES" ]
                          true
                          (Some "AutoSelect") ] }

        | "forecast-apply-override-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Apply Planner Forecast Override"
                  SubmitLabel = "Apply Override"
                  Fields =
                    [ textField "ItemId" "Item ID" true None "e.g. Drive-1TB"
                      textField "LocationId" "Location ID" true None "e.g. FrankfurtDC"
                      dateTimeField "BucketStart" "Forecast Bucket Start (UTC)" true (Some(todayUtc.AddDays(1.0)))
                      decimalField "NewValue" "Override Quantity" 0.0m 10.0m true None "Enter new forecast quantity..."
                      textAreaField
                          "Justification"
                          "Override Justification (min 10 chars)"
                          true
                          None
                          "Enter business justification for the manual forecast override..."
                      boolField "IsDemandManagerApproved" "Demand Manager Approved (>30% deviation)" false ] }

        | "demand-segmentation-override-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Override Planning Classification (ABC/XYZ)"
                  SubmitLabel = "Apply Classification Override"
                  Fields =
                    [ selectField
                          "NewClassification"
                          "Target Classification"
                          [ "A"; "B"; "C"; "X"; "Y"; "Z" ]
                          true
                          None
                      textAreaField
                          "Justification"
                          "Justification"
                          true
                          None
                          "Enter rationale for overriding classification..." ] }

        | "demand-classification-override-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Override Demand Behavior Classification"
                  SubmitLabel = "Apply Behavior Override"
                  Fields =
                    [ selectField
                          "NewClassification"
                          "Behavior Pattern"
                          [ "Continuous"; "Intermittent"; "Seasonal"; "Lumpy"; "Trend" ]
                          true
                          None
                      textAreaField
                          "Justification"
                          "Justification"
                          true
                          None
                          "Enter rationale for overriding statistical behavior class..." ] }

        | "demand-prioritization-override-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Override Planning Priority"
                  SubmitLabel = "Apply Priority Override"
                  Fields =
                    [ selectField
                          "NewPriority"
                          "Priority Level"
                          [ "Critical"; "High"; "Medium"; "Low" ]
                          true
                          None
                      textAreaField
                          "Justification"
                          "Justification"
                          true
                          None
                          "Enter executive or planner justification for priority override..." ] }

        | "demand-exception-evaluate-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Evaluate Demand Exception"
                  SubmitLabel = "Evaluate Exception"
                  Fields =
                    [ textField "ScopeId" "Planning Scope ID" true scopeDefault "e.g. GlobalSupplyChain"
                      selectField
                          "EntityType"
                          "Entity Type"
                          [ "ItemLocation"; "Item"; "Customer"; "PlanningScope" ]
                          true
                          (Some "ItemLocation")
                      textField "EntityId" "Entity ID" true targetOpt "e.g. Drive-1TB@FrankfurtDC"
                      selectField
                          "ExceptionType"
                          "Exception Type"
                          [ "ForecastBiasElevated"
                            "ForecastAccuracyDegraded"
                            "DataCompletenessGap"
                            "DemandBehaviorCritical"
                            "TrackingSignalDrift"
                            "NegativeForecastValueAdd" ]
                          true
                          (Some "TrackingSignalDrift")
                      textField "TriggeringMetric" "Triggering Metric" true (Some "TrackingSignal") "e.g. TrackingSignal or WAPE"
                      decimalField "MetricValue" "Observed Metric Value" -10000.0m 0.5m true None "Enter observed metric value..." ] }

        | "demand-explanation-establish-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Establish Demand Explanation"
                  SubmitLabel = "Establish Explanation"
                  Fields =
                    [ selectField
                          "ExplainedArtifactType"
                          "Artifact Type"
                          [ "ForecastPublication"
                            "DemandBehaviorAssessment"
                            "PlanningClassification"
                            "PlanningPriority"
                            "ForecastQualityAssessment"
                            "DemandException"
                            "DemandInterventionImpact" ]
                          true
                          (Some "ForecastPublication")
                      textField "ExplainedArtifactId" "Artifact ID" true targetOpt "Select or enter target artifact ID..."
                      textAreaField
                          "WhatIfAssumption"
                          "What-If Scenario Assumption (Optional)"
                          false
                          None
                          "Optional counterfactual assumption..." ] }

        | "demand-learning-record-form" ->
            Some
                { SchemaId = schemaId
                  Title = "Record Demand Learning Insight"
                  SubmitLabel = "Record Learning"
                  Fields =
                    [ textField "Scope" "Planning Scope" true scopeDefault "e.g. GlobalSupplyChain"
                      selectField
                          "LearningType"
                          "Learning Category"
                          [ "OverrideEffectiveness"
                            "ForecastBiasPattern"
                            "ModelPerformanceDegradation"
                            "ClassificationImpact"
                            "PolicyEffectiveness"
                            "PlannerBehavior"
                            "DemandBehaviourPattern"
                            "DataQualityIssue"
                            "RecurringExceptionPattern" ]
                          true
                          (Some "ForecastBiasPattern")
                      textAreaField
                          "LearningStatement"
                          "Learning Statement"
                          true
                          None
                          "Describe observed pattern and recommended policy/model improvement..."
                      decimalField "PatternConfidence" "Pattern Confidence (0.0-1.0)" 0.0m 0.05m true (Some 0.85m) ""
                      decimalField "InterventionConfidence" "Intervention Confidence (0.0-1.0)" 0.0m 0.05m true (Some 0.85m) "" ] }

        | "demand-intervention-assess-form" ->
            let itemInit = if String.IsNullOrWhiteSpace itemPart then None else Some itemPart
            let locInit = if String.IsNullOrWhiteSpace locPart then None else Some locPart

            Some
                { SchemaId = schemaId
                  Title = "Assess Commercial Intervention Impact"
                  SubmitLabel = "Assess Impact"
                  Fields =
                    [ textField
                          "InterventionReference"
                          "Scenario Adjustment Reference (SE-C-039)"
                          true
                          None
                          "e.g. ADJ-PROMO-Q4-DRIVE1TB"
                      textField "Item" "Item ID" true itemInit "e.g. Drive-1TB"
                      textField "Location" "Location ID" true locInit "e.g. FrankfurtDC"
                      selectField
                          "InterventionType"
                          "Intervention Type"
                          [ "Promotion"
                            "PriceChange"
                            "MarketingEvent"
                            "NewProductIntroduction"
                            "ChannelShift" ]
                          true
                          (Some "Promotion")
                      decimalField "InterventionMagnitude" "Magnitude (%)" -100.0m 5.0m true None "e.g. 25.0 for +25%"
                      dateTimeField "TemporalValidityStart" "Validity Start (UTC)" true (Some todayUtc)
                      dateTimeField "TemporalValidityEnd" "Validity End (UTC)" true (Some(todayUtc.AddDays(30.0)))
                      decimalField
                          "BaselineDemand"
                          "Baseline Demand (Optional override)"
                          0.0m
                          10.0m
                          false
                          None
                          "Leave blank to resolve from DemandPorts baseline" ] }

        | _ -> None
