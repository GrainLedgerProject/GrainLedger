import { useEffect, useState, type FormEvent } from 'react';
import { api, errorMessage } from './api';
import { Feedback, useAction } from './ledger-ui';
import {
  CHEMICAL_MATRIX_PATHS,
  effectiveWindowLabel,
  formatFactorCell,
  groupVersionSeries,
  parseFactorCellInput,
  stepPathKey,
  type PackAdoptionDetail,
  type PolicyPackDetail,
  type ResidueProcessStep,
  type SubstanceFactorVersion,
} from './residueProfiles';

type CatalogItem = { id: string; code: string; name: string };
const toIso = (value: string) => (value ? new Date(value).toISOString() : '');

export function CompanyResiduePolicies({ active, allowed, companyId }: { active: boolean; allowed: boolean; companyId: string }) {
  const [packs, setPacks] = useState<PolicyPackDetail[]>([]);
  const [adoptions, setAdoptions] = useState<PackAdoptionDetail[]>([]);
  const [substances, setSubstances] = useState<CatalogItem[]>([]);
  const [commodities, setCommodities] = useState<CatalogItem[]>([]);
  const [loading, setLoading] = useState(false);
  const [error, setError] = useState('');
  const [reload, setReload] = useState(0);
  const action = useAction();

  // Shared company adoption review envelope
  const [effectiveFrom, setEffectiveFrom] = useState('');
  const [effectiveTo, setEffectiveTo] = useState('');
  const [evidenceRef, setEvidenceRef] = useState('');
  const [applicabilityStatement, setApplicabilityStatement] = useState('');
  const [reviewedBy, setReviewedBy] = useState('');
  const [reviewAuthority, setReviewAuthority] = useState('');
  const [reviewedAt, setReviewedAt] = useState('');
  const [confirmed, setConfirmed] = useState(false);

  // Inline single-cell company override editor state
  const [editingCell, setEditingCell] = useState<{ adoption: PackAdoptionDetail; substanceId: string; pathKey: string; label: string } | null>(null);
  const [overrideInput, setOverrideInput] = useState('');
  const [overrideAsReceived, setOverrideAsReceived] = useState(false);
  const [pendingOverride, setPendingOverride] = useState<{ factor: SubstanceFactorVersion; adoptionId: string } | null>(null);

  useEffect(() => {
    setConfirmed(false);
    setEditingCell(null);
    setPendingOverride(null);
  }, [companyId]);

  useEffect(() => {
    if (!active || !allowed || !companyId) return;
    let current = true;
    setLoading(true);
    setError('');
    void Promise.all([
      api<{ items: PolicyPackDetail[] }>('/api/residue-packs'),
      api<{ items: PackAdoptionDetail[] }>('/api/residue-pack-adoptions'),
      loadCatalog('/api/active-substances'),
      loadCatalog('/api/commodities'),
    ])
      .then(([pk, ad, sub, com]) => {
        if (!current) return;
        setPacks(pk.items);
        setAdoptions(ad.items.filter(x => x.companyId === companyId));
        setSubstances(sub);
        setCommodities(com);
      })
      .catch(cause => { if (current) setError(errorMessage(cause)); })
      .finally(() => { if (current) setLoading(false); });
    return () => { current = false; };
  }, [active, allowed, companyId, reload]);

  if (!allowed) return <div className="notice error" role="alert">Your account cannot manage company residue policies.</div>;

  const name = (items: CatalogItem[], id: string) => {
    const found = items.find(x => x.id === id);
    return found ? `${found.code} · ${found.name}` : id;
  };

  const packSeries = groupVersionSeries(packs, x => x.code);
  const adoptionSeries = groupVersionSeries(adoptions, x => x.packCode);

  async function adoptOrUpgradePack(pack: PolicyPackDetail, currentAdoption?: PackAdoptionDetail, nextOverrideIds?: string[], adoptionId: string = crypto.randomUUID()) {
    if (!confirmed) throw new Error('Complete and confirm the company adoption review fields first.');
    const overrideIds = nextOverrideIds ?? currentAdoption?.overrideFactorVersionIds ?? [];
    await api('/api/residue-pack-adoptions', {
      method: 'POST',
      body: JSON.stringify({
        id: adoptionId,
        companyId,
        packCode: pack.code,
        packVersionId: pack.id,
        versionNo: currentAdoption ? currentAdoption.versionNo + 1 : 1,
        supersedesId: currentAdoption?.id ?? null,
        overrideFactorVersionIds: overrideIds,
        effectiveFrom: toIso(effectiveFrom),
        effectiveTo: effectiveTo ? toIso(effectiveTo) : null,
        evidenceRef: (evidenceRef || pack.evidenceRef).trim(),
        applicabilityStatement: (applicabilityStatement || pack.applicabilityStatement).trim(),
        reviewedBy: reviewedBy.trim(),
        reviewAuthority: reviewAuthority.trim(),
        reviewedAt: toIso(reviewedAt),
      }),
    });
    setConfirmed(false);
    setReload(n => n + 1);
  }

  async function saveCellOverride(event: FormEvent) {
    event.preventDefault();
    if (!editingCell) return;
    await action.run(async () => {
      if (!overrideAsReceived) throw new Error('Confirm mg/kg as-received convention.');
      if (!confirmed) throw new Error('Complete and confirm the company adoption review fields above.');
      const parsed = parseFactorCellInput(overrideInput);
      if (!parsed) throw new Error('Enter a scalar factor like 0.5 or range like 0.4..0.6.');
      if (!effectiveFrom || !reviewedAt || !reviewedBy.trim() || !reviewAuthority.trim() ||
          !(evidenceRef || editingCell.adoption.pack?.evidenceRef)?.trim() ||
          !(applicabilityStatement || editingCell.adoption.pack?.applicabilityStatement)?.trim()) {
        throw new Error('Complete the company adoption review fields above.');
      }
      const { adoption, substanceId, pathKey } = editingCell;
      const pack = adoption.pack;
      if (!pack) throw new Error('Adopted pack details unavailable.');
      const sysFactor = pack.factors.find(f => f.substanceId === substanceId);
      const prevOverride = adoption.overrides.find(f => f.substanceId === substanceId);
      const baseFactor = prevOverride ?? sysFactor;
      if (!baseFactor) throw new Error('Substance factor not found in pack.');
      const pathDef = CHEMICAL_MATRIX_PATHS.find(p => p.key === pathKey);
      if (!pathDef) throw new Error('Unsupported matrix path.');

      const history = await api<{ items: SubstanceFactorVersion[] }>(`/api/residue-substance-factors?commodityId=${encodeURIComponent(pack.commodityId)}&substanceId=${encodeURIComponent(substanceId)}`);
      const series = history.items.filter(f => f.companyId === companyId && f.commodityId === pack.commodityId && f.substanceId === substanceId);
      const latest = series.reduce<SubstanceFactorVersion | undefined>((tip, factor) => !tip || factor.versionNo > tip.versionNo ? factor : tip, undefined);
      if (pendingOverride) {
        const adopted = await api<{ items: PackAdoptionDetail[] }>('/api/residue-pack-adoptions');
        if (adopted.items.some(item => item.id === pendingOverride.adoptionId && item.companyId === companyId)) {
          setPendingOverride(null);
          setConfirmed(false);
          setReload(n => n + 1);
          setEditingCell(null);
          setOverrideInput('');
          setOverrideAsReceived(false);
          return;
        }
      }
      const previousStep = baseFactor.steps.find(s => stepPathKey(s) === pathKey);
      const remainingSteps = baseFactor.steps.filter(s => s !== previousStep);
      const updatedStep: ResidueProcessStep = {
        process: pathDef.process,
        inputStage: pathDef.inputStage,
        outputStage: pathDef.outputStage,
        outputFraction: pathDef.outputFraction,
        conditions: 'UNCONDITIONAL',
        factorSemantics: 'STEP_CONCENTRATION',
        anchorStage: null,
        homogeneousMixing: false,
        ...previousStep,
        id: crypto.randomUUID(),
        factorLower: parsed.lower,
        factorUpper: parsed.upper,
      };

      const overrideFactor: SubstanceFactorVersion = {
        id: pendingOverride?.factor.id ?? crypto.randomUUID(),
        companyId,
        commodityId: pack.commodityId,
        substanceId,
        versionNo: latest ? latest.versionNo + 1 : 1,
        supersedesId: latest?.id ?? null,
        residueDefinition: baseFactor.residueDefinition,
        unit: 'mg/kg',
        decimalPlaces: baseFactor.decimalPlaces,
        steps: [...remainingSteps, updatedStep],
        note: baseFactor.note,
        massOverrides: baseFactor.massOverrides ?? [],
        asReceivedConfirmed: true,
        effectiveFrom: toIso(effectiveFrom),
        effectiveTo: effectiveTo ? toIso(effectiveTo) : null,
        evidenceRef: (evidenceRef || pack.evidenceRef).trim(),
        applicabilityStatement: (applicabilityStatement || pack.applicabilityStatement).trim(),
        reviewedBy: reviewedBy.trim(),
        reviewAuthority: reviewAuthority.trim(),
        reviewedAt: toIso(reviewedAt),
      };

      const published = pendingOverride && series.find(f => f.id === pendingOverride.factor.id);
      if (published && (pendingOverride.factor.steps.find(s => stepPathKey(s) === pathKey)?.factorLower !== parsed.lower ||
          pendingOverride.factor.steps.find(s => stepPathKey(s) === pathKey)?.factorUpper !== parsed.upper)) {
        throw new Error('The factor was already published. Restore its original value to finish the adoption.');
      }
      const factor = published ?? overrideFactor;
      const adoptionId = pendingOverride?.adoptionId ?? crypto.randomUUID();
      setPendingOverride({ factor, adoptionId });
      if (!published) await api('/api/residue-substance-factors', { method: 'POST', body: JSON.stringify(factor) });
      const nextOverrides = [
        ...adoption.overrideFactorVersionIds.filter(id => id !== prevOverride?.id),
        factor.id,
      ];
      await adoptOrUpgradePack(pack, adoption, nextOverrides, adoptionId);
      setPendingOverride(null);
      setEditingCell(null);
      setOverrideInput('');
      setOverrideAsReceived(false);
    }, 'Company factor override published and pinned to pack adoption.');
  }

  return (
    <div className="residue-company-policies">
      <header className="page-heading">
        <span className="eyebrow">COMPANY RESIDUE POLICY</span>
        <h1>Commodity residue policy packs</h1>
        <p className="muted">Review and adopt a commodity policy pack, upgrade when a new pack version is released, or apply company overrides for specific substance processing cells.</p>
      </header>
      {loading && <p role="status">Loading residue policy packs…</p>}
      {error && <div className="notice error" role="alert">{error}<button type="button" className="secondary" onClick={() => setReload(v => v + 1)}>Retry loading packs</button></div>}
      <Feedback {...action} />

      <fieldset aria-label="Company adoption review">
        <legend>Company adoption review</legend>
        <div className="ledger-form-grid">
          <label>Effective from<input type="datetime-local" value={effectiveFrom} onChange={e => setEffectiveFrom(e.target.value)} /></label>
          <label>Effective until (optional)<input type="datetime-local" value={effectiveTo} onChange={e => setEffectiveTo(e.target.value)} /></label>
          <label>Adoption evidence reference (optional)<input value={evidenceRef} onChange={e => setEvidenceRef(e.target.value)} /></label>
          <label>Adoption applicability statement (optional)<input value={applicabilityStatement} onChange={e => setApplicabilityStatement(e.target.value)} /></label>
          <label>Adoption reviewer<input value={reviewedBy} onChange={e => setReviewedBy(e.target.value)} /></label>
          <label>Review authority<input value={reviewAuthority} onChange={e => setReviewAuthority(e.target.value)} /></label>
          <label>Reviewed at<input type="datetime-local" value={reviewedAt} onChange={e => setReviewedAt(e.target.value)} /></label>
        </div>
        <label className="checkbox-label">
          <input type="checkbox" checked={confirmed} onChange={e => setConfirmed(e.target.checked)} />
          I reviewed the commodity policy pack and confirm this company adoption and effective period.
        </label>
      </fieldset>

      <section className="panel" aria-labelledby="available-packs-title">
        <h2 id="available-packs-title">Available commodity policy packs</h2>
        {!packSeries.length && !loading && <p className="empty">No system commodity policy packs published yet.</p>}
        {packSeries.map(series => {
          const latest = series.tips[0];
          const adopted = adoptionSeries.find(a => a.key === series.key)?.tips[0];
          const upgradeAvailable = adopted && adopted.packVersionId !== latest.id;
          return (
            <article key={series.key} className="notice" aria-label={`Policy pack ${latest.code}`}>
              <h3>{latest.code} · {name(commodities, latest.commodityId)}</h3>
              <p>
                Latest system pack: <strong>v{latest.versionNo}</strong> ({effectiveWindowLabel(latest)}) · {latest.factors.length} substances · {latest.methodPolicies.length} analytical methods
              </p>
              {adopted ? (
                <p>
                  Adopted pack: <strong>v{adopted.pack?.versionNo ?? '?'}</strong> (adoption v{adopted.versionNo}) · {adopted.overrides.length} substance override(s) · {effectiveWindowLabel(adopted)}
                </p>
              ) : (
                <p>Not yet adopted by this company.</p>
              )}
              <div className="admin-form-actions">
                {!adopted && (
                  <button type="button" disabled={action.busy || !!pendingOverride || !confirmed} onClick={() => void action.run(() => adoptOrUpgradePack(latest), `Adopted ${latest.code} v${latest.versionNo}.`)}>
                    Adopt {latest.code} v{latest.versionNo}
                  </button>
                )}
                {upgradeAvailable && (
                  <button type="button" disabled={action.busy || !!pendingOverride || !confirmed} onClick={() => void action.run(() => adoptOrUpgradePack(latest, adopted), `Upgraded ${latest.code} to v${latest.versionNo}.`)}>
                    Upgrade {latest.code} to v{latest.versionNo}
                  </button>
                )}
              </div>

              {adopted?.pack && (
                <div className="table-scroll">
                  <table className="residue-rule-table">
                    <thead>
                      <tr>
                        <th>Substance</th>
                        <th>Source</th>
                        {CHEMICAL_MATRIX_PATHS.map(p => <th key={p.key}>{p.label}</th>)}
                      </tr>
                    </thead>
                    <tbody>
                      {adopted.pack.factors.map(sysFactor => {
                        const ov = adopted.overrides.find(o => o.substanceId === sysFactor.substanceId);
                        const active = ov ?? sysFactor;
                        return (
                          <tr key={sysFactor.substanceId}>
                            <td>{name(substances, sysFactor.substanceId)}</td>
                            <td>{ov ? `Company override v${ov.versionNo}` : 'System default'}</td>
                            {CHEMICAL_MATRIX_PATHS.map(path => {
                              const step = active.steps.find(s => stepPathKey(s) === path.key) ?? sysFactor.steps.find(s => stepPathKey(s) === path.key);
                              return (
                                <td key={path.key}>
                                  <span>{step ? formatFactorCell(step) : '—'}</span>{' '}
                                  <button type="button" className="secondary" aria-label={`Override ${name(substances, sysFactor.substanceId)} · ${path.label} in ${latest.code}`} disabled={action.busy || !!pendingOverride} onClick={() => {
                                    setEditingCell({ adoption: adopted, substanceId: sysFactor.substanceId, pathKey: path.key, label: `${name(substances, sysFactor.substanceId)} · ${path.label}` });
                                    setOverrideInput(step ? formatFactorCell(step) : '');
                                    setOverrideAsReceived(false);
                                  }}>
                                    Override
                                  </button>
                                </td>
                              );
                            })}
                          </tr>
                        );
                      })}
                    </tbody>
                  </table>
                </div>
              )}
            </article>
          );
        })}
      </section>

      {editingCell && (
        <section className="panel" aria-label="Inline company factor override">
          <h3>Override processing factor: {editingCell.label}</h3>
          <form onSubmit={saveCellOverride}>
            <label>Override concentration factor (scalar or low..high)<input required value={overrideInput} onChange={e => setOverrideInput(e.target.value)} /></label>
            <label className="checkbox-label"><input type="checkbox" required checked={overrideAsReceived} onChange={e => setOverrideAsReceived(e.target.checked)} /> I confirm concentrations are mg/kg as received.</label>
            {pendingOverride && <p role="status">The factor may already be published. Retry to finish the adoption. Cancel leaves any published factor in history.</p>}
            <div className="admin-form-actions">
              <button type="submit" disabled={action.busy || !confirmed || !overrideAsReceived}>Save company factor override</button>
              <button type="button" className="secondary" disabled={action.busy} onClick={() => { setPendingOverride(null); setEditingCell(null); }}>Cancel override</button>
            </div>
          </form>
        </section>
      )}
    </div>
  );
}

async function loadCatalog(path: string): Promise<CatalogItem[]> {
  const items: CatalogItem[] = [];
  for (let page = 1; ; page++) {
    const result = await api<{ items: CatalogItem[]; hasMore: boolean }>(`${path}?page=${page}&pageSize=100`);
    items.push(...result.items);
    if (!result.hasMore) return items;
  }
}
