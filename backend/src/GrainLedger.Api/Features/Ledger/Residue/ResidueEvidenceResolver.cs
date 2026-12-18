using GrainLedger.Api.Features.Capture;
using GrainLedger.Api.Features.Catalogs;

namespace GrainLedger.Api.Features.Ledger;

public sealed record CompiledMethodPolicy(ResidueMethodPolicyVersion Policy, bool IsActive);

public sealed record CompiledResiduePolicy(
    string ProfileCode,
    ResiduePackAdoptionVersion Adoption,
    ResiduePackVersion Pack,
    ResidueMassDefaultVersion? MassDefault,
    ResidueSubstanceFactorVersion? SystemFactor,
    ResidueSubstanceFactorVersion? OverrideFactor,
    ResidueSubstanceFactorVersion PrimaryFactor,
    IReadOnlyList<CompiledMethodPolicy> MethodPolicies);

public static class ResidueEvidenceResolver
{
    public static IReadOnlyList<ResidueSourceBound> Resolve(IReadOnlyList<ResidueNode> nodes,
        IReadOnlyList<Guid> substances, ResidueEvidenceSnapshot evidence, ResiduePolicySnapshot policy,
        DateTimeOffset snapshotAt, bool requireSourceLab = false)
    {
        var mappings = evidence.Sources.ToDictionary(x => x.LotId);
        var results = evidence.Results.GroupBy(x => (x.LotId, x.SubstanceId)).ToDictionary(x => x.Key, x => x.ToArray());
        var selections = evidence.Selections.GroupBy(x => (x.SourceId, x.SubstanceId)).ToDictionary(x => x.Key, x => x.ToArray());
        var groupCodes = evidence.Groups.SelectMany(g => g.SourceIds.Select(id => (Id: id, g.SubstanceId, g.Code)))
            .GroupBy(x => (x.Id, x.SubstanceId)).ToDictionary(x => x.Key, x => x.Select(y => y.Code).Distinct().ToArray());
        var groups = evidence.Groups.GroupBy(x => (x.CompanyId, x.SubstanceId, x.Code)).ToDictionary(x => x.Key, x => x.ToArray());
        var output = new List<ResidueSourceBound>();
        foreach (var node in nodes.Where(x => x.Kind == "SOURCE"))
        foreach (var substance in substances)
        {
            if (!mappings.TryGetValue(node.LotId, out var source) || source.CompanyId != node.CompanyId
                || source.ProductStage != node.Stage || source.ProductIdentity != node.ProductIdentity)
            { output.Add(Unknown(node.LotId, substance, "Missing or inconsistent procurement source mapping")); continue; }
            var direct = results.GetValueOrDefault((node.LotId, substance)) ?? [];
            var candidates = (groupCodes.GetValueOrDefault((source.SourceId, substance)) ?? [])
                .SelectMany(code => groups[(source.CompanyId, substance, code)]).ToArray();
            // Export uses selected source lab results, never GROUP_FIRST or fallback.
            var applicableGroups = candidates.Where(g => !requireSourceLab && Effective(g.EffectiveFrom, g.EffectiveTo, source.ReceivedAt)).ToArray();
            var removedGroups = Superseded(applicableGroups.Select(x => x.Id), candidates.ToDictionary(x => x.Id, x => x.SupersedesId));
            applicableGroups = applicableGroups.Where(x => !removedGroups.Contains(x.Id) && x.SourceIds.Contains(source.SourceId)
                && x.ProductStage == source.ProductStage && x.ProductIdentity == source.ProductIdentity
                && (direct.Length == 0 || x.Precedence == "GROUP_FIRST")).ToArray();
            if (applicableGroups.Length > 1)
            {
                output.Add(new(node.LotId, substance, null, null, null, null, ["Conflicting approved source-group versions"],
                    applicableGroups.Select(g => new ResidueProvenance("SOURCE_GROUP", node.LotId, GroupVersionId: g.Id, SourceId: source.SourceId)).ToArray(),
                    applicableGroups.Select(g => new ResidueRuleReference(g.Id, g.VersionNo, "SOURCE_GROUP", "Company-scoped reviewed evidence")).ToArray()));
                continue;
            }
            var group = applicableGroups.SingleOrDefault();
            if (group is not null && (group.Precedence == "GROUP_FIRST" || direct.Length == 0))
            { output.Add(GroupBound(group)); continue; }
            if (direct.Length == 0)
            { output.Add(Unknown(node.LotId, substance, requireSourceLab
                ? "SOURCE_LAB_REQUIRED: No confirmed laboratory evidence for this source and substance"
                : "No confirmed substance evidence or approved fallback")); continue; }
            var selectionVersions = selections.GetValueOrDefault((source.SourceId, substance)) ?? [];
            var activeSelections = ActiveSelections(selectionVersions, snapshotAt);
            if (activeSelections.Length != 1)
            { output.Add(Unknown(node.LotId, substance, activeSelections.Length == 0
                ? (requireSourceLab ? "SOURCE_LAB_SELECTION_MISSING: Missing reviewed report selection" : "Missing reviewed report selection")
                : (requireSourceLab ? "SOURCE_LAB_SELECTION_CONFLICT: Conflicting reviewed report selections" : "Conflicting reviewed report selections"), direct)); continue; }
            var selection = activeSelections[0];
            var remaining = direct.Where(x => !selection.SupersededResultIds.Contains(x.ResultId)).DistinctBy(x => x.ResultId).ToArray();
            if (remaining.Length != 1 || remaining[0].ResultId != selection.SelectedResultId)
            { output.Add(Unknown(node.LotId, substance, requireSourceLab
                ? "SOURCE_LAB_SELECTION_CONFLICT: Conflicting confirmed reports require reviewed supersession"
                : "Conflicting confirmed reports require reviewed supersession", direct)); continue; }
            var raw = remaining[0];
            var rawSelection = selection;
            var normalization = ResidueConcentration.Normalize(raw, selection);
            if (normalization.Reason is { } normalizationReason)
            { output.Add(Unknown(node.LotId, substance, normalizationReason, [raw])); continue; }
            var result = normalization.Evidence;
            selection = normalization.Selection;
            var numeric = result.ResultKind == "NUMERIC";
            var kind = result.ResultKind switch { "BELOW_LIMIT" => "BELOW_LIMIT", "NOT_DETECTED" => "ND", _ => "UNSUPPORTED" };
            if (selection.SchemaVersion != 3 || !selection.AsReceivedConfirmed || string.IsNullOrWhiteSpace(selection.PackCode)
                || selection.PackVersionId is null || selection.PackAdoptionId is null
                || selection.MethodPolicyVersionId is null || selection.FactorVersionId is null
                || selection.ProfileCode != $"PACK:{selection.PackCode}:{substance}"
                || selection.LaboratoryMethod != result.Method)
            { output.Add(Unknown(node.LotId, substance, "Missing reviewed as-received pack binding", [raw])); continue; }

            var reviewedPack = policy.Packs.SingleOrDefault(x => x.Id == selection.PackVersionId && x.Code == selection.PackCode && x.CommodityId == node.CommodityId);
            var reviewedAdoption = policy.Adoptions.SingleOrDefault(x => x.Id == selection.PackAdoptionId && x.CompanyId == source.CompanyId && x.PackCode == selection.PackCode);
            var reviewedFactor = policy.Factors.SingleOrDefault(x => x.Id == selection.FactorVersionId && x.CommodityId == node.CommodityId && x.SubstanceId == substance);
            var resolved = SelectPolicy(policy, source.CompanyId, source.ReceivedAt, node.CommodityId, substance, selection.PackCode);
            var compiled = resolved.Policies.Count == 1 ? resolved.Policies[0] : null;
            var methodPolicy = compiled?.MethodPolicies.SingleOrDefault(x => x.Policy.MethodCode == result.Method);
            var supported = methodPolicy is not null && methodPolicy.IsActive && (numeric
                ? methodPolicy.Policy.NumericInterpretationKind is "NUMERIC_ABSOLUTE_UNCERTAINTY" or "NUMERIC_RELATIVE_UNCERTAINTY"
                : kind == "BELOW_LIMIT" ? methodPolicy.Policy.BelowLimit
                : kind == "ND" && methodPolicy.Policy.NdThresholdKind is not null);
            var provenance = new[] { new ResidueProvenance("DIRECT", node.LotId, result.ReportId, result.ResultId, SelectionId: selection.Id,
                RuleId: compiled?.Pack.Id, SourceId: source.SourceId,
                AssociationId: result.AssociationId, ResultSetId: result.ResultSetId,
                OriginalUnit: raw.Unit, CanonicalUnit: result.Unit, ConcentrationScale: raw.Unit == "mg/kg" ? "1" : "0.001",
                OriginalNumericValue: raw.NumericValue, OriginalLod: raw.Lod, OriginalLoq: raw.Loq,
                OriginalAbsoluteUncertainty: rawSelection.AbsoluteUncertainty, OriginalReportingThreshold: rawSelection.ReportingThreshold) };
            var references = new List<ResidueRuleReference> { new(selection.Id, 1, "REPORT_SELECTION", "Company-scoped reviewed evidence") };
            if (compiled is not null)
            {
                references.Add(PackReference(compiled));
                references.Add(AdoptionReference(compiled));
                references.Add(FactorMetadataReference(compiled));
                if (methodPolicy is not null)
                    references.Add(MethodPolicyReference(compiled, methodPolicy.Policy));
            }
            if (reviewedPack is null || reviewedAdoption is null || reviewedFactor is null
                || resolved.Reason is not null || compiled is null || !supported
                || compiled.PrimaryFactor.ResidueDefinition != selection.ResidueDefinition || compiled.PrimaryFactor.Unit != result.Unit)
            { output.Add(new(node.LotId, substance, null, null, result.Unit, null,
                [resolved.Reason ?? "Missing compatible reviewed pack, analytical method policy or result form"],
                provenance, references, selection.ResidueDefinition, selection.ProfileCode)); continue; }
            var primary = compiled.PrimaryFactor;
            if (numeric && selection.AbsoluteUncertainty is null && !string.IsNullOrWhiteSpace(result.Uncertainty))
            {
                output.Add(new(node.LotId, substance, null, null, primary.Unit, primary.DecimalPlaces,
                    ["Reported uncertainty requires explicit reviewed normalization"], provenance, references, selection.ResidueDefinition, selection.ProfileCode));
                continue;
            }
            try
            {
                var zero = ResidueRational.Zero; ResidueRational lower; ResidueRational upper;
                if (numeric)
                {
                    if (result.NumericValue is null) throw new FormatException();
                    var value = ResidueRational.Parse(result.NumericValue);
                    if (value.CompareTo(zero) < 0) throw new FormatException();
                    ResidueRational uncertainty; string mode; string? percent = null;
                    if (selection.AbsoluteUncertainty is { } absolute)
                    {
                        // Explicit reviewed normalization owns report uncertainty, never the smaller policy assumption.
                        if (string.IsNullOrWhiteSpace(result.Uncertainty)) throw new FormatException();
                        uncertainty = ResidueRational.Parse(absolute); mode = "NUMERIC_ABSOLUTE_UNCERTAINTY";
                    }
                    else
                    {
                        var lab = methodPolicy!.Policy;
                        if (lab.NumericInterpretationKind != "NUMERIC_RELATIVE_UNCERTAINTY" || lab.RelativeUncertaintyPercent is null
                            || value.CompareTo(zero) == 0 && !lab.RelativeUncertaintyAtZero) throw new FormatException();
                        percent = lab.RelativeUncertaintyPercent;
                        var relative = ResidueRational.Parse(percent);
                        if (relative.CompareTo(zero) < 0) throw new FormatException();
                        uncertainty = value * relative / ResidueRational.Parse("100");
                        mode = "NUMERIC_RELATIVE_UNCERTAINTY";
                    }
                    if (uncertainty.CompareTo(zero) < 0) throw new FormatException();
                    lower = value - uncertainty; if (lower.CompareTo(zero) < 0) lower = zero;
                    upper = value + uncertainty;
                    provenance[0] = provenance[0] with { UncertaintyMode = mode,
                        RelativeUncertaintyPercent = percent, AbsoluteUncertainty = uncertainty.ExactDecimal() };
                }
                else
                {
                    var lab = methodPolicy!.Policy;
                    var threshold = kind == "BELOW_LIMIT" ? result.NumericValue : lab.NdThresholdKind switch
                    { "REPORTING_THRESHOLD" => selection.ReportingThreshold, "LOD" => result.Lod, "LOQ" => result.Loq, _ => null };
                    if (threshold is null) throw new FormatException();
                    lower = zero; upper = ResidueRational.Parse(threshold);
                    if (upper.CompareTo(zero) <= 0) throw new FormatException();
                }
                // Preserve every terminating digit before downstream weighting; only final lot output rounds outward.
                output.Add(new(node.LotId, substance, lower.ExactDecimal(), upper.ExactDecimal(),
                    primary.Unit, primary.DecimalPlaces, [], provenance, references, selection.ResidueDefinition, selection.ProfileCode));
            }
            catch (Exception ex) when (ex is FormatException or ArgumentOutOfRangeException)
            { output.Add(new(node.LotId, substance, null, null, primary.Unit, primary.DecimalPlaces,
                ["Missing or unsupported reviewed uncertainty/reporting threshold"], provenance, references, selection.ResidueDefinition, selection.ProfileCode)); }

            ResidueSourceBound GroupBound(ResidueSourceGroupVersion g)
            {
                var bindings = g.PackBindings?.Where(x => x.SourceId == source.SourceId).ToArray() ?? [];
                var binding = bindings.Length == 1 ? bindings[0] : null;
                var reviewedPack = binding is null ? null : policy.Packs.SingleOrDefault(x => x.Id == binding.PackVersionId && x.Code == g.PackCode && x.CommodityId == node.CommodityId);
                var reviewedAdoption = binding is null ? null : policy.Adoptions.SingleOrDefault(x => x.Id == binding.PackAdoptionId && x.CompanyId == source.CompanyId && x.PackCode == g.PackCode);
                var reviewedFactor = binding is null ? null : policy.Factors.SingleOrDefault(x => x.Id == binding.FactorVersionId && x.CommodityId == node.CommodityId && x.SubstanceId == substance);
                var groupPolicy = SelectPolicy(policy, source.CompanyId, source.ReceivedAt, node.CommodityId, substance, g.PackCode);
                var groupReferences = new List<ResidueRuleReference> { new(g.Id, g.VersionNo, "SOURCE_GROUP", "Company-scoped reviewed evidence") };
                foreach (var item in groupPolicy.Policies)
                {
                    groupReferences.Add(PackReference(item));
                    groupReferences.Add(AdoptionReference(item));
                    groupReferences.Add(FactorMetadataReference(item));
                }
                if (g.SchemaVersion != 3 || !g.AsReceivedConfirmed || string.IsNullOrWhiteSpace(g.PackCode)
                    || g.ProfileCode != $"PACK:{g.PackCode}:{substance}" || binding is null
                    || reviewedPack is null || reviewedAdoption is null || reviewedFactor is null
                    || groupPolicy.Reason is not null || groupPolicy.Policies.Count != 1
                    || groupPolicy.Policies[0].PrimaryFactor.ResidueDefinition != g.ResidueDefinition
                    || groupPolicy.Policies[0].PrimaryFactor.Unit != g.Unit)
                    return new(node.LotId, substance, null, null, g.Unit, g.DecimalPlaces,
                        [groupPolicy.Reason ?? "Missing compatible reviewed source-group pack binding"],
                        [new("SOURCE_GROUP", node.LotId, GroupVersionId: g.Id, SourceId: source.SourceId)], groupReferences, g.ResidueDefinition, g.ProfileCode);
                return new(node.LotId, substance, g.Lower, g.Upper, g.Unit, g.DecimalPlaces, [],
                    [new("SOURCE_GROUP", node.LotId, GroupVersionId: g.Id, SourceId: source.SourceId)],
                    groupReferences, g.ResidueDefinition, g.ProfileCode);
            }
        }
        return output;
    }

