/// Anti-Corruption Layer (ACL) for Demand Explanation
/// Uses Applicative validation combinators and builds EstablishExplanationCmd
module Medhavi.Demand.ExplainDemand.DemandExplanation.ACL

open Medhavi.Common.Validation
open Medhavi.Foundation.Contracts
open Medhavi.Foundation.Failure
open Medhavi.Foundation.Validations
open Medhavi.SemanticModel
open Medhavi.Contracts.Demand
open Medhavi.Demand
open Model
open Policies
open TemplateCatalog

/// Translates EstablishDemandExplanationReq + domain decision traces & source artifact refs into EstablishExplanationCmd
let toEstablishCmdWithEvidence
    (now: Timestamp)
    (policy: ExplanationGovernancePolicy)
    (traces: DecisionTrace list)
    (additionalRefs: ExplanationSourceArtifactRef list)
    (req: EstablishDemandExplanationReq)
    : Validation<EstablishExplanationCmd, DomainError> =

    let buildCmd artifactType artifactId =
        let templateVersion = req.TemplateVersion |> Option.defaultValue policy.DefaultTemplateVersion

        match TemplateCatalog.tryGetTemplate templateVersion artifactType with
        | None ->
            Invalid [ DomainError.notFound("ExplanationTemplate", $"{templateVersion}:{artifactType}") ]
        | Some template ->
            let reqRefs: ExplanationSourceArtifactRef list =
                req.EvidenceRefs
                |> List.map(fun r ->
                    { ArtifactType = r.ArtifactType
                      ArtifactId = r.ArtifactId
                      Version = r.Version
                      Properties = r.Properties })

            let sourceRefs =
                (reqRefs @ additionalRefs)
                |> List.distinctBy(fun r -> (r.ArtifactType, r.ArtifactId, r.Version))

            let factors: FactorContribution list = []

            let completenessScore, missingEvidence = Algorithms.evaluateCompleteness template sourceRefs

            let graph =
                ReasoningGraphAlgorithms.buildReasoningGraph
                    artifactType
                    artifactId
                    req.Version
                    traces
                    sourceRefs
                    factors
                    template

            let flatProps =
                [ "ArtifactType", artifactType
                  "ArtifactId", artifactId
                  "Version", string req.Version ]
                |> Map.ofList

            let mergedProps =
                sourceRefs |> List.fold (fun acc r -> r.Properties |> Map.fold (fun a k v -> Map.add k v a) acc) flatProps

            let renderings =
                Algorithms.composeMultiLevelRenderings
                    graph
                    template
                    mergedProps
                    factors
                    0.0m
                    completenessScore
                    missingEvidence
                    req.WhatIfAssumption
                    traces

            let id = DemandExplanationId.ofComponents artifactType artifactId req.Version

            Valid
                { ExplanationId = id
                  ExplainedArtifactType = artifactType
                  ExplainedArtifactId = artifactId
                  Version = req.Version
                  StructuredReasoningGraph = graph
                  MultiLevelRenderings = renderings
                  FactorContributions = factors
                  PreservedEvidenceRefs = sourceRefs
                  TemplateVersion = templateVersion
                  ExplainabilityScore = completenessScore
                  WhatIfAssumption = req.WhatIfAssumption
                  CreationTime = now }

    match
        ((fun artifactType artifactId -> (artifactType, artifactId))
         <!> required "ExplainedArtifactType" req.ExplainedArtifactType
         <*> required "ExplainedArtifactId" req.ExplainedArtifactId)
    with
    | Invalid errs -> Invalid errs
    | Valid(artifactType, artifactId) -> buildCmd artifactType artifactId

/// Translates EstablishDemandExplanationReq into EstablishExplanationCmd
let toEstablishCmd
    (now: Timestamp)
    (policy: ExplanationGovernancePolicy)
    (req: EstablishDemandExplanationReq)
    : Validation<EstablishExplanationCmd, DomainError> =
    toEstablishCmdWithEvidence now policy [] [] req

/// Maps DemandExplanationEvent to ARS enterprise event identifier
let toArsEventId: DemandExplanationEvent -> string =
    function
    | DemandExplanationEstablished _ -> ArsIdentifiers.EnterpriseEvents.demandExplanationEstablished.Id
