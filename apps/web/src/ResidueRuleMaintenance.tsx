import { useEffect, useState, type FormEvent } from 'react';
import { api, errorMessage } from './api';
import { Feedback, stages, useAction } from './ledger-ui';
import {
  CHEMICAL_MATRIX_PATHS,
  defaultMassDefaultSteps,
  effectiveWindowLabel,
  formatFactorCell,
  groupVersionSeries,
  massProcessPaths,
  parseFactorCellInput,
  stepPathKey,
  type AnalyticalMethod,
  type MassDefaultVersion,
  type MethodPolicyVersion,
  type PolicyPackDetail,
  type ResidueProcessStep,
  type SubstanceFactorVersion,
} from './residueProfiles';

type CatalogItem = { id: string; code: string; name: string };
type TabKey = 'mass' | 'methods' | 'factors' | 'packs';

const toIso = (value: string) => (value ? new Date(value).toISOString() : '');
const decimal = (value: string | null | undefined) => !!value && /^[0-9]{1,24}(\.[0-9]{1,18})?$/.test(value);

export function ResidueRuleMaintenance({ active, allowed }: { active: boolean; allowed: boolean; companyId?: string | null; onPublished?: () => void }) {
  const [tab, setTab] = useState<TabKey>('mass');
  const [methods, setMethods] = useState<AnalyticalMethod[]>([]);
  const [methodPolicies, setMethodPolicies] = useState<MethodPolicyVersion[]>([]);
  const [massDefaults, setMassDefaults] = useState<MassDefaultVersion[]>([]);
  const [factors, setFactors] = useState<SubstanceFactorVersion[]>([]);
  const [packs, setPacks] = useState<PolicyPackDetail[]>([]);
  const [substances, setSubstances] = useState<CatalogItem[]>([]);
  const [commodities, setCommodities] = useState<CatalogItem[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [reload, setReload] = useState(0);
  const action = useAction();

  // Tab 1: Mass-Conservation Defaults state
  const [massCommodityId, setMassCommodityId] = useState('');
  const [massSteps, setMassSteps] = useState<ResidueProcessStep[]>(() => defaultMassDefaultSteps(true));
  const [massEffectiveFrom, setMassEffectiveFrom] = useState('');
  const [massEffectiveTo, setMassEffectiveTo] = useState('');
  const [massEvidenceRef, setMassEvidenceRef] = useState('');
  const [massNote, setMassNote] = useState('');

  // Tab 2: Analytical Methods & Lab Policies state
  const [newMethodCode, setNewMethodCode] = useState('');
  const [newMethodName, setNewMethodName] = useState('');
  const [policyMethodId, setPolicyMethodId] = useState('');
  const [policyNumericKind, setPolicyNumericKind] = useState('NUMERIC_ABSOLUTE_UNCERTAINTY');
  const [policyRelPercent, setPolicyRelPercent] = useState('');
  const [policyRelAtZero, setPolicyRelAtZero] = useState(false);
  const [policyBelowLimit, setPolicyBelowLimit] = useState(true);
  const [policyNdKind, setPolicyNdKind] = useState('LOD');
  const [policyEffectiveFrom, setPolicyEffectiveFrom] = useState('');
  const [policyEffectiveTo, setPolicyEffectiveTo] = useState('');
  const [policyEvidenceRef, setPolicyEvidenceRef] = useState('');
  const [policyNote, setPolicyNote] = useState('');

  // Tab 3: Processing Factors Matrix state
  const [matrixCommodityId, setMatrixCommodityId] = useState('');
  const [selectedSubstanceId, setSelectedSubstanceId] = useState('');
  const [residueDefinition, setResidueDefinition] = useState('');
  const [decimalPlaces, setDecimalPlaces] = useState('4');
  const [cellValues, setCellValues] = useState<Record<string, string>>({});
  const [cellAdvanced, setCellAdvanced] = useState<Record<string, { semantics: string; anchorStage: string; conditions: string; homogeneousMixing: boolean }>>({});
  const [massOverrides, setMassOverrides] = useState<ResidueProcessStep[]>([]);
  const [factorEffectiveFrom, setFactorEffectiveFrom] = useState('');
  const [factorEffectiveTo, setFactorEffectiveTo] = useState('');
  const [factorEvidenceRef, setFactorEvidenceRef] = useState('');
  const [factorNote, setFactorNote] = useState('');
  const [factorAsReceived, setFactorAsReceived] = useState(false);

  // Tab 4: Commodity Policy Packs state
  const [packCode, setPackCode] = useState('');
  const [packCommodityId, setPackCommodityId] = useState('');
  const [packMassDefaultId, setPackMassDefaultId] = useState('');
  const [packMethodPolicyIds, setPackMethodPolicyIds] = useState<string[]>([]);
  const [packFactorIds, setPackFactorIds] = useState<string[]>([]);
  const [packEffectiveFrom, setPackEffectiveFrom] = useState('');
  const [packEffectiveTo, setPackEffectiveTo] = useState('');
  const [packEvidenceRef, setPackEvidenceRef] = useState('');
  const [packApplicability, setPackApplicability] = useState('');
  const [packReviewedBy, setPackReviewedBy] = useState('');
  const [packAuthority, setPackAuthority] = useState('');
  const [packReviewedAt, setPackReviewedAt] = useState('');
  const [packAsReceived, setPackAsReceived] = useState(false);
  const [packConfirmed, setPackConfirmed] = useState(false);

  useEffect(() => {
    if (!active || !allowed) return;
    let current = true;
    setLoading(true);
    setError('');
    void Promise.all([
      api<{ items: AnalyticalMethod[] }>('/api/analytical-methods'),
      api<{ items: MethodPolicyVersion[] }>('/api/residue-method-policies'),
      api<{ items: MassDefaultVersion[] }>('/api/residue-mass-defaults'),
      api<{ items: SubstanceFactorVersion[] }>('/api/residue-substance-factors'),
      api<{ items: PolicyPackDetail[] }>('/api/residue-packs'),
      loadAll<CatalogItem>('/api/active-substances'),
      loadAll<CatalogItem>('/api/commodities'),
    ])
      .then(([m, mp, md, sf, pk, sub, com]) => {
        if (!current) return;
        setMethods(m.items);
        setMethodPolicies(mp.items);
        setMassDefaults(md.items);
        setFactors(sf.items.filter(x => !x.companyId));
        setPacks(pk.items);
        setSubstances(sub);
        setCommodities(com);
      })
      .catch(cause => { if (current) setError(errorMessage(cause)); })
      .finally(() => { if (current) setLoading(false); });
    return () => { current = false; };
  }, [active, allowed, reload]);

  const itemName = (list: CatalogItem[], id: string) => {
    const found = list.find(x => x.id === id);
    return found ? `${found.code} · ${found.name}` : id;
  };

  async function publishMassDefault(event: FormEvent) {
    event.preventDefault();
    if (!allowed || !massCommodityId) return;
    await action.run(async () => {
      const prior = massDefaults.filter(x => x.commodityId === massCommodityId).sort((a, b) => b.versionNo - a.versionNo)[0];
      const payload: MassDefaultVersion = {
        id: crypto.randomUUID(),
        commodityId: massCommodityId,
        versionNo: prior ? prior.versionNo + 1 : 1,
        supersedesId: prior?.id ?? null,
        steps: massSteps,
        effectiveFrom: toIso(massEffectiveFrom),
        effectiveTo: massEffectiveTo ? toIso(massEffectiveTo) : null,
        evidenceRef: massEvidenceRef.trim() || null,
        note: massNote.trim() || null,
      };
      await api('/api/residue-mass-defaults', { method: 'POST', body: JSON.stringify(payload) });
      setReload(n => n + 1);
    }, 'Mass-conservation defaults published.');
  }

  async function createMethod(event: FormEvent) {
    event.preventDefault();
    if (!allowed) return;
    await action.run(async () => {
      await api('/api/analytical-methods', {
        method: 'POST',
        body: JSON.stringify({ id: crypto.randomUUID(), code: newMethodCode.trim(), displayName: newMethodName.trim() }),
      });
      setNewMethodCode('');
      setNewMethodName('');
      setReload(n => n + 1);
    }, 'Analytical method added to catalog.');
  }

  async function toggleMethodStatus(method: AnalyticalMethod) {
    if (!allowed) return;
    await action.run(async () => {
      await api(`/api/analytical-methods/${method.id}/status`, {
        method: 'PATCH',
        body: JSON.stringify({ isActive: !method.isActive }),
      });
      setReload(n => n + 1);
    }, `Method ${method.code} ${method.isActive ? 'deactivated' : 'activated'}.`);
  }

  async function publishMethodPolicy(event: FormEvent) {
    event.preventDefault();
    if (!allowed || !policyMethodId) return;
    await action.run(async () => {
      const method = methods.find(x => x.id === policyMethodId);
      if (!method) throw new Error('Select an active analytical method.');
      if (!policyNumericKind && !policyBelowLimit && !policyNdKind) {
        throw new Error('Enable at least one supported result form.');
      }
      if (policyNumericKind === 'NUMERIC_RELATIVE_UNCERTAINTY' && !decimal(policyRelPercent)) {
        throw new Error('Enter a valid relative uncertainty percentage.');
      }
      const prior = methodPolicies.filter(x => x.methodId === policyMethodId).sort((a, b) => b.versionNo - a.versionNo)[0];
      const payload: MethodPolicyVersion = {
        id: crypto.randomUUID(),
        methodId: policyMethodId,
        methodCode: method.code,
        versionNo: prior ? prior.versionNo + 1 : 1,
        supersedesId: prior?.id ?? null,
        numericInterpretationKind: policyNumericKind || null,
        relativeUncertaintyPercent: policyNumericKind === 'NUMERIC_RELATIVE_UNCERTAINTY' ? policyRelPercent.trim() : null,
        relativeUncertaintyAtZero: policyNumericKind === 'NUMERIC_RELATIVE_UNCERTAINTY' && policyRelAtZero,
        belowLimit: policyBelowLimit,
        ndThresholdKind: policyNdKind || null,
        effectiveFrom: toIso(policyEffectiveFrom),
        effectiveTo: policyEffectiveTo ? toIso(policyEffectiveTo) : null,
        evidenceRef: policyEvidenceRef.trim() || null,
        note: policyNote.trim() || null,
      };
      await api('/api/residue-method-policies', { method: 'POST', body: JSON.stringify(payload) });
      setReload(n => n + 1);
    }, 'Analytical method policy published.');
  }

  function loadSubstanceIntoMatrix(substanceId: string) {
    setSelectedSubstanceId(substanceId);
    const latest = factors
      .filter(x => x.commodityId === matrixCommodityId && x.substanceId === substanceId)
      .sort((a, b) => b.versionNo - a.versionNo)[0];
    if (!latest) {
      setResidueDefinition('');
      setDecimalPlaces('4');
      setCellValues({});
      setCellAdvanced({});
      setMassOverrides([]);
      return;
    }
    setResidueDefinition(latest.residueDefinition);
    setDecimalPlaces(String(latest.decimalPlaces));
    const vals: Record<string, string> = {};
    const adv: Record<string, { semantics: string; anchorStage: string; conditions: string; homogeneousMixing: boolean }> = {};
    for (const path of CHEMICAL_MATRIX_PATHS) {
      const step = latest.steps.find(s => stepPathKey(s) === path.key);
      if (step) {
        vals[path.key] = formatFactorCell(step);
        adv[path.key] = {
          semantics: step.factorSemantics,
          anchorStage: step.anchorStage ?? '',
          conditions: step.conditions,
          homogeneousMixing: step.homogeneousMixing,
        };
      }
    }
    setCellValues(vals);
    setCellAdvanced(adv);
    setMassOverrides(latest.massOverrides ?? []);
  }

  async function publishSubstanceFactor(event: FormEvent) {
    event.preventDefault();
    if (!allowed || !matrixCommodityId || !selectedSubstanceId) return;
    await action.run(async () => {
      if (!factorAsReceived) throw new Error('Confirm mg/kg as-received convention.');
      const dp = Number(decimalPlaces);
      if (!Number.isInteger(dp) || dp < 0 || dp > 18) throw new Error('Decimal places must be 0..18.');
      const steps: ResidueProcessStep[] = [];
      for (const path of CHEMICAL_MATRIX_PATHS) {
        const raw = cellValues[path.key] ?? '';
        if (!raw.trim()) continue;
        const parsed = parseFactorCellInput(raw);
        if (!parsed) throw new Error(`Invalid factor in ${path.label}. Enter a scalar like 0.5 or range like 0.4..0.6.`);
        const adv = cellAdvanced[path.key];
        const semantics = adv?.semantics || 'STEP_CONCENTRATION';
        if (semantics === 'CUMULATIVE_CONCENTRATION' && !adv?.anchorStage) {
          throw new Error(`Choose cumulative anchor stage for ${path.label}.`);
        }
        steps.push({
          id: crypto.randomUUID(),
          process: path.process,
          inputStage: path.inputStage,
          outputStage: path.outputStage,
          outputFraction: path.outputFraction,
          conditions: adv?.conditions?.trim() || 'UNCONDITIONAL',
          factorLower: parsed.lower,
          factorUpper: parsed.upper,
          factorSemantics: semantics,
          anchorStage: semantics === 'CUMULATIVE_CONCENTRATION' ? adv.anchorStage : null,
          homogeneousMixing: adv?.homogeneousMixing ?? false,
        });
      }
      if (!steps.length && !massOverrides.length) {
        throw new Error('Provide at least one processing factor or mass override.');
      }
      const prior = factors
        .filter(x => x.commodityId === matrixCommodityId && x.substanceId === selectedSubstanceId)
        .sort((a, b) => b.versionNo - a.versionNo)[0];
      const payload: SubstanceFactorVersion = {
        id: crypto.randomUUID(),
        companyId: null,
        commodityId: matrixCommodityId,
        substanceId: selectedSubstanceId,
        versionNo: prior ? prior.versionNo + 1 : 1,
        supersedesId: prior?.id ?? null,
        residueDefinition: residueDefinition.trim(),
        unit: 'mg/kg',
        decimalPlaces: dp,
        steps,
        massOverrides,
        asReceivedConfirmed: true,
        effectiveFrom: toIso(factorEffectiveFrom),
        effectiveTo: factorEffectiveTo ? toIso(factorEffectiveTo) : null,
        evidenceRef: factorEvidenceRef.trim() || null,
        note: factorNote.trim() || null,
      };
      await api('/api/residue-substance-factors', { method: 'POST', body: JSON.stringify(payload) });
      setReload(n => n + 1);
    }, 'System substance processing factors published.');
  }

  async function publishPack(event: FormEvent) {
    event.preventDefault();
    if (!allowed) return;
    await action.run(async () => {
      if (!packAsReceived || !packConfirmed) throw new Error('Confirm as-received convention and complete pack review.');
      if (!packFactorIds.length) throw new Error('Select at least one substance factor for the pack.');
      const code = packCode.trim();
      const prior = packs.filter(x => x.code === code).sort((a, b) => b.versionNo - a.versionNo)[0];
      const payload = {
        id: crypto.randomUUID(),
        code,
        commodityId: packCommodityId,
        versionNo: prior ? prior.versionNo + 1 : 1,
        supersedesId: prior?.id ?? null,
        massDefaultVersionId: packMassDefaultId,
        methodPolicyVersionIds: packMethodPolicyIds,
        factorVersionIds: packFactorIds,
        asReceivedConfirmed: true,
        effectiveFrom: toIso(packEffectiveFrom),
        effectiveTo: packEffectiveTo ? toIso(packEffectiveTo) : null,
        evidenceRef: packEvidenceRef.trim(),
        applicabilityStatement: packApplicability.trim(),
        reviewedBy: packReviewedBy.trim(),
        reviewAuthority: packAuthority.trim(),
        reviewedAt: toIso(packReviewedAt),
      };
      await api('/api/residue-packs', { method: 'POST', body: JSON.stringify(payload) });
      setPackConfirmed(false);
      setReload(n => n + 1);
    }, 'Commodity residue policy pack published.');
  }

  if (!allowed) return null;

  const packSeries = groupVersionSeries(packs, x => x.code);
  const commodityMassDefaults = massDefaults.filter(x => x.commodityId === packCommodityId);
  const commodityFactors = factors.filter(x => x.commodityId === packCommodityId);
  const latestMethodPolicies = groupVersionSeries(methodPolicies, x => x.methodId).flatMap(g => g.tips);

  return (
    <section className="panel residue-rule-maintenance" aria-labelledby="residue-rules-title">
      <h2 id="residue-rules-title">Composable residue policy packs</h2>
      <p>Configure mass-conservation defaults, controlled analytical methods, 5-factor substance matrices, and versioned commodity policy packs (mg/kg as received).</p>
      {loading && <p role="status">Loading residue policy catalog…</p>}
      {error && <div className="notice error" role="alert">{error}<button type="button" className="secondary" onClick={() => setReload(v => v + 1)}>Retry loading policy catalog</button></div>}
      <Feedback {...action} />

      <div role="tablist" aria-label="Residue policy layers" className="residue-toolbar">
        <button type="button" role="tab" aria-selected={tab === 'mass'} className={tab === 'mass' ? '' : 'secondary'} onClick={() => setTab('mass')}>Mass-Conservation Defaults</button>
        <button type="button" role="tab" aria-selected={tab === 'methods'} className={tab === 'methods' ? '' : 'secondary'} onClick={() => setTab('methods')}>Analytical Methods &amp; Lab Policies</button>
        <button type="button" role="tab" aria-selected={tab === 'factors'} className={tab === 'factors' ? '' : 'secondary'} onClick={() => setTab('factors')}>Processing Factors Matrix</button>
        <button type="button" role="tab" aria-selected={tab === 'packs'} className={tab === 'packs' ? '' : 'secondary'} onClick={() => setTab('packs')}>Commodity Policy Packs</button>
      </div>

      {tab === 'mass' && (
        <section role="tabpanel" aria-label="Mass-Conservation Defaults">
          <h3>Commodity mass-conservation defaults (factor = 1)</h3>
          <form onSubmit={publishMassDefault}>
            <div className="ledger-form-grid">
              <label>Mass default commodity<select required value={massCommodityId} onChange={e => setMassCommodityId(e.target.value)}><option value="">Choose commodity</option>{commodities.map(c => <option key={c.id} value={c.id}>{c.code}: {c.name}</option>)}</select></label>
              <label>Mass default effective from<input required type="datetime-local" value={massEffectiveFrom} onChange={e => setMassEffectiveFrom(e.target.value)} /></label>
              <label>Mass default effective until (optional)<input type="datetime-local" value={massEffectiveTo} onChange={e => setMassEffectiveTo(e.target.value)} /></label>
              <label>Evidence reference (optional)<input value={massEvidenceRef} onChange={e => setMassEvidenceRef(e.target.value)} /></label>
              <label>Note (optional)<input value={massNote} onChange={e => setMassNote(e.target.value)} /></label>
            </div>
            <p>{massSteps.length} mass-conservation paths configured (BLENDING, BAGGING, MERGE, CUSTODY_INGRESS, CUSTODY_WITHDRAW; factor 1).</p>
            <label className="checkbox-label">
              <input type="checkbox" checked={massSteps.every(s => s.homogeneousMixing)} onChange={e => setMassSteps(curr => curr.map(s => ({ ...s, homogeneousMixing: e.target.checked })))} />
              Enable homogeneous mixing across mass-conservation steps
            </label>
            <button type="submit" disabled={action.busy || !massCommodityId}>Publish mass defaults</button>
          </form>
          {massDefaults.length > 0 && (
            <ul>{massDefaults.map(md => <li key={md.id}>{itemName(commodities, md.commodityId)} · v{md.versionNo} · {md.steps.length} steps · {effectiveWindowLabel(md)}</li>)}</ul>
          )}
        </section>
      )}

      {tab === 'methods' && (
        <section role="tabpanel" aria-label="Analytical Methods & Lab Policies">
          <h3>Controlled analytical method catalog</h3>
          <form onSubmit={createMethod} className="ledger-form-grid">
            <label>Method code<input required value={newMethodCode} onChange={e => setNewMethodCode(e.target.value)} placeholder="e.g. LC-MS/MS" /></label>
            <label>Display name<input required value={newMethodName} onChange={e => setNewMethodName(e.target.value)} placeholder="Liquid Chromatography-Tandem MS" /></label>
            <button type="submit" disabled={action.busy}>Add analytical method</button>
          </form>
          <ul>
            {methods.map(m => (
              <li key={m.id}>
                <strong>{m.code}</strong> · {m.displayName} · {m.isActive ? 'Active' : 'Inactive'}{' '}
                <button type="button" className="secondary" disabled={action.busy} onClick={() => void toggleMethodStatus(m)}>
                  {m.isActive ? 'Deactivate' : 'Activate'} {m.code}
                </button>
              </li>
            ))}
          </ul>
          <h3>Analytical method interpretation policies</h3>
          <form onSubmit={publishMethodPolicy}>
            <div className="ledger-form-grid">
              <label>Policy analytical method<select required value={policyMethodId} onChange={e => setPolicyMethodId(e.target.value)}><option value="">Choose active method</option>{methods.filter(m => m.isActive).map(m => <option key={m.id} value={m.id}>{m.code} · {m.displayName}</option>)}</select></label>
              <label>Numeric results<select value={policyNumericKind} onChange={e => setPolicyNumericKind(e.target.value)}><option value="">Not supported</option><option value="NUMERIC_ABSOLUTE_UNCERTAINTY">Absolute uncertainty</option><option value="NUMERIC_RELATIVE_UNCERTAINTY">Relative uncertainty</option></select></label>
              {policyNumericKind === 'NUMERIC_RELATIVE_UNCERTAINTY' && (
                <>
                  <label>Relative uncertainty (%)<input required inputMode="decimal" value={policyRelPercent} onChange={e => setPolicyRelPercent(e.target.value)} /></label>
                  <label className="checkbox-label"><input type="checkbox" checked={policyRelAtZero} onChange={e => setPolicyRelAtZero(e.target.checked)} /> Relative uncertainty at numeric zero</label>
                </>
              )}
              <label className="checkbox-label"><input type="checkbox" checked={policyBelowLimit} onChange={e => setPolicyBelowLimit(e.target.checked)} /> Support below-limit results</label>
              <label>ND threshold<select value={policyNdKind} onChange={e => setPolicyNdKind(e.target.value)}><option value="">Not supported</option><option value="REPORTING_THRESHOLD">Reporting threshold</option><option value="LOD">LOD</option><option value="LOQ">LOQ</option></select></label>
              <label>Method policy effective from<input required type="datetime-local" value={policyEffectiveFrom} onChange={e => setPolicyEffectiveFrom(e.target.value)} /></label>
              <label>Method policy effective until (optional)<input type="datetime-local" value={policyEffectiveTo} onChange={e => setPolicyEffectiveTo(e.target.value)} /></label>
              <label>Method policy evidence reference (optional)<input value={policyEvidenceRef} onChange={e => setPolicyEvidenceRef(e.target.value)} /></label>
              <label>Method policy note (optional)<input value={policyNote} onChange={e => setPolicyNote(e.target.value)} /></label>
            </div>
            <button type="submit" disabled={action.busy || !policyMethodId}>Publish method policy</button>
          </form>
          {methodPolicies.length > 0 && (
            <ul>{methodPolicies.map(mp => <li key={mp.id}>{mp.methodCode} v{mp.versionNo} · {mp.numericInterpretationKind || 'No numeric'} · {mp.belowLimit ? '<limit' : 'no <limit'} · {mp.ndThresholdKind || 'no ND'} · {effectiveWindowLabel(mp)}</li>)}</ul>
          )}
        </section>
      )}

      {tab === 'factors' && (
        <section role="tabpanel" aria-label="Processing Factors Matrix">
          <h3>System substance 5-factor processing matrix</h3>
          <div className="ledger-form-grid">
            <label>Matrix commodity<select value={matrixCommodityId} onChange={e => { setMatrixCommodityId(e.target.value); setSelectedSubstanceId(''); }}><option value="">Choose commodity</option>{commodities.map(c => <option key={c.id} value={c.id}>{c.code}: {c.name}</option>)}</select></label>
            <label>Matrix substance<select value={selectedSubstanceId} disabled={!matrixCommodityId} onChange={e => loadSubstanceIntoMatrix(e.target.value)}><option value="">Choose substance</option>{substances.map(s => <option key={s.id} value={s.id}>{s.code}: {s.name}</option>)}</select></label>
          </div>
          {matrixCommodityId && (
            <div className="table-scroll">
              <table className="residue-rule-table">
                <thead>
                  <tr>
                    <th>Substance</th>
                    <th>Latest version</th>
                    {CHEMICAL_MATRIX_PATHS.map(p => <th key={p.key}>{p.label}</th>)}
                  </tr>
                </thead>
                <tbody>
                  {substances.map(sub => {
                    const latest = factors.filter(f => f.commodityId === matrixCommodityId && f.substanceId === sub.id).sort((a, b) => b.versionNo - a.versionNo)[0];
                    return (
                      <tr key={sub.id}>
                        <td><button type="button" className="secondary" onClick={() => loadSubstanceIntoMatrix(sub.id)}>{sub.code} · {sub.name}</button></td>
                        <td>{latest ? `v${latest.versionNo} (${latest.residueDefinition})` : 'Not set'}</td>
                        {CHEMICAL_MATRIX_PATHS.map(path => {
                          const step = latest?.steps.find(s => stepPathKey(s) === path.key);
                          return <td key={path.key}>{step ? formatFactorCell(step) : '—'}</td>;
                        })}
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
          )}
          {matrixCommodityId && selectedSubstanceId && (
            <form onSubmit={publishSubstanceFactor}>
              <h4>Edit factors for {itemName(substances, selectedSubstanceId)}</h4>
              <div className="ledger-form-grid">
                <label>Residue definition<input required value={residueDefinition} onChange={e => setResidueDefinition(e.target.value)} /></label>
                <label>Outward precision (decimal places)<input required type="number" min="0" max="18" value={decimalPlaces} onChange={e => setDecimalPlaces(e.target.value)} /></label>
                <label>Factor effective from<input required type="datetime-local" value={factorEffectiveFrom} onChange={e => setFactorEffectiveFrom(e.target.value)} /></label>
                <label>Factor effective until (optional)<input type="datetime-local" value={factorEffectiveTo} onChange={e => setFactorEffectiveTo(e.target.value)} /></label>
                <label>Factor evidence reference (optional)<input value={factorEvidenceRef} onChange={e => setFactorEvidenceRef(e.target.value)} /></label>
                <label>Factor note (optional)<input value={factorNote} onChange={e => setFactorNote(e.target.value)} /></label>
              </div>
              <div className="ledger-form-grid">
                {CHEMICAL_MATRIX_PATHS.map(path => (
                  <div key={path.key}>
                    <label>{path.label} (scalar or low..high)<input value={cellValues[path.key] ?? ''} onChange={e => setCellValues(curr => ({ ...curr, [path.key]: e.target.value }))} placeholder="e.g. 0.5 or 0.4..0.6" /></label>
                    <details>
                      <summary>Advanced: {path.label}</summary>
                      <label>Semantics<select value={cellAdvanced[path.key]?.semantics || 'STEP_CONCENTRATION'} onChange={e => setCellAdvanced(curr => ({ ...curr, [path.key]: { semantics: e.target.value, anchorStage: curr[path.key]?.anchorStage || '', conditions: curr[path.key]?.conditions || 'UNCONDITIONAL', homogeneousMixing: curr[path.key]?.homogeneousMixing ?? false } }))}><option value="STEP_CONCENTRATION">STEP_CONCENTRATION</option><option value="CUMULATIVE_CONCENTRATION">CUMULATIVE_CONCENTRATION</option></select></label>
                      {cellAdvanced[path.key]?.semantics === 'CUMULATIVE_CONCENTRATION' && (
                        <label>Anchor stage<select value={cellAdvanced[path.key]?.anchorStage || ''} onChange={e => setCellAdvanced(curr => ({ ...curr, [path.key]: { ...curr[path.key], anchorStage: e.target.value } }))}><option value="">Choose anchor</option>{stages.map(st => <option key={st}>{st}</option>)}</select></label>
                      )}
                      <label>Conditions<input value={cellAdvanced[path.key]?.conditions ?? 'UNCONDITIONAL'} onChange={e => setCellAdvanced(curr => ({ ...curr, [path.key]: { semantics: curr[path.key]?.semantics || 'STEP_CONCENTRATION', anchorStage: curr[path.key]?.anchorStage || '', conditions: e.target.value, homogeneousMixing: curr[path.key]?.homogeneousMixing ?? false } }))} /></label>
                    </details>
                  </div>
                ))}
              </div>
              <details>
                <summary>Per-substance mass-step overrides ({massOverrides.length})</summary>
                <button type="button" className="secondary" onClick={() => setMassOverrides(curr => [...curr, { id: crypto.randomUUID(), process: 'BLENDING', ...massProcessPaths('BLENDING')[0], conditions: 'UNCONDITIONAL', factorLower: '1', factorUpper: '1', factorSemantics: 'STEP_CONCENTRATION', anchorStage: null, homogeneousMixing: true }])}>Add mass override</button>
                {massOverrides.map((ov, idx) => (
                  <div key={ov.id} className="ledger-form-grid">
                    <label>Override process<select value={ov.process} onChange={e => { const p = e.target.value; const first = massProcessPaths(p)[0]; setMassOverrides(curr => curr.map((item, i) => i === idx ? { ...item, process: p, ...first } : item)); }}><option value="BLENDING">BLENDING</option><option value="BAGGING">BAGGING</option><option value="MERGE">MERGE</option><option value="CUSTODY_INGRESS">CUSTODY_INGRESS</option><option value="CUSTODY_WITHDRAW">CUSTODY_WITHDRAW</option></select></label>
                    <label>Override factor lower<input value={ov.factorLower} onChange={e => setMassOverrides(curr => curr.map((item, i) => i === idx ? { ...item, factorLower: e.target.value } : item))} /></label>
                    <label>Override factor upper<input value={ov.factorUpper} onChange={e => setMassOverrides(curr => curr.map((item, i) => i === idx ? { ...item, factorUpper: e.target.value } : item))} /></label>
                    <button type="button" className="secondary" onClick={() => setMassOverrides(curr => curr.filter((_, i) => i !== idx))}>Remove override</button>
                  </div>
                ))}
              </details>
              <label className="checkbox-label"><input type="checkbox" required checked={factorAsReceived} onChange={e => setFactorAsReceived(e.target.checked)} /> I confirm concentrations are mg/kg as received at each physical stage.</label>
              <button type="submit" disabled={action.busy}>Publish substance factors</button>
            </form>
          )}
        </section>
      )}

      {tab === 'packs' && (
        <section role="tabpanel" aria-label="Commodity Policy Packs">
          <h3>Publish commodity policy pack</h3>
          <form onSubmit={publishPack}>
            <div className="ledger-form-grid">
              <label>Pack code<input required value={packCode} onChange={e => setPackCode(e.target.value)} placeholder="e.g. PADDY_RICE_STANDARD" /></label>
              <label>Pack commodity<select required value={packCommodityId} onChange={e => { setPackCommodityId(e.target.value); setPackMassDefaultId(''); setPackFactorIds([]); }}><option value="">Choose commodity</option>{commodities.map(c => <option key={c.id} value={c.id}>{c.code}: {c.name}</option>)}</select></label>
              <label>Mass-conservation default<select required value={packMassDefaultId} onChange={e => setPackMassDefaultId(e.target.value)}><option value="">Choose mass default</option>{commodityMassDefaults.map(md => <option key={md.id} value={md.id}>v{md.versionNo} · {md.steps.length} steps ({effectiveWindowLabel(md)})</option>)}</select></label>
            </div>
            <fieldset>
              <legend>Pin analytical method policies</legend>
              {latestMethodPolicies.map(mp => (
                <label key={mp.id} className="checkbox-label">
                  <input type="checkbox" checked={packMethodPolicyIds.includes(mp.id)} onChange={e => setPackMethodPolicyIds(curr => e.target.checked ? [...curr, mp.id] : curr.filter(id => id !== mp.id))} />
                  {mp.methodCode} v{mp.versionNo} ({mp.numericInterpretationKind || 'no numeric'})
                </label>
              ))}
            </fieldset>
            <fieldset>
              <legend>Pin system substance factors</legend>
              {commodityFactors.map(sf => (
                <label key={sf.id} className="checkbox-label">
                  <input type="checkbox" checked={packFactorIds.includes(sf.id)} onChange={e => setPackFactorIds(curr => e.target.checked ? [...curr, sf.id] : curr.filter(id => id !== sf.id))} />
                  {itemName(substances, sf.substanceId)} · v{sf.versionNo} ({sf.residueDefinition})
                </label>
              ))}
            </fieldset>
            <div className="ledger-form-grid">
              <label>Pack effective from<input required type="datetime-local" value={packEffectiveFrom} onChange={e => setPackEffectiveFrom(e.target.value)} /></label>
              <label>Pack effective until (optional)<input type="datetime-local" value={packEffectiveTo} onChange={e => setPackEffectiveTo(e.target.value)} /></label>
              <label>Pack evidence reference<input required value={packEvidenceRef} onChange={e => setPackEvidenceRef(e.target.value)} /></label>
              <label>Pack applicability statement<textarea required value={packApplicability} onChange={e => setPackApplicability(e.target.value)} /></label>
              <label>Pack reviewer<input required value={packReviewedBy} onChange={e => setPackReviewedBy(e.target.value)} /></label>
              <label>Pack review authority<input required value={packAuthority} onChange={e => setPackAuthority(e.target.value)} /></label>
              <label>Pack reviewed at<input required type="datetime-local" value={packReviewedAt} onChange={e => setPackReviewedAt(e.target.value)} /></label>
            </div>
            <label className="checkbox-label"><input type="checkbox" required checked={packAsReceived} onChange={e => { setPackAsReceived(e.target.checked); setPackConfirmed(false); }} /> I confirm concentrations are mg/kg as received at each physical stage.</label>
            <label className="checkbox-label"><input type="checkbox" required checked={packConfirmed} onChange={e => setPackConfirmed(e.target.checked)} /> I reviewed the complete commodity policy pack, evidence and effective period.</label>
            <button type="submit" disabled={action.busy || !packConfirmed || !packAsReceived}>Publish commodity policy pack</button>
          </form>
          <h3>Published commodity policy packs</h3>
          {!packSeries.length ? <p className="empty">No commodity policy packs published yet.</p> : (
            <ul>
              {packSeries.map(series => (
                <li key={series.key}>
                  <strong>{series.tips[0].code}</strong> · {itemName(commodities, series.tips[0].commodityId)} · latest v{series.tips[0].versionNo} · {series.tips[0].factors.length} substances · {series.tips[0].methodPolicies.length} methods · {effectiveWindowLabel(series.tips[0])}
                </li>
              ))}
            </ul>
          )}
        </section>
      )}
    </section>
  );
}

async function loadAll<T>(path: string): Promise<T[]> {
  const items: T[] = [];
  for (let page = 1; ; page++) {
    const result = await api<{ items: T[]; hasMore: boolean }>(`${path}?page=${page}&pageSize=100`);
    items.push(...result.items);
    if (!result.hasMore) return items;
  }
}