    public static IReadOnlyList<ResidueFactor> CompileFactors(CompiledResiduePolicy policy)
    {
        var compiled = new List<ResidueFactor>();
        var origin = policy.OverrideFactor is not null ? "COMPANY_OVERRIDE" : "SYSTEM_DEFAULT";
        var primary = policy.PrimaryFactor;

        // 1. Chemical steps (DRYING, MILLING): Company Override -> System Factor
        var chemical = MergeSteps(
            policy.OverrideFactor?.Steps.Select(s => (Step: s, Origin: "COMPANY_OVERRIDE", SourceId: policy.OverrideFactor.Id, SourceVersion: policy.OverrideFactor.VersionNo, Evidence: policy.OverrideFactor.EvidenceRef ?? policy.Pack.EvidenceRef, Key: $"override:{s.Id}")),
            policy.SystemFactor?.Steps.Select(s => (Step: s, Origin: "SYSTEM_DEFAULT", SourceId: policy.SystemFactor.Id, SourceVersion: policy.SystemFactor.VersionNo, Evidence: policy.SystemFactor.EvidenceRef ?? policy.Pack.EvidenceRef, Key: $"factor:{s.Id}")));

        foreach (var entry in chemical)
            compiled.Add(ToFactor(entry, primary, policy, origin));

        // 2. Mass-conservation steps: Company Override massOverrides -> System Factor massOverrides -> Pack massDefaults
        var sysOrOverrideMass = MergeSteps(
            policy.OverrideFactor?.MassOverrides.Select(s => (Step: s, Origin: "COMPANY_OVERRIDE", SourceId: policy.OverrideFactor.Id, SourceVersion: policy.OverrideFactor.VersionNo, Evidence: policy.OverrideFactor.EvidenceRef ?? policy.Pack.EvidenceRef, Key: $"override:{s.Id}")),
            policy.SystemFactor?.MassOverrides.Select(s => (Step: s, Origin: "SYSTEM_DEFAULT", SourceId: policy.SystemFactor.Id, SourceVersion: policy.SystemFactor.VersionNo, Evidence: policy.SystemFactor.EvidenceRef ?? policy.Pack.EvidenceRef, Key: $"factor:{s.Id}")));

        var allMass = MergeSteps(
            sysOrOverrideMass,
            policy.MassDefault?.Steps.Select(s => (Step: s, Origin: "SYSTEM_DEFAULT", SourceId: policy.MassDefault.Id, SourceVersion: policy.MassDefault.VersionNo, Evidence: policy.MassDefault.EvidenceRef ?? policy.Pack.EvidenceRef, Key: $"mass-default:{s.Id}")));

        foreach (var entry in allMass)
            compiled.Add(ToFactor(entry, primary, policy, origin));

        return compiled;
    }

