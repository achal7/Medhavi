namespace Medhavi.Client.Components

open System
open System.Globalization
open Bolero
open Bolero.Html
open Radzen
open Radzen.Blazor
open Microsoft.AspNetCore.Components.Web
open Medhavi.Contracts.Demand

module DemandPoliciesDialog =

    type Model =
        { SelectedTab: int
          ServerCatalog: DemandPolicyCatalogDto
          DraftCatalog: DemandPolicyCatalogDto
          SelectedVersions: Map<string, int>
          DirtyPolicies: Set<string>
          ChangeNotes: Map<string, string>
          Errors: Map<string, string>
          SavingPolicyId: string option
          GlobalStatus: string option }

    type Msg =
        | SetSelectedTab of int
        | SelectPolicyVersion of policyId: string * version: int
        | UpdateChangeNote of policyId: string * note: string
        | UpdateDraft of policyId: string * apply: (DemandPolicyCatalogDto -> DemandPolicyCatalogDto)
        | SavePolicyRequested of policyId: string
        | RestoreHistoricalRequested of policyId: string * version: int
        | ResetPolicyRequested of policyId: string
        | PolicySaveSucceeded of policyId: string * DemandPolicyCatalogDto * message: string
        | PolicySaveFailed of policyId: string * errorMessage: string
        | CloseRequested

    type Output =
        | SavePolicy of policyId: string * SaveDemandPolicyReq
        | ResetPolicy of policyId: string
        | CloseModal

    let private syncVersions (catalog: DemandPolicyCatalogDto) : Map<string, int> =
        [ catalog.DataAcceptance.PolicyId, catalog.DataAcceptance.ActiveVersion
          catalog.Materiality.PolicyId, catalog.Materiality.ActiveVersion
          catalog.Cadence.PolicyId, catalog.Cadence.ActiveVersion
          catalog.DemandSensing.PolicyId, catalog.DemandSensing.ActiveVersion
          catalog.ForecastRefreshTrigger.PolicyId, catalog.ForecastRefreshTrigger.ActiveVersion
          catalog.ForecastModelGovernance.PolicyId, catalog.ForecastModelGovernance.ActiveVersion
          catalog.UnforecastableSeries.PolicyId, catalog.UnforecastableSeries.ActiveVersion
          catalog.ForecastPublicationGovernance.PolicyId, catalog.ForecastPublicationGovernance.ActiveVersion
          catalog.ForecastOverrideAuthorization.PolicyId, catalog.ForecastOverrideAuthorization.ActiveVersion
          catalog.ForecastModelParameters.PolicyId, catalog.ForecastModelParameters.ActiveVersion
          catalog.Segmentation.PolicyId, catalog.Segmentation.ActiveVersion
          catalog.SegmentationOverride.PolicyId, catalog.SegmentationOverride.ActiveVersion
          catalog.Classification.PolicyId, catalog.Classification.ActiveVersion
          catalog.ClassificationOverride.PolicyId, catalog.ClassificationOverride.ActiveVersion
          catalog.Prioritization.PolicyId, catalog.Prioritization.ActiveVersion
          catalog.PrioritizationOverride.PolicyId, catalog.PrioritizationOverride.ActiveVersion
          catalog.ForecastMeasurement.PolicyId, catalog.ForecastMeasurement.ActiveVersion
          catalog.DemandExceptionEvidence.PolicyId, catalog.DemandExceptionEvidence.ActiveVersion
          catalog.ExplanationGovernance.PolicyId, catalog.ExplanationGovernance.ActiveVersion
          catalog.LearningAnalysis.PolicyId, catalog.LearningAnalysis.ActiveVersion
          catalog.InterventionModelingGovernance.PolicyId, catalog.InterventionModelingGovernance.ActiveVersion ]
        |> Map.ofList

    let init (catalog: DemandPolicyCatalogDto) : Model =
        { SelectedTab = 0
          ServerCatalog = catalog
          DraftCatalog = catalog
          SelectedVersions = syncVersions catalog
          DirtyPolicies = Set.empty
          ChangeNotes = Map.empty
          Errors = Map.empty
          SavingPolicyId = None
          GlobalStatus = None }

    let private activeEntry (track: PolicyTrack<'T>) : PolicyVersionEntry<'T> =
        track.Versions
        |> List.tryFind (fun v -> v.Version = track.ActiveVersion)
        |> Option.orElseWith (fun () -> List.tryLast track.Versions)
        |> Option.get

    let private replaceActiveInTrack (newPolicy: 'T) (track: PolicyTrack<'T>) : PolicyTrack<'T> =
        let versions =
            track.Versions
            |> List.map (fun v -> if v.Version = track.ActiveVersion then { v with Policy = newPolicy } else v)

        { track with Versions = versions }

    let private buildPayloadForPolicy (policyId: string) (catalog: DemandPolicyCatalogDto) (versionOpt: int option) : DemandPolicyPayload option =
        let pick (track: PolicyTrack<'T>) =
            match versionOpt with
            | Some ver -> track.Versions |> List.find (fun e -> e.Version = ver) |> fun e -> e.Policy
            | None -> (activeEntry track).Policy

        match policyId with
        | "PO-D-001" -> Some(UpdateDataAcceptance(pick catalog.DataAcceptance))
        | "PO-D-011" -> Some(UpdateMateriality(pick catalog.Materiality))
        | "PO-D-012" -> Some(UpdateCadence(pick catalog.Cadence))
        | "PO-D-031" -> Some(UpdateDemandSensing(pick catalog.DemandSensing))
        | "PO-D-032" -> Some(UpdateForecastRefreshTrigger(pick catalog.ForecastRefreshTrigger))
        | "PO-D-017" -> Some(UpdateForecastModelGovernance(pick catalog.ForecastModelGovernance))
        | "PO-D-019" -> Some(UpdateUnforecastableSeries(pick catalog.UnforecastableSeries))
        | "PO-D-020" -> Some(UpdateForecastPublicationGovernance(pick catalog.ForecastPublicationGovernance))
        | "PO-D-022" -> Some(UpdateForecastOverrideAuthorization(pick catalog.ForecastOverrideAuthorization))
        | "PO-D-023" -> Some(UpdateForecastModelParameters(pick catalog.ForecastModelParameters))
        | "PO-D-035" -> Some(UpdateSegmentation(pick catalog.Segmentation))
        | "PO-D-036" -> Some(UpdateSegmentationOverride(pick catalog.SegmentationOverride))
        | "PO-D-037" -> Some(UpdateClassification(pick catalog.Classification))
        | "PO-D-038" -> Some(UpdateClassificationOverride(pick catalog.ClassificationOverride))
        | "PO-D-039" -> Some(UpdatePrioritization(pick catalog.Prioritization))
        | "PO-D-040" -> Some(UpdatePrioritizationOverride(pick catalog.PrioritizationOverride))
        | "PO-D-041" -> Some(UpdateForecastMeasurement(pick catalog.ForecastMeasurement))
        | "PO-D-044" -> Some(UpdateDemandExceptionEvidence(pick catalog.DemandExceptionEvidence))
        | "PO-D-047" -> Some(UpdateExplanationGovernance(pick catalog.ExplanationGovernance))
        | "PO-D-048" -> Some(UpdateLearningAnalysis(pick catalog.LearningAnalysis))
        | "PO-D-050" -> Some(UpdateInterventionModelingGovernance(pick catalog.InterventionModelingGovernance))
        | _ -> None

    let update (msg: Msg) (model: Model) : Model * Output option =
        match msg with
        | SetSelectedTab tab -> { model with SelectedTab = tab }, None

        | SelectPolicyVersion(policyId, version) ->
            { model with
                SelectedVersions = Map.add policyId version model.SelectedVersions
                Errors = Map.remove policyId model.Errors },
            None

        | UpdateChangeNote(policyId, note) ->
            { model with ChangeNotes = Map.add policyId note model.ChangeNotes }, None

        | UpdateDraft(policyId, apply) ->
            { model with
                DraftCatalog = apply model.DraftCatalog
                DirtyPolicies = Set.add policyId model.DirtyPolicies
                Errors = Map.remove policyId model.Errors },
            None

        | SavePolicyRequested policyId ->
            match buildPayloadForPolicy policyId model.DraftCatalog None with
            | Some payload ->
                let note =
                    Map.tryFind policyId model.ChangeNotes
                    |> Option.bind (fun s -> if String.IsNullOrWhiteSpace s then None else Some(s.Trim()))

                { model with
                    SavingPolicyId = Some policyId
                    Errors = Map.remove policyId model.Errors },
                Some(Output.SavePolicy(policyId, { Payload = payload; ChangeNote = note }))
            | None -> model, None

        | RestoreHistoricalRequested(policyId, version) ->
            match buildPayloadForPolicy policyId model.ServerCatalog (Some version) with
            | Some payload ->
                { model with
                    SavingPolicyId = Some policyId
                    Errors = Map.remove policyId model.Errors },
                Some(Output.SavePolicy(policyId, { Payload = payload; ChangeNote = Some $"Restored from v{version}" }))
            | None -> model, None

        | ResetPolicyRequested policyId ->
            { model with
                SavingPolicyId = Some policyId
                Errors = Map.remove policyId model.Errors },
            Some(Output.ResetPolicy policyId)

        | PolicySaveSucceeded(policyId, updatedCatalog, statusMsg) ->
            { model with
                ServerCatalog = updatedCatalog
                DraftCatalog = updatedCatalog
                SelectedVersions = syncVersions updatedCatalog
                DirtyPolicies = Set.remove policyId model.DirtyPolicies
                ChangeNotes = Map.remove policyId model.ChangeNotes
                Errors = Map.remove policyId model.Errors
                SavingPolicyId = None
                GlobalStatus = Some statusMsg },
            None

        | PolicySaveFailed(policyId, errorMessage) ->
            { model with
                Errors = Map.add policyId errorMessage model.Errors
                SavingPolicyId = None },
            None

        | CloseRequested -> model, Some Output.CloseModal

    // =========================================================================
    // Pure Reusable UI Field & Card Helpers
    // =========================================================================

    let private helpIcon (tooltipText: string) : Node =
        span {
            attr.``class`` "rzi"
            attr.title tooltipText
            attr.style
                "font-size: 16px; color: var(--rz-info, var(--rz-primary)); cursor: help; flex-shrink: 0; opacity: 0.85;"
            "help_outline"
        }

    let private fieldRow (label: string) (tooltipText: string) (editor: Node) : Node =
        div {
            attr.style
                "display: grid; grid-template-columns: minmax(190px, 1.35fr) minmax(130px, 1fr) 22px; align-items: center; gap: 0.65rem; padding: 0.35rem 0; border-bottom: 1px dashed rgba(128, 128, 128, 0.16);"

            span {
                attr.style "font-size: 12px; font-weight: 500; color: var(--rz-text-color);"
                label
            }

            div {
                attr.style "display: flex; align-items: center; width: 100%;"
                editor
            }

            helpIcon tooltipText
        }

    let private inputStyle (isReadOnly: bool) =
        if isReadOnly then
            "width: 100%; padding: 0.32rem 0.55rem; font-size: 12px; box-sizing: border-box; opacity: 0.7; background: rgba(128,128,128,0.08);"
        else
            "width: 100%; padding: 0.32rem 0.55rem; font-size: 12px; box-sizing: border-box;"

    let private intRow (label: string) (tooltipText: string) (isReadOnly: bool) (value: int) (onChange: int -> unit) : Node =
        fieldRow label tooltipText (
            input {
                attr.``class`` "rz-inputtext"
                attr.``type`` "number"
                attr.step "1"
                attr.disabled isReadOnly
                attr.style (inputStyle isReadOnly)
                attr.value (string value)
                on.change (fun e ->
                    match Int32.TryParse(string e.Value, NumberStyles.Integer, CultureInfo.InvariantCulture) with
                    | true, parsed -> onChange parsed
                    | false, _ -> ())
            }
        )

    let private decRow (label: string) (tooltipText: string) (isReadOnly: bool) (step: string) (value: decimal) (onChange: decimal -> unit) : Node =
        fieldRow label tooltipText (
            input {
                attr.``class`` "rz-inputtext"
                attr.``type`` "number"
                attr.step step
                attr.disabled isReadOnly
                attr.style (inputStyle isReadOnly)
                attr.value (value.ToString(CultureInfo.InvariantCulture))
                on.change (fun e ->
                    match Decimal.TryParse(string e.Value, NumberStyles.Any, CultureInfo.InvariantCulture) with
                    | true, parsed -> onChange parsed
                    | false, _ -> ())
            }
        )

    let private optDecRow (label: string) (tooltipText: string) (isReadOnly: bool) (value: decimal option) (onChange: decimal option -> unit) : Node =
        let textVal =
            match value with
            | Some d -> d.ToString(CultureInfo.InvariantCulture)
            | None -> ""

        fieldRow label tooltipText (
            input {
                attr.``class`` "rz-inputtext"
                attr.``type`` "number"
                attr.step "0.1"
                attr.placeholder "None (Not ratified)"
                attr.disabled isReadOnly
                attr.style (inputStyle isReadOnly)
                attr.value textVal
                on.change (fun e ->
                    let raw = string e.Value
                    if String.IsNullOrWhiteSpace raw then
                        onChange None
                    else
                        match Decimal.TryParse(raw, NumberStyles.Any, CultureInfo.InvariantCulture) with
                        | true, parsed -> onChange (Some parsed)
                        | false, _ -> ())
            }
        )

    let private floatRow (label: string) (tooltipText: string) (isReadOnly: bool) (step: string) (value: float) (onChange: float -> unit) : Node =
        fieldRow label tooltipText (
            input {
                attr.``class`` "rz-inputtext"
                attr.``type`` "number"
                attr.step step
                attr.disabled isReadOnly
                attr.style (inputStyle isReadOnly)
                attr.value (value.ToString(CultureInfo.InvariantCulture))
                on.change (fun e ->
                    match Double.TryParse(string e.Value, NumberStyles.Any, CultureInfo.InvariantCulture) with
                    | true, parsed -> onChange parsed
                    | false, _ -> ())
            }
        )

    let private textRow (label: string) (tooltipText: string) (isReadOnly: bool) (value: string) (onChange: string -> unit) : Node =
        fieldRow label tooltipText (
            input {
                attr.``class`` "rz-inputtext"
                attr.``type`` "text"
                attr.disabled isReadOnly
                attr.style (inputStyle isReadOnly)
                attr.value value
                on.change (fun e -> onChange (string e.Value))
            }
        )

    let private csvRow (label: string) (tooltipText: string) (isReadOnly: bool) (values: string list) (onChange: string list -> unit) : Node =
        textRow
            label
            tooltipText
            isReadOnly
            (String.concat ", " values)
            (fun raw ->
                let parsed =
                    raw.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun s -> s.Trim())
                    |> Array.filter (not << String.IsNullOrWhiteSpace)
                    |> Array.toList

                onChange parsed)

    let private boolRow (label: string) (tooltipText: string) (isReadOnly: bool) (value: bool) (onChange: bool -> unit) : Node =
        fieldRow label tooltipText (
            div {
                attr.style "display: flex; align-items: center; gap: 0.5rem;"

                comp<RadzenSwitch> {
                    "Value" => value
                    "Disabled" => isReadOnly
                    attr.callback "Change" (fun (v: bool) -> if not isReadOnly then onChange v)
                }

                span {
                    attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"
                    if value then "Enabled" else "Disabled"
                }
            }
        )

    let private dropdownRow (label: string) (tooltipText: string) (isReadOnly: bool) (choices: string list) (value: string) (onChange: string -> unit) : Node =
        fieldRow label tooltipText (
            comp<RadzenDropDown<string>> {
                "Data" => choices
                "Value" => value
                "Disabled" => isReadOnly
                "PopupStyle" => "z-index: 100008;"
                "Style" => "width: 100%; font-size: 12px;"
                attr.callback "Change" (fun (v: obj) -> if not isReadOnly then onChange (string v))
            }
        )

    let private policyCard
        (model: Model)
        (dispatch: Msg -> unit)
        (summary: string)
        (track: PolicyTrack<'T>)
        (draftTrack: PolicyTrack<'T>)
        (renderFields: bool -> 'T -> ('T -> unit) -> Node)
        (writeDraft: 'T -> DemandPolicyCatalogDto -> DemandPolicyCatalogDto)
        : Node =

        let pid = track.PolicyId
        let selectedVer = Map.tryFind pid model.SelectedVersions |> Option.defaultValue track.ActiveVersion
        let selectedEntry =
            track.Versions
            |> List.tryFind (fun v -> v.Version = selectedVer)
            |> Option.defaultWith (fun () -> activeEntry track)

        let isHistorical = selectedVer <> track.ActiveVersion
        let isDirty = Set.contains pid model.DirtyPolicies
        let isSaving = model.SavingPolicyId = Some pid
        let errorOpt = Map.tryFind pid model.Errors
        let changeNote = Map.tryFind pid model.ChangeNotes |> Option.defaultValue ""

        let displayedPolicy =
            if isHistorical then selectedEntry.Policy
            else (activeEntry draftTrack).Policy

        let updatePolicy (updated: 'T) =
            dispatch (UpdateDraft(pid, writeDraft updated))

        let versionLabels =
            track.Versions
            |> List.sortByDescending (fun v -> v.Version)
            |> List.map (fun v ->
                let tag = if v.Version = track.ActiveVersion then "Active" else "History"
                let noteStr = v.ChangeNote |> Option.map (fun n -> $" · {n}") |> Option.defaultValue ""
                let tsStr = v.UpdatedAt.ToLocalTime().ToString("MMM dd HH:mm")
                v.Version, $"v{v.Version} ({tag}) · {tsStr}{noteStr}")

        let currentVersionLabel =
            versionLabels
            |> List.tryFind (fun (v, _) -> v = selectedVer)
            |> Option.map snd
            |> Option.defaultValue $"v{selectedVer}"

        div {
            attr.style
                "border: 1px solid var(--rz-border-color); border-radius: 8px; padding: 0.9rem 1rem; background: var(--rz-base-background-color); display: flex; flex-direction: column; gap: 0.65rem;"

            // Card Header
            div {
                attr.style "display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 0.6rem; border-bottom: 1px solid var(--rz-border-color); padding-bottom: 0.55rem;"

                div {
                    attr.style "display: flex; flex-direction: column; gap: 2px;"

                    div {
                        attr.style "display: flex; align-items: center; gap: 0.5rem;"

                        span {
                            attr.style "font-size: 11px; font-weight: 700; padding: 2px 6px; border-radius: 4px; background: var(--rz-primary-lighter); color: var(--rz-primary);"
                            pid
                        }

                        span {
                            attr.style "font-size: 13px; font-weight: 700; color: var(--rz-text-color);"
                            track.Title
                        }

                        span {
                            attr.style
                                (if isHistorical then
                                    "font-size: 10px; font-weight: 700; padding: 2px 6px; border-radius: 4px; background: rgba(245, 158, 11, 0.16); color: #f59e0b;"
                                 else
                                    "font-size: 10px; font-weight: 700; padding: 2px 6px; border-radius: 4px; background: rgba(34, 197, 94, 0.16); color: #22c55e;")

                            if isHistorical then $"Historical v{selectedVer}" else $"Active v{track.ActiveVersion}"
                        }

                        if not isHistorical && isDirty then
                            span {
                                attr.style "font-size: 10px; font-weight: 700; padding: 2px 6px; border-radius: 4px; background: rgba(59, 130, 246, 0.18); color: #60a5fa;"
                                "Unsaved edits"
                            }
                    }

                    span {
                        attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"
                        summary
                    }
                }

                // Per-Policy Version Selector Dropdown
                div {
                    attr.style "display: flex; align-items: center; gap: 0.45rem;"

                    span {
                        attr.style "font-size: 11px; font-weight: 600; color: var(--rz-text-secondary-color);"
                        "Version:"
                    }

                    comp<RadzenDropDown<string>> {
                        "Data" => (versionLabels |> List.map snd)
                        "Value" => currentVersionLabel
                        "PopupStyle" => "z-index: 100008;"
                        "Style" => "min-width: 225px; font-size: 11px;"
                        attr.callback "Change" (fun (v: obj) ->
                            let chosen = string v
                            versionLabels
                            |> List.tryFind (fun (_, lbl) -> lbl = chosen)
                            |> Option.iter (fun (ver, _) -> dispatch (SelectPolicyVersion(pid, ver))))
                    }
                }
            }

            if isHistorical then
                div {
                    attr.style "font-size: 11px; padding: 0.45rem 0.65rem; border-radius: 6px; background: rgba(245, 158, 11, 0.10); border: 1px solid rgba(245, 158, 11, 0.35); color: var(--rz-text-color);"
                    $"Viewing historical snapshot v{selectedVer} (read-only). Active version in runtime is v{track.ActiveVersion}. Switch to v{track.ActiveVersion} to edit or restore v{selectedVer} as a new active version."
                }

            // Parameter Fields
            div {
                attr.style "display: flex; flex-direction: column;"
                renderFields isHistorical displayedPolicy updatePolicy
            }

            match errorOpt with
            | Some errMsg ->
                div {
                    attr.style "font-size: 11px; padding: 0.45rem 0.65rem; border-radius: 6px; background: rgba(239, 68, 68, 0.12); border: 1px solid rgba(239, 68, 68, 0.4); color: #f87171;"
                    errMsg
                }
            | None -> empty()

            // Card Footer Actions
            div {
                attr.style "display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 0.5rem; padding-top: 0.35rem;"

                if not isHistorical then
                    input {
                        attr.``class`` "rz-inputtext"
                        attr.``type`` "text"
                        attr.placeholder $"Optional change note for v{track.ActiveVersion + 1} (e.g. '7-day test window')"
                        attr.style "flex: 1; min-width: 220px; padding: 0.3rem 0.55rem; font-size: 11px;"
                        attr.value changeNote
                        on.change (fun e -> dispatch (UpdateChangeNote(pid, string e.Value)))
                    }
                else
                    div { attr.style "flex: 1;" }

                div {
                    attr.style "display: flex; align-items: center; gap: 0.5rem;"

                    if isHistorical then
                        comp<RadzenButton> {
                            "Text" => $"Restore v{selectedVer} as v{track.ActiveVersion + 1}"
                            "Icon" => "restore"
                            "ButtonStyle" => ButtonStyle.Warning
                            "Size" => ButtonSize.ExtraSmall
                            "Disabled" => isSaving
                            attr.callback "Click" (fun (_: MouseEventArgs) -> dispatch (RestoreHistoricalRequested(pid, selectedVer)))
                        }
                    else
                        comp<RadzenButton> {
                            "Text" => "Reset Default"
                            "Icon" => "restart_alt"
                            "ButtonStyle" => ButtonStyle.Light
                            "Size" => ButtonSize.ExtraSmall
                            "Disabled" => isSaving
                            attr.callback "Click" (fun (_: MouseEventArgs) -> dispatch (ResetPolicyRequested pid))
                        }

                        comp<RadzenButton> {
                            "Text" => (if isSaving then "Saving..." else $"Save & Activate v{track.ActiveVersion + 1}")
                            "Icon" => "save"
                            "ButtonStyle" => ButtonStyle.Primary
                            "Size" => ButtonSize.ExtraSmall
                            "Disabled" => isSaving
                            attr.callback "Click" (fun (_: MouseEventArgs) -> dispatch (SavePolicyRequested pid))
                        }
                }
            }
        }

    // =========================================================================
    // Tab Views (6 Capability Groups covering all 21 active Demand Policies)
    // =========================================================================

    let private renderUnderstandTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs observation acceptance, data latency, reliability threshold, and duplicate detection (CA-D-001 / DE-D-001)."
                model.ServerCatalog.DataAcceptance
                model.DraftCatalog.DataAcceptance
                (fun ro p setP ->
                    concat {
                        intRow "Max Data Latency (minutes)" "Maximum allowed minutes between business time and observation time before timeliness penalty (BR-D-201)." ro p.MaxDataLatencyMinutes (fun v -> setP { p with MaxDataLatencyMinutes = v })
                        decRow "Min Source Reliability (0..1)" "Minimum source reliability required for auto-acceptance (values below threshold route to Quarantine)." ro "0.01" p.MinSourceReliability (fun v -> setP { p with MinSourceReliability = v })
                        intRow "Duplicate Window (hours)" "Rolling window in hours checked for duplicate observations (BR-D-203)." ro p.DuplicateDetectionWindowHours (fun v -> setP { p with DuplicateDetectionWindowHours = v })
                        decRow "Completeness Weight" "Quality score weight for field completeness (sum of 4 weights must equal 1.00)." ro "0.05" p.CompletenessWeight (fun v -> setP { p with CompletenessWeight = v })
                        decRow "Timeliness Weight" "Quality score weight for timely arrival (sum of 4 weights must equal 1.00)." ro "0.05" p.TimelinessWeight (fun v -> setP { p with TimelinessWeight = v })
                        decRow "Source Reliability Weight" "Quality score weight for trusted source rating (sum of 4 weights must equal 1.00)." ro "0.05" p.SourceReliabilityWeight (fun v -> setP { p with SourceReliabilityWeight = v })
                        decRow "Consistency Weight" "Quality score weight for cross-signal consistency (sum of 4 weights must equal 1.00)." ro "0.05" p.ConsistencyWeight (fun v -> setP { p with ConsistencyWeight = v })
                    })
                (fun p c -> { c with DataAcceptance = replaceActiveInTrack p c.DataAcceptance })

            policyCard
                model
                dispatch
                "Governs materiality thresholds for publishing Demand Understanding, mandatory completeness, and the trailing health window (CA-D-001 / BA-D-001)."
                model.ServerCatalog.Materiality
                model.DraftCatalog.Materiality
                (fun ro p setP ->
                    concat {
                        intRow "Health Evaluation Window (days)" "Number of trailing days ending at the Picture demand horizon used to evaluate Demand Health daily completeness. Production default is 30; lower (e.g. 7) for compact test datasets." ro p.HealthEvaluationWindowDays (fun v -> setP { p with HealthEvaluationWindowDays = v })
                        decRow "Critical Completeness Threshold (0..1)" "Trailing daily coverage fraction below which Demand Health is marked Critical (25% band). Default: 0.50 (50%)." ro "0.05" p.CriticalCompletenessThreshold (fun v -> setP { p with CriticalCompletenessThreshold = v })
                        decRow "At-Risk Completeness Threshold (0..1)" "Trailing daily coverage fraction below which Demand Health is AtRisk (65% band); at or above is Healthy (95%). Default: 0.80 (80%)." ro "0.05" p.AtRiskCompletenessThreshold (fun v -> setP { p with AtRiskCompletenessThreshold = v })
                        decRow "Interpretation Completeness Threshold" "BR-D-205: Fraction [0..1] of mandatory interpretation dimensions that must be Known before publication (default 1.00 = all 4)." ro "0.05" p.InterpretationCompletenessThreshold (fun v -> setP { p with InterpretationCompletenessThreshold = v })
                        optDecRow "Continuity Magnitude Threshold (%)" "Optional percentage threshold governing Stable <-> Increasing/Declining transitions; leave empty when not ratified." ro p.ContinuityMagnitudeThresholdPercent (fun v -> setP { p with ContinuityMagnitudeThresholdPercent = v })
                    })
                (fun p c -> { c with Materiality = replaceActiveInTrack p c.Materiality })

            policyCard
                model
                dispatch
                "Governs maximum staleness interval between Demand Understanding publications even without material change (CA-D-001 / DE-D-002)."
                model.ServerCatalog.Cadence
                model.DraftCatalog.Cadence
                (fun ro p setP ->
                    concat {
                        floatRow "Max Publication Interval (hours)" "Maximum hours allowed between Published versions before Periodic Refresh allows publication without material change (default 24h)." ro "0.5" p.MaxPublicationIntervalHours (fun v -> setP { p with MaxPublicationIntervalHours = v })
                        floatRow "Staleness Warning Threshold (hours)" "Hours without publication after which the Demand Data Steward staleness warning applies (must be less than Max Interval; default 12h)." ro "0.5" p.StalenessWarningThresholdHours (fun v -> setP { p with StalenessWarningThresholdHours = v })
                    })
                (fun p c -> { c with Cadence = replaceActiveInTrack p c.Cadence })
        }

    let private renderSenseTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs sigma deviation thresholds and signal corroboration in Demand Sensing (CA-D-003 / DE-D-006)."
                model.ServerCatalog.DemandSensing
                model.DraftCatalog.DemandSensing
                (fun ro p setP ->
                    concat {
                        decRow "Noise Threshold (sigma)" "Deviations at or below this Z-score are ignored as normal demand noise." ro "0.1" p.NoiseThreshold (fun v -> setP { p with NoiseThreshold = v })
                        decRow "Significant Threshold (sigma)" "Deviation Z-score that transitions assessment to Significant (must exceed NoiseThreshold)." ro "0.1" p.SignificantThreshold (fun v -> setP { p with SignificantThreshold = v })
                        decRow "Critical Threshold (sigma)" "Deviation Z-score that escalates assessment to Critical (must exceed SignificantThreshold)." ro "0.1" p.CriticalThreshold (fun v -> setP { p with CriticalThreshold = v })
                        decRow "High-Priority Significant Threshold" "Stricter Z-score sensitivity used for high-priority items." ro "0.1" p.HighPrioritySignificantThreshold (fun v -> setP { p with HighPrioritySignificantThreshold = v })
                        intRow "Corroboration Minimum (signals)" "Minimum independent signals required to corroborate sustained behavioral shift." ro p.CorroborationMinimum (fun v -> setP { p with CorroborationMinimum = v })
                    })
                (fun p c -> { c with DemandSensing = replaceActiveInTrack p c.DemandSensing })

            policyCard
                model
                dispatch
                "Governs when Critical demand behavior triggers an out-of-cycle forecast refresh evaluation (CA-D-003 / DE-D-007)."
                model.ServerCatalog.ForecastRefreshTrigger
                model.DraftCatalog.ForecastRefreshTrigger
                (fun ro p setP ->
                    concat {
                        intRow "Forecast Freshness Threshold (hours)" "Minimum forecast age in hours before an out-of-cycle refresh can be triggered." ro p.ForecastFreshnessThresholdHours (fun v -> setP { p with ForecastFreshnessThresholdHours = v })
                        decRow "Min Expected WAPE Improvement" "Minimum expected WAPE reduction (e.g. 0.02 = 2%) required to justify refreshing early." ro "0.01" p.MinExpectedAccuracyImprovementWape (fun v -> setP { p with MinExpectedAccuracyImprovementWape = v })
                    })
                (fun p c -> { c with ForecastRefreshTrigger = replaceActiveInTrack p c.ForecastRefreshTrigger })
        }

    let private renderForecastTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs challenger-vs-champion statistical model promotion in Forecast Demand (CA-D-002)."
                model.ServerCatalog.ForecastModelGovernance
                model.DraftCatalog.ForecastModelGovernance
                (fun ro p setP ->
                    concat {
                        decRow "Min WAPE Improvement (%)" "Minimum percentage WAPE improvement required for a challenger model to replace the champion." ro "0.25" p.MinWapeImprovementPercentage (fun v -> setP { p with MinWapeImprovementPercentage = v })
                        intRow "Min Evaluation Periods" "Minimum historical evaluation buckets required to score candidate models." ro p.MinEvaluationPeriods (fun v -> setP { p with MinEvaluationPeriods = v })
                        csvRow "Allowed Champion Models" "Comma-separated list of permitted forecasting models (e.g. HoltWinters, CrostonSba, LinearTrend, SES, AutoSelect)." ro p.AllowedChampionModels (fun v -> setP { p with AllowedChampionModels = v })
                    })
                (fun p c -> { c with ForecastModelGovernance = replaceActiveInTrack p c.ForecastModelGovernance })

            policyCard
                model
                dispatch
                "Governs unforecastable series thresholds and governed fallback forecasting methods (CA-D-002 / DE-D-003)."
                model.ServerCatalog.UnforecastableSeries
                model.DraftCatalog.UnforecastableSeries
                (fun ro p setP ->
                    concat {
                        intRow "Min Historical Periods" "Minimum non-empty demand history periods required for statistical forecasting (BR-D-206)." ro p.MinHistoricalPeriods (fun v -> setP { p with MinHistoricalPeriods = v })
                        decRow "Max Sparsity Zero (%)" "Maximum allowed percentage of zero-demand periods before falling back to heuristic method." ro "1.0" p.MaxSparsityZeroPercentage (fun v -> setP { p with MaxSparsityZeroPercentage = v })
                        dropdownRow "Default Fallback Method" "Method applied when a series is declared Unforecastable." ro [ "SimpleMovingAverage"; "LastYearSamePeriod"; "ZeroDemand" ] p.DefaultFallbackMethod (fun v -> setP { p with DefaultFallbackMethod = v })
                    })
                (fun p c -> { c with UnforecastableSeries = replaceActiveInTrack p c.UnforecastableSeries })

            policyCard
                model
                dispatch
                "Governs forecast cycle completeness and minimum confidence before authoritative publication (CA-D-002)."
                model.ServerCatalog.ForecastPublicationGovernance
                model.DraftCatalog.ForecastPublicationGovernance
                (fun ro p setP ->
                    concat {
                        decRow "Min Completeness (%)" "Minimum series coverage percentage [0..100] needed to publish the forecast." ro "1.0" p.MinCompletenessPercentage (fun v -> setP { p with MinCompletenessPercentage = v })
                        decRow "Min Overall Confidence (0..1)" "Minimum aggregate forecast confidence index [0..1] for publication." ro "0.05" p.MinOverallConfidenceIndex (fun v -> setP { p with MinOverallConfidenceIndex = v })
                    })
                (fun p c -> { c with ForecastPublicationGovernance = replaceActiveInTrack p c.ForecastPublicationGovernance })

            policyCard
                model
                dispatch
                "Governs manual planner override limits, justification length, and critical escalation alerts (CA-D-002 / DE-D-005)."
                model.ServerCatalog.ForecastOverrideAuthorization
                model.DraftCatalog.ForecastOverrideAuthorization
                (fun ro p setP ->
                    concat {
                        decRow "Max Planner Deviation (%)" "Maximum deviation percentage permitted without Demand Manager approval (BR-D-209)." ro "1.0" p.MaxPlannerDeviationPercentage (fun v -> setP { p with MaxPlannerDeviationPercentage = v })
                        decRow "Critical Deviation Threshold (%)" "Deviation threshold that triggers critical notification BN-D-013 (>= MaxPlannerDeviationPercentage)." ro "1.0" p.CriticalDeviationThresholdPercentage (fun v -> setP { p with CriticalDeviationThresholdPercentage = v })
                        intRow "Min Justification Length" "Minimum characters required for override business justification (BR-D-208)." ro p.MinJustificationLength (fun v -> setP { p with MinJustificationLength = v })
                    })
                (fun p c -> { c with ForecastOverrideAuthorization = replaceActiveInTrack p c.ForecastOverrideAuthorization })

            policyCard
                model
                dispatch
                "Governs smoothing coefficients, season length, and prediction interval confidence (CA-D-002)."
                model.ServerCatalog.ForecastModelParameters
                model.DraftCatalog.ForecastModelParameters
                (fun ro p setP ->
                    concat {
                        decRow "SES Alpha (0..1]" "Simple Exponential Smoothing level smoothing factor." ro "0.05" p.SesAlpha (fun v -> setP { p with SesAlpha = v })
                        decRow "Holt-Winters Alpha (0..1]" "Level smoothing parameter for Holt-Winters triple exponential smoothing." ro "0.05" p.HoltWintersAlpha (fun v -> setP { p with HoltWintersAlpha = v })
                        decRow "Holt-Winters Beta [0..1]" "Trend smoothing parameter for Holt-Winters." ro "0.05" p.HoltWintersBeta (fun v -> setP { p with HoltWintersBeta = v })
                        decRow "Holt-Winters Gamma [0..1]" "Seasonal smoothing parameter for Holt-Winters." ro "0.05" p.HoltWintersGamma (fun v -> setP { p with HoltWintersGamma = v })
                        intRow "Default Season Length" "Default seasonal cycle period count (e.g. 4 quarters or 7 days)." ro p.DefaultSeasonLength (fun v -> setP { p with DefaultSeasonLength = v })
                        decRow "Prediction Interval Confidence" "Target confidence probability (0..1), e.g. 0.95 for 95% bounds." ro "0.01" p.PredictionIntervalConfidence (fun v -> setP { p with PredictionIntervalConfidence = v })
                        decRow "Default Z-Score" "Gaussian multiplier matching prediction interval (e.g. 1.96 for 95%)." ro "0.01" p.DefaultZScore (fun v -> setP { p with DefaultZScore = v })
                    })
                (fun p c -> { c with ForecastModelParameters = replaceActiveInTrack p c.ForecastModelParameters })
        }

    let private renderSegmentAndClassifyTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs ABC cumulative revenue Pareto cutoffs and XYZ variability CV thresholds (CA-D-004 / DE-D-008)."
                model.ServerCatalog.Segmentation
                model.DraftCatalog.Segmentation
                (fun ro p setP ->
                    concat {
                        decRow "ABC Class A Cutoff (%)" "Cumulative value share up to this % assigns Class A (must be < ClassB)." ro "1.0" p.AbcClassACutoff (fun v -> setP { p with AbcClassACutoff = v })
                        decRow "ABC Class B Cutoff (%)" "Cumulative value share between Class A and Class B assigns Class B; above is Class C." ro "1.0" p.AbcClassBCutoff (fun v -> setP { p with AbcClassBCutoff = v })
                        decRow "XYZ Class X Cutoff (CV)" "Coefficient of variation <= cutoff assigns steady Class X (must be < ClassY)." ro "0.05" p.XyzClassXCutoff (fun v -> setP { p with XyzClassXCutoff = v })
                        decRow "XYZ Class Y Cutoff (CV)" "CV between X and Y assigns moderate Class Y; above is erratic Class Z." ro "0.05" p.XyzClassYCutoff (fun v -> setP { p with XyzClassYCutoff = v })
                        intRow "Minimum History Periods" "Minimum periods of history before ABC-XYZ classification runs cleanly." ro p.MinimumHistoryPeriods (fun v -> setP { p with MinimumHistoryPeriods = v })
                    })
                (fun p c -> { c with Segmentation = replaceActiveInTrack p c.Segmentation })

            policyCard
                model
                dispatch
                "Governs manual planner overrides of ABC-XYZ segmentation assignments (CA-D-004)."
                model.ServerCatalog.SegmentationOverride
                model.DraftCatalog.SegmentationOverride
                (fun ro p setP ->
                    concat {
                        boolRow "Require Justification" "When enabled, segmentation overrides must provide an explicit written rationale." ro p.RequireJustification (fun v -> setP { p with RequireJustification = v })
                        intRow "Min Justification Length" "Minimum character length required when justification is enforced." ro p.MinimumJustificationLength (fun v -> setP { p with MinimumJustificationLength = v })
                    })
                (fun p c -> { c with SegmentationOverride = replaceActiveInTrack p c.SegmentationOverride })

            policyCard
                model
                dispatch
                "Governs statistical pattern classification (Continuous, Intermittent, Lumpy, Seasonal, Trend) via ADI and CV² (CA-D-005 / DE-D-009)."
                model.ServerCatalog.Classification
                model.DraftCatalog.Classification
                (fun ro p setP ->
                    concat {
                        decRow "Intermittent ADI Threshold" "Average Demand Interval above which demand is Intermittent/Lumpy (standard Syntetos-Boylan = 1.34)." ro "0.02" p.IntermittentAdiThreshold (fun v -> setP { p with IntermittentAdiThreshold = v })
                        decRow "Lumpy CV² Threshold" "Squared coefficient of variation above which demand is Lumpy/Erratic (standard = 0.49)." ro "0.01" p.LumpyCv2Threshold (fun v -> setP { p with LumpyCv2Threshold = v })
                        intRow "Seasonal Autocorrelation Lag" "Lag interval (periods) inspected for recurring seasonality." ro p.SeasonalAutocorrelationLag (fun v -> setP { p with SeasonalAutocorrelationLag = v })
                        decRow "Seasonal Autocorrelation Min" "Autocorrelation threshold (0..1] above which series is classified Seasonal." ro "0.05" p.SeasonalAutocorrelationThreshold (fun v -> setP { p with SeasonalAutocorrelationThreshold = v })
                        decRow "Trend p-Value Threshold" "Statistical significance ceiling (0..1] to classify significant linear trend." ro "0.01" p.TrendPValueThreshold (fun v -> setP { p with TrendPValueThreshold = v })
                        intRow "Min History Data Points" "Minimum observations needed before full statistical behavior classification (else Unclassified)." ro p.MinimumHistoryDataPoints (fun v -> setP { p with MinimumHistoryDataPoints = v })
                    })
                (fun p c -> { c with Classification = replaceActiveInTrack p c.Classification })

            policyCard
                model
                dispatch
                "Governs manual overrides of statistical demand behavior classification (CA-D-005)."
                model.ServerCatalog.ClassificationOverride
                model.DraftCatalog.ClassificationOverride
                (fun ro p setP ->
                    concat {
                        boolRow "Allow Planner Override" "Allows planners to manually override computed statistical pattern classes." ro p.AllowPlannerOverride (fun v -> setP { p with AllowPlannerOverride = v })
                        boolRow "Require Justification" "Requires a documented justification for behavior classification overrides." ro p.RequireJustification (fun v -> setP { p with RequireJustification = v })
                        intRow "Audit Retention (days)" "Minimum retention days for behavior classification override audit logs." ro p.AuditRetentionDays (fun v -> setP { p with AuditRetentionDays = v })
                    })
                (fun p c -> { c with ClassificationOverride = replaceActiveInTrack p c.ClassificationOverride })
        }

    let private renderPrioritizeTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs multi-factor priority scoring weights and Critical/High/Medium/Low tier cutoffs (CA-D-006 / DE-D-010)."
                model.ServerCatalog.Prioritization
                model.DraftCatalog.Prioritization
                (fun ro p setP ->
                    concat {
                        decRow "Revenue Weight" "Weight of revenue contribution in priority score (4 weights must sum to 1.00)." ro "0.05" p.RevenueWeight (fun v -> setP { p with RevenueWeight = v })
                        decRow "Strategy Weight" "Weight of strategic importance in priority score (4 weights must sum to 1.00)." ro "0.05" p.StrategyWeight (fun v -> setP { p with StrategyWeight = v })
                        decRow "Risk Weight" "Weight of supply/demand risk exposure in priority score (4 weights must sum to 1.00)." ro "0.05" p.RiskWeight (fun v -> setP { p with RiskWeight = v })
                        decRow "Contractual Weight" "Weight of contractual penalty/SLA obligation in priority score (4 weights must sum to 1.00)." ro "0.05" p.ContractualWeight (fun v -> setP { p with ContractualWeight = v })
                        decRow "Critical Score Cutoff" "Weighted score >= cutoff receives Critical priority." ro "1.0" p.CriticalThreshold (fun v -> setP { p with CriticalThreshold = v })
                        decRow "High Score Cutoff" "Weighted score >= cutoff (below Critical) receives High priority." ro "1.0" p.HighThreshold (fun v -> setP { p with HighThreshold = v })
                        decRow "Medium Score Cutoff" "Weighted score >= cutoff (below High) receives Medium priority." ro "1.0" p.MediumThreshold (fun v -> setP { p with MediumThreshold = v })
                        decRow "Low Score Floor" "Floor threshold for Low priority tier (<= Medium)." ro "1.0" p.LowThreshold (fun v -> setP { p with LowThreshold = v })
                        decRow "Max Revenue Baseline" "Reference revenue scaling denominator used to normalize currency contribution." ro "100000" p.MaxRevenueBaseline (fun v -> setP { p with MaxRevenueBaseline = v })
                    })
                (fun p c -> { c with Prioritization = replaceActiveInTrack p c.Prioritization })

            policyCard
                model
                dispatch
                "Governs manual overrides of planning priority tier assignments (CA-D-006)."
                model.ServerCatalog.PrioritizationOverride
                model.DraftCatalog.PrioritizationOverride
                (fun ro p setP ->
                    concat {
                        boolRow "Allow Planner Override" "Allows planners to override calculated priority tiers." ro p.AllowPlannerOverride (fun v -> setP { p with AllowPlannerOverride = v })
                        boolRow "Require Justification" "Mandates explicit reason text when overriding planning priority." ro p.RequireJustification (fun v -> setP { p with RequireJustification = v })
                        intRow "Audit Retention (days)" "Minimum retention days for priority override audit trail." ro p.AuditRetentionDays (fun v -> setP { p with AuditRetentionDays = v })
                    })
                (fun p c -> { c with PrioritizationOverride = replaceActiveInTrack p c.PrioritizationOverride })
        }

    let private renderQualityAndAdvancedTab (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style "display: flex; flex-direction: column; gap: 1rem; padding-top: 0.75rem;"

            policyCard
                model
                dispatch
                "Governs forecast accuracy bands (WAPE, Bias, Accuracy), Tracking Signal limit, and quality publication thresholds (CA-D-007)."
                model.ServerCatalog.ForecastMeasurement
                model.DraftCatalog.ForecastMeasurement
                (fun ro p setP ->
                    concat {
                        decRow "WAPE Excellent / Good / Warning" "Maximum WAPE (%) for Excellent tier (<= Good <= Warning)." ro "1.0" p.WapeExcellentThreshold (fun v -> setP { p with WapeExcellentThreshold = v })
                        decRow "WAPE Good Max (%)" "Maximum WAPE (%) for Good quality band." ro "1.0" p.WapeGoodThreshold (fun v -> setP { p with WapeGoodThreshold = v })
                        decRow "WAPE Warning Max (%)" "Maximum WAPE (%) before Entering Poor quality state." ro "1.0" p.WapeWarningThreshold (fun v -> setP { p with WapeWarningThreshold = v })
                        decRow "Bias Excellent Max (%)" "Maximum |Bias| (%) for Excellent band." ro "0.5" p.BiasExcellentThreshold (fun v -> setP { p with BiasExcellentThreshold = v })
                        decRow "Bias Good Max (%)" "Maximum |Bias| (%) for Good band." ro "0.5" p.BiasGoodThreshold (fun v -> setP { p with BiasGoodThreshold = v })
                        decRow "Bias Warning Max (%)" "Maximum |Bias| (%) for Adequate band." ro "0.5" p.BiasWarningThreshold (fun v -> setP { p with BiasWarningThreshold = v })
                        decRow "Accuracy Excellent Min (%)" "Minimum Forecast Accuracy (%) for Excellent (100 >= Excellent >= Good >= Warning)." ro "1.0" p.AccuracyExcellentThreshold (fun v -> setP { p with AccuracyExcellentThreshold = v })
                        decRow "Accuracy Good Min (%)" "Minimum Forecast Accuracy (%) for Good band." ro "1.0" p.AccuracyGoodThreshold (fun v -> setP { p with AccuracyGoodThreshold = v })
                        decRow "Accuracy Warning Min (%)" "Minimum Forecast Accuracy (%) for Adequate band." ro "1.0" p.AccuracyWarningThreshold (fun v -> setP { p with AccuracyWarningThreshold = v })
                        decRow "Tracking Signal Control Limit" "Absolute |TS| limit signaling out-of-control forecast bias drift (standard = 4.0)." ro "0.2" p.TrackingSignalLimit (fun v -> setP { p with TrackingSignalLimit = v })
                        decRow "Min Completeness (%)" "Minimum percentage of actuals periods required for authoritative quality assessment." ro "1.0" p.MinCompletenessThreshold (fun v -> setP { p with MinCompletenessThreshold = v })
                        decRow "Min Evaluation Period (days)" "Minimum evaluation window duration in days." ro "1.0" p.MinEvaluationPeriodDays (fun v -> setP { p with MinEvaluationPeriodDays = v })
                    })
                (fun p c -> { c with ForecastMeasurement = replaceActiveInTrack p c.ForecastMeasurement })

            policyCard
                model
                dispatch
                "Governs exception severity thresholds (Bias, WAPE, Completeness, Tracking Signal, Negative FVA) and recovery hysteresis (CA-D-008)."
                model.ServerCatalog.DemandExceptionEvidence
                model.DraftCatalog.DemandExceptionEvidence
                (fun ro p setP ->
                    concat {
                        decRow "Bias Critical / High / Medium (%)" "Critical |Bias| % threshold (>= High >= Medium)." ro "1.0" p.ForecastBiasCriticalThreshold (fun v -> setP { p with ForecastBiasCriticalThreshold = v })
                        decRow "Bias High Threshold (%)" "High severity |Bias| % threshold." ro "1.0" p.ForecastBiasHighThreshold (fun v -> setP { p with ForecastBiasHighThreshold = v })
                        decRow "Bias Medium Threshold (%)" "Medium severity |Bias| % threshold." ro "1.0" p.ForecastBiasMediumThreshold (fun v -> setP { p with ForecastBiasMediumThreshold = v })
                        decRow "WAPE Critical Threshold (%)" "Critical WAPE % threshold (>= High >= Medium)." ro "1.0" p.WapeCriticalThreshold (fun v -> setP { p with WapeCriticalThreshold = v })
                        decRow "WAPE High Threshold (%)" "High severity WAPE % threshold." ro "1.0" p.WapeHighThreshold (fun v -> setP { p with WapeHighThreshold = v })
                        decRow "WAPE Medium Threshold (%)" "Medium severity WAPE % threshold." ro "1.0" p.WapeMediumThreshold (fun v -> setP { p with WapeMediumThreshold = v })
                        decRow "Completeness Critical Min (%)" "Completeness % below which exception severity is Critical (<= High <= Medium)." ro "1.0" p.CompletenessCriticalThreshold (fun v -> setP { p with CompletenessCriticalThreshold = v })
                        decRow "Completeness High Min (%)" "Completeness % below which exception severity is High." ro "1.0" p.CompletenessHighThreshold (fun v -> setP { p with CompletenessHighThreshold = v })
                        decRow "Completeness Medium Min (%)" "Completeness % below which exception severity is Medium." ro "1.0" p.CompletenessMediumThreshold (fun v -> setP { p with CompletenessMediumThreshold = v })
                        decRow "Tracking Signal Critical Limit" "|TS| limit triggering Critical exception (>= High Limit)." ro "0.2" p.TrackingSignalCriticalLimit (fun v -> setP { p with TrackingSignalCriticalLimit = v })
                        decRow "Tracking Signal High Limit" "|TS| limit triggering High exception." ro "0.2" p.TrackingSignalHighLimit (fun v -> setP { p with TrackingSignalHighLimit = v })
                        decRow "Negative FVA Critical (% pts)" "Critical negative Forecast Value Add threshold (e.g. -15.0)." ro "0.5" p.NegativeFvaCriticalThreshold (fun v -> setP { p with NegativeFvaCriticalThreshold = v })
                        decRow "Negative FVA High (% pts)" "High negative Forecast Value Add threshold (e.g. -5.0)." ro "0.5" p.NegativeFvaHighThreshold (fun v -> setP { p with NegativeFvaHighThreshold = v })
                        decRow "Hysteresis Recovery Factor (0..1]" "Fraction of warning threshold that must be recovered before resolving active exceptions (e.g. 0.80 = 80%)." ro "0.05" p.HysteresisRecoveryFactor (fun v -> setP { p with HysteresisRecoveryFactor = v })
                    })
                (fun p c -> { c with DemandExceptionEvidence = replaceActiveInTrack p c.DemandExceptionEvidence })

            policyCard
                model
                dispatch
                "Governs causal explanation completeness, structured reasoning graphs, factor waterfalls, and PROV-O JSON-LD audit rendering (CA-D-009)."
                model.ServerCatalog.ExplanationGovernance
                model.DraftCatalog.ExplanationGovernance
                (fun ro p setP ->
                    concat {
                        decRow "Min Explanation Completeness (%)" "Minimum fraction [0..100] of required causal evidence needed for explanation completeness." ro "1.0" p.MinimumCompletenessThreshold (fun v -> setP { p with MinimumCompletenessThreshold = v })
                        boolRow "Structured Reasoning Graph" "Mandates canonical structured reasoning graph in explanations." ro p.RequireStructuredReasoningGraph (fun v -> setP { p with RequireStructuredReasoningGraph = v })
                        boolRow "Multi-Level Renderings" "Mandates Planner, Waterfall, Audit, and AI views." ro p.RequireMultiLevelRenderings (fun v -> setP { p with RequireMultiLevelRenderings = v })
                        boolRow "Factor Waterfall Attribution" "Mandates quantitative attribution waterfall in explanations." ro p.RequireFactorWaterfall (fun v -> setP { p with RequireFactorWaterfall = v })
                        boolRow "AI Consumable JSON-LD (PROV-O)" "Mandates machine-readable W3C PROV-O JSON-LD provenance output." ro p.RequireAiConsumableJsonLd (fun v -> setP { p with RequireAiConsumableJsonLd = v })
                        textRow "Default Template Version" "Template version tag stamped into established demand explanations." ro p.DefaultTemplateVersion (fun v -> setP { p with DefaultTemplateVersion = v })
                    })
                (fun p c -> { c with ExplanationGovernance = replaceActiveInTrack p c.ExplanationGovernance })

            policyCard
                model
                dispatch
                "Governs closed-loop demand learning thresholds, sample sizes, statistical significance, and confidence tiers (CA-D-010)."
                model.ServerCatalog.LearningAnalysis
                model.DraftCatalog.LearningAnalysis
                (fun ro p setP ->
                    concat {
                        intRow "Min Recurrence Periods" "Minimum repeated occurrences needed to establish a recurring learning insight." ro p.MinRecurrencePeriods (fun v -> setP { p with MinRecurrencePeriods = v })
                        intRow "Min Sample Size" "Minimum historical samples required for statistical learning inference." ro p.MinSampleSize (fun v -> setP { p with MinSampleSize = v })
                        decRow "Pattern Confidence High" "Confidence score [0..1] required for High pattern learning confidence (> Medium)." ro "0.05" p.PatternConfidenceHigh (fun v -> setP { p with PatternConfidenceHigh = v })
                        decRow "Pattern Confidence Medium" "Minimum confidence score [0..1] for Medium pattern confidence." ro "0.05" p.PatternConfidenceMedium (fun v -> setP { p with PatternConfidenceMedium = v })
                        decRow "Intervention Confidence High" "Confidence score [0..1] for High intervention learning confidence (> Medium)." ro "0.05" p.InterventionConfidenceHigh (fun v -> setP { p with InterventionConfidenceHigh = v })
                        decRow "Intervention Confidence Medium" "Minimum confidence score [0..1] for Medium intervention confidence." ro "0.05" p.InterventionConfidenceMedium (fun v -> setP { p with InterventionConfidenceMedium = v })
                        decRow "Statistical Significance (p)" "Maximum p-value threshold (0..1] considered statistically significant." ro "0.01" p.StatisticalSignificanceThreshold (fun v -> setP { p with StatisticalSignificanceThreshold = v })
                        decRow "Degradation Trend Min Slope" "Minimum degradation slope triggering a bias/accuracy degradation insight." ro "0.01" p.TrendMinSlopeForDegradation (fun v -> setP { p with TrendMinSlopeForDegradation = v })
                        decRow "Max Override Negative FVA Ratio" "Threshold ratio of value-destroying planner overrides triggering learning alert." ro "0.05" p.MaxOverrideNegativeFvaRatio (fun v -> setP { p with MaxOverrideNegativeFvaRatio = v })
                        decRow "Min Accuracy Lift for Reclass" "Minimum forecast accuracy lift (%) to recommend segment/pattern reclassification." ro "0.25" p.MinAccuracyLiftForClassification (fun v -> setP { p with MinAccuracyLiftForClassification = v })
                        intRow "Max Recurrent Exception Count" "Exception recurrence ceiling before generating systemic learning recommendation." ro p.MaxRecurrentExceptionCount (fun v -> setP { p with MaxRecurrentExceptionCount = v })
                    })
                (fun p c -> { c with LearningAnalysis = replaceActiveInTrack p c.LearningAnalysis })

            policyCard
                model
                dispatch
                "Governs intervention modeling approach preference, confidence gate, temporal bounds, and elasticity priors (CA-D-011)."
                model.ServerCatalog.InterventionModelingGovernance
                model.DraftCatalog.InterventionModelingGovernance
                (fun ro p setP ->
                    concat {
                        decRow "Publication Confidence Threshold" "Minimum lift confidence [0..1] required to publish an intervention impact." ro "0.05" p.PublicationConfidenceThreshold (fun v -> setP { p with PublicationConfidenceThreshold = v })
                        intRow "Min Historical Elasticity Periods" "Minimum price/volume history pairs required for HistoricalElasticity regression." ro p.MinHistoricalPeriodsForElasticity (fun v -> setP { p with MinHistoricalPeriodsForElasticity = v })
                        csvRow "Modeling Approach Order" "Ordered fallback methods (e.g. HistoricalElasticity, AnalogBased, ExpertJudgment)." ro p.ModelingApproachPreferenceOrder (fun v -> setP { p with ModelingApproachPreferenceOrder = v })
                        intRow "Max Temporal Validity (days)" "Maximum permitted validity span (days) for an intervention impact window." ro p.MaxTemporalValidityDays (fun v -> setP { p with MaxTemporalValidityDays = v })
                        decRow "Default Price Elasticity" "Default price elasticity coefficient used in judgment fallback (typically negative, e.g. -1.5)." ro "0.1" p.DefaultPriceElasticity (fun v -> setP { p with DefaultPriceElasticity = v })
                        decRow "Default Promotion Lift Multiplier" "Default promotional lift multiplier when empirical history is unavailable (e.g. 1.35)." ro "0.05" p.DefaultPromotionLiftMultiplier (fun v -> setP { p with DefaultPromotionLiftMultiplier = v })
                    })
                (fun p c -> { c with InterventionModelingGovernance = replaceActiveInTrack p c.InterventionModelingGovernance })
        }

    let view (model: Model) (dispatch: Msg -> unit) : Node =
        div {
            attr.style
                """
                position: fixed;
                top: 0;
                left: 0;
                width: 100vw;
                height: 100vh;
                background: rgba(0, 0, 0, 0.65);
                backdrop-filter: blur(4px);
                display: flex;
                align-items: center;
                justify-content: center;
                z-index: 100001;
                """

            div {
                attr.style
                    """
                    background: var(--rz-base-background-color);
                    border: 1px solid var(--rz-border-color);
                    border-radius: 12px;
                    box-shadow: 0 20px 48px rgba(0, 0, 0, 0.45);
                    width: 980px;
                    max-width: 96vw;
                    max-height: 92vh;
                    display: flex;
                    flex-direction: column;
                    box-sizing: border-box;
                    overflow: hidden;
                    """

                // Header
                div {
                    attr.style
                        "display: flex; align-items: center; justify-content: space-between; padding: 1rem 1.5rem; border-bottom: 1px solid var(--rz-border-color); background: var(--rz-base-background-color);"

                    div {
                        attr.style "display: flex; align-items: center; gap: 0.65rem;"

                        div {
                            attr.style
                                "width: 34px; height: 34px; border-radius: 8px; background: var(--rz-primary); display: flex; align-items: center; justify-content: center; color: var(--rz-on-primary);"

                            span {
                                attr.``class`` "rzi"
                                attr.style "font-size: 18px;"
                                "policy"
                            }
                        }

                        div {
                            attr.style "display: flex; flex-direction: column;"

                            span {
                                attr.style "font-weight: 700; font-size: 15px; color: var(--rz-text-color);"
                                "Demand Governance Policies (PO-D-*)"
                            }

                            span {
                                attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"
                                "Saving a policy increments its version, activates it immediately in memory, and persists history to DemandPolicies.json."
                            }
                        }
                    }

                    button {
                        attr.``type`` "button"
                        attr.style
                            "border: none; background: transparent; color: var(--rz-text-secondary-color); font-size: 18px; cursor: pointer; padding: 4px;"
                        attr.callback "onclick" (fun (_: MouseEventArgs) -> dispatch CloseRequested)
                        "✕"
                    }
                }

                match model.GlobalStatus with
                | Some banner ->
                    div {
                        attr.style "margin: 0.65rem 1.5rem 0 1.5rem; padding: 0.45rem 0.75rem; border-radius: 6px; font-size: 12px; background: rgba(34, 197, 94, 0.12); border: 1px solid rgba(34, 197, 94, 0.35); color: #22c55e;"
                        banner
                    }
                | None -> empty()

                // Tabs Body
                div {
                    attr.style "flex: 1; overflow-y: auto; padding: 0.85rem 1.5rem 1.25rem 1.5rem;"

                    comp<RadzenTabs> {
                        "SelectedIndex" => model.SelectedTab
                        attr.callback "Change" (SetSelectedTab >> dispatch)

                        attr.fragment
                            "Tabs"
                            (concat {
                                comp<RadzenTabsItem> {
                                    "Text" => "Understand"
                                    renderUnderstandTab model dispatch
                                }

                                comp<RadzenTabsItem> {
                                    "Text" => "Sense"
                                    renderSenseTab model dispatch
                                }

                                comp<RadzenTabsItem> {
                                    "Text" => "Forecast"
                                    renderForecastTab model dispatch
                                }

                                comp<RadzenTabsItem> {
                                    "Text" => "Segment & Classify"
                                    renderSegmentAndClassifyTab model dispatch
                                }

                                comp<RadzenTabsItem> {
                                    "Text" => "Prioritize"
                                    renderPrioritizeTab model dispatch
                                }

                                comp<RadzenTabsItem> {
                                    "Text" => "Quality, Exceptions & Advanced"
                                    renderQualityAndAdvancedTab model dispatch
                                }
                            })
                    }
                }

                // Footer
                div {
                    attr.style
                        "display: flex; align-items: center; justify-content: space-between; gap: 0.75rem; padding: 0.85rem 1.5rem; border-top: 1px solid var(--rz-border-color); background: var(--rz-base-background-color);"

                    span {
                        attr.style "font-size: 11px; color: var(--rz-text-secondary-color);"
                        "Hover (?) next to any parameter to view its business rule explanation."
                    }

                    comp<RadzenButton> {
                        "Text" => "Close"
                        "Icon" => "check"
                        "ButtonStyle" => ButtonStyle.Primary
                        "Size" => ButtonSize.Small
                        attr.callback "Click" (fun (_: MouseEventArgs) -> dispatch CloseRequested)
                    }
                }
            }
        }