    private static IReadOnlyList<(ResidueProcessStep Step, string Origin, Guid SourceId, int SourceVersion, string Evidence, string Key)> MergeSteps(
        IEnumerable<(ResidueProcessStep Step, string Origin, Guid SourceId, int SourceVersion, string Evidence, string Key)>? preferred,
        IEnumerable<(ResidueProcessStep Step, string Origin, Guid SourceId, int SourceVersion, string Evidence, string Key)>? fallback)
    {
        var pref = preferred?.ToArray() ?? [];
        var fall = fallback?.ToArray() ?? [];
        if (pref.Length == 0) return fall;
        if (fall.Length == 0) return pref;

        var result = new List<(ResidueProcessStep Step, string Origin, Guid SourceId, int SourceVersion, string Evidence, string Key)>(pref);
        foreach (var item in fall)
        {
            var overridden = pref.Any(p =>
                p.Step.Process == item.Step.Process &&
                p.Step.InputStage == item.Step.InputStage &&
                p.Step.OutputStage == item.Step.OutputStage &&
                p.Step.OutputFraction == item.Step.OutputFraction &&
                (p.Step.Conditions == "UNCONDITIONAL" || item.Step.Conditions == "UNCONDITIONAL" || p.Step.Conditions == item.Step.Conditions));
            if (!overridden) result.Add(item);
        }
        return result;
    }

    private static ResidueFactor ToFactor(
        (ResidueProcessStep Step, string Origin, Guid SourceId, int SourceVersion, string Evidence, string Key) entry,
        ResidueSubstanceFactorVersion primary, CompiledResiduePolicy policy, string adoptionOrigin)
    {
        var step = entry.Step;
        return new ResidueFactor(
            primary.SubstanceId,
            primary.CommodityId,
            step.Process,
            step.InputStage,
            step.OutputStage,
            primary.Unit,
            step.FactorLower,
            step.FactorUpper,
            primary.DecimalPlaces,
            step.FactorSemantics == "STEP_CONCENTRATION" ? "STEP"
                : step.FactorSemantics == "CUMULATIVE_CONCENTRATION" ? "CUMULATIVE" : "UNSUPPORTED",
            step.Conditions,
            new ResidueRuleReference(entry.SourceId, entry.SourceVersion,
                entry.Key.StartsWith("mass-default:", StringComparison.Ordinal) ? "MASS_DEFAULT" : "SUBSTANCE_FACTOR",
                entry.Evidence, entry.Origin, policy.Adoption.Id, policy.Adoption.VersionNo, policy.Pack.Code, entry.Key),
            primary.ResidueDefinition,
            step.OutputFraction,
            step.HomogeneousMixing,
            policy.Adoption.EffectiveFrom,
            policy.Adoption.EffectiveTo,
            policy.Adoption.SupersedesId,
            policy.ProfileCode,
            step.Id,
            step.AnchorStage);
    }

    internal static ResidueRuleReference PackReference(CompiledResiduePolicy policy) =>
        new(policy.Pack.Id, policy.Pack.VersionNo, "PACK", policy.Pack.EvidenceRef,
            policy.OverrideFactor is not null ? "COMPANY_OVERRIDE" : "SYSTEM_DEFAULT",
            policy.Adoption.Id, policy.Adoption.VersionNo, policy.Pack.Code, "pack");

    internal static ResidueRuleReference AdoptionReference(CompiledResiduePolicy policy) =>
        new(policy.Adoption.Id, policy.Adoption.VersionNo, "PACK_ADOPTION", policy.Adoption.EvidenceRef,
            policy.OverrideFactor is not null ? "COMPANY_OVERRIDE" : "SYSTEM_DEFAULT",
            policy.Adoption.Id, policy.Adoption.VersionNo, policy.Pack.Code, "adoption");

    internal static ResidueRuleReference FactorMetadataReference(CompiledResiduePolicy policy) =>
        new(policy.PrimaryFactor.Id, policy.PrimaryFactor.VersionNo, "SUBSTANCE_FACTOR",
            policy.PrimaryFactor.EvidenceRef ?? policy.Pack.EvidenceRef,
            policy.OverrideFactor is not null ? "COMPANY_OVERRIDE" : "SYSTEM_DEFAULT",
            policy.Adoption.Id, policy.Adoption.VersionNo, policy.Pack.Code,
            policy.OverrideFactor is not null ? "override" : "factor");

    internal static ResidueRuleReference MethodPolicyReference(CompiledResiduePolicy policy, ResidueMethodPolicyVersion mp) =>
        new(mp.Id, mp.VersionNo, "METHOD_POLICY", mp.EvidenceRef ?? policy.Pack.EvidenceRef,
            "SYSTEM_DEFAULT", policy.Adoption.Id, policy.Adoption.VersionNo, policy.Pack.Code,
            $"method-policy:{mp.MethodCode}");

    private static bool Effective(DateTimeOffset from, DateTimeOffset? to, DateTimeOffset at) => at >= from && (to is null || at < to);

    internal static ResidueReportSelection[] ActiveSelections(IReadOnlyList<ResidueReportSelection> history, DateTimeOffset at)
    {
        var active = history.Where(x => Effective(x.EffectiveFrom, x.EffectiveTo, at)).ToArray();
        var removed = Superseded(active.Select(x => x.Id), history.ToDictionary(x => x.Id, x => x.SupersedesId));
        return active.Where(x => !removed.Contains(x.Id)).ToArray();
    }

    internal static (IReadOnlyList<CompiledResiduePolicy> Policies, string? Reason)
        SelectPolicy(ResiduePolicySnapshot snapshot, Guid companyId, DateTimeOffset at, Guid commodityId, Guid substanceId, string? packOrProfileCode = null)
    {
        string? filterPackCode = null;
        if (!string.IsNullOrWhiteSpace(packOrProfileCode))
        {
            const string prefix = "PACK:";
            if (packOrProfileCode.StartsWith(prefix, StringComparison.Ordinal))
            {
                var suffix = $":{substanceId}";
                if (!packOrProfileCode.EndsWith(suffix, StringComparison.Ordinal))
                    return ([], "Pack profile code does not match substance");
                filterPackCode = packOrProfileCode[prefix.Length..^suffix.Length];
            }
            else filterPackCode = packOrProfileCode;
        }

        var adoptions = snapshot.Adoptions.Where(x => x.CompanyId == companyId &&
            (filterPackCode is null || x.PackCode == filterPackCode)).ToArray();
        var effectiveAdoptions = adoptions.Where(x => Effective(x.EffectiveFrom, x.EffectiveTo, at)).ToArray();
        var removedAdoptions = Superseded(effectiveAdoptions.Select(x => x.Id), adoptions.ToDictionary(x => x.Id, x => x.SupersedesId));
        effectiveAdoptions = effectiveAdoptions.Where(x => !removedAdoptions.Contains(x.Id)).ToArray();

        var selected = new List<CompiledResiduePolicy>();
        string? reason = null;
        foreach (var group in effectiveAdoptions.GroupBy(x => x.PackCode, StringComparer.Ordinal))
        {
            var versions = group.ToArray();
            if (versions.Length != 1)
            { reason = "Conflicting company pack adoptions"; continue; }
            var adoption = versions[0];
            var pack = snapshot.Packs.SingleOrDefault(x => x.Id == adoption.PackVersionId);
            if (pack is null)
            { reason = "Adopted policy pack is missing"; continue; }
            if (pack.CommodityId != commodityId)
            {
                if (filterPackCode is not null) reason = "Adopted policy pack does not match commodity";
                continue;
            }
            if (!Effective(pack.EffectiveFrom, pack.EffectiveTo, at))
            { reason = "Adopted policy pack is outside its effective window"; continue; }

            var systemFactor = snapshot.Factors.SingleOrDefault(x => x.CompanyId is null &&
                pack.FactorVersionIds.Contains(x.Id) && x.SubstanceId == substanceId);
            var overrideFactor = snapshot.Factors.SingleOrDefault(x => x.CompanyId == companyId &&
                adoption.OverrideFactorVersionIds.Contains(x.Id) && x.SubstanceId == substanceId);

            if (systemFactor is null && overrideFactor is null)
                continue;

            var systemEffective = systemFactor is not null && Effective(systemFactor.EffectiveFrom, systemFactor.EffectiveTo, at);
            if (overrideFactor is not null && !Effective(overrideFactor.EffectiveFrom, overrideFactor.EffectiveTo, at))
            { reason = "Company factor override is outside its effective window"; continue; }
            if (overrideFactor is null && !systemEffective)
            { reason = "System substance factor is outside its effective window"; continue; }
            if (overrideFactor is not null && systemFactor is not null &&
                overrideFactor.ResidueDefinition != systemFactor.ResidueDefinition)
            { reason = "Company factor override residue definition conflicts with pack"; continue; }

            var primary = overrideFactor ?? systemFactor!;
            var massDefault = snapshot.MassDefaults.SingleOrDefault(x => x.Id == pack.MassDefaultVersionId);
            if (massDefault is not null && !Effective(massDefault.EffectiveFrom, massDefault.EffectiveTo, at))
                massDefault = null;

            var methodPolicies = pack.MethodPolicyVersionIds
                .Select(id => snapshot.MethodPolicies.SingleOrDefault(mp => mp.Id == id))
                .Where(mp => mp is not null && Effective(mp.EffectiveFrom, mp.EffectiveTo, at))
                .Select(mp => new CompiledMethodPolicy(mp!, snapshot.MethodActiveById.GetValueOrDefault(mp!.MethodId, false)))
                .ToArray();

            selected.Add(new CompiledResiduePolicy(
                $"PACK:{pack.Code}:{substanceId}",
                adoption,
                pack,
                massDefault,
                systemEffective ? systemFactor : null,
                overrideFactor,
                primary,
                methodPolicies));
        }
        return (selected, reason);
    }

    private static HashSet<Guid> Superseded(IEnumerable<Guid> applicable, IReadOnlyDictionary<Guid, Guid?> predecessors)
    {
        var removed = new HashSet<Guid>();
        foreach (var id in applicable)
        {
            var current = id;
            while (predecessors.TryGetValue(current, out var previous) && previous is { } prior && removed.Add(prior))
                current = prior;
        }
        return removed;
    }

    private static ResidueSourceBound Unknown(Guid lot, Guid substance, string reason, IReadOnlyList<ResidueLabEvidence>? results = null) =>
        new(lot, substance, null, null, null, null, [reason],
            results?.Select(x => new ResidueProvenance("DIRECT", lot, x.ReportId, x.ResultId,
                SourceId: x.SourceId, AssociationId: x.AssociationId, ResultSetId: x.ResultSetId)).ToArray() ?? [], []);
}
