import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError, errorMessage } from './api';
import { PesticideCatalogManager } from './PesticideCatalogManager';

export type PreharvestReview = { id: string; plotSeasonId: string; marketId: string; harvestOn: string;
  status: 'ELIGIBLE_FOR_SAMPLING' | 'REVIEW_REQUIRED' | 'INELIGIBLE'; recordedStatus?: string; sprayCount: number;
  pendingFarmerSubmissionCount: number; incompleteSprayItemCount: number; noSpraysConfirmed: boolean;
  evidenceRef: string; reason: string; reviewedAt: string; findings: string[]; harvestDateSource: string | null };
type Market = { id: string; code: string; name: string };
type Policy = { requireReviewForProcurement: boolean; version: number };
type UseRule = { id: string; marketId: string; substanceId: string; productName: string; productUnit: string; maxAmountPerHa: number; minimumDaysBeforeHarvest: number; decision: string; sourceReference: string; effectiveFrom: string; effectiveTo: string };

export function PreharvestReviewHistory({ plotSeasonId }: { plotSeasonId: string }) {
  const [rows, setRows] = useState<PreharvestReview[]>([]);
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    setRows([]); setError('');
    void api<{ items: PreharvestReview[] }>(`/api/preharvest/reviews?plotSeasonId=${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal })
      .then(result => setRows(result.items))
      .catch(cause => { if (!controller.signal.aborted && !(cause instanceof ApiError && cause.status === 403)) setError(errorMessage(cause)); });
    return () => controller.abort();
  }, [plotSeasonId]);
  if (!rows.length && !error) return null;
  return <section className="panel"><h2>Purchase screening history</h2>
    <p className="muted">These decisions belong to the plot-season. The pesticide declarations below are source evidence; they do not contain the screening decision or a laboratory result.</p>
    {error && <p role="alert" className="notice error">{error}</p>}
    {rows.length > 0 && <ul>{rows.map(row => <li key={row.id}>
      <strong>{row.harvestOn}: {row.status}</strong> · {row.sprayCount} spray declaration(s), {row.incompleteSprayItemCount} incomplete item(s).
      {row.recordedStatus && row.recordedStatus !== row.status && ` Previously recorded as ${row.recordedStatus}; current rules require review.`}
      <div>Planned harvest source: {row.harvestDateSource ?? 'Not recorded'}</div><div>Evidence: {row.evidenceRef}</div><div>Finding: {row.reason}</div>
      {row.findings?.map((finding, index) => <div key={index}>· {finding}</div>)}
    </li>)}</ul>}
  </section>;
}

export function PreharvestPolicyControl() {
  const [policy, setPolicy] = useState<Policy | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  useEffect(() => { void api<Policy>('/api/preharvest/policy').then(setPolicy).catch(e => setError(errorMessage(e))); }, []);
  async function change() {
    if (!policy || busy) return;
    setBusy(true); setError('');
    try { setPolicy(await api<Policy>('/api/preharvest/policy', { method: 'PUT', body: JSON.stringify({ requireReviewForProcurement: !policy.requireReviewForProcurement, expectedVersion: policy.version }) })); }
    catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  return <><section className="panel"><h2>Preharvest purchase screening</h2><p className="muted">A favorable field review qualifies a plot for conditional receipt and sampling. Laboratory evidence is still required for residue assessment.</p>
    {policy && <><p>Review required on every new PRC line: <strong>{policy.requireReviewForProcurement ? 'Yes' : 'No'}</strong></p><button type="button" disabled={busy} onClick={() => void change()}>{busy ? 'Saving…' : policy.requireReviewForProcurement ? 'Disable requirement' : 'Require review for PRC'}</button></>}
    {error && <p role="alert" className="notice error">{error}</p>}
  </section><PreharvestUseRules /><PesticideCatalogManager /></>;
}

function PreharvestUseRules() {
  const [markets, setMarkets] = useState<Market[]>([]);
  const [substances, setSubstances] = useState<{ id: string; name: string }[]>([]);
  const [rules, setRules] = useState<UseRule[]>([]);
  const [marketId, setMarketId] = useState(''); const [substanceId, setSubstanceId] = useState('');
  const [productName, setProductName] = useState(''); const [productUnit, setProductUnit] = useState('L');
  const [maxAmountPerHa, setMaxAmountPerHa] = useState(''); const [minimumDaysBeforeHarvest, setMinimumDaysBeforeHarvest] = useState('');
  const [decision, setDecision] = useState('ALLOWED'); const [sourceReference, setSourceReference] = useState('');
  const [effectiveFrom, setEffectiveFrom] = useState(''); const [effectiveTo, setEffectiveTo] = useState('');
  const [error, setError] = useState(''); const [busy, setBusy] = useState(false);
  useEffect(() => {
    const c = new AbortController();
    void api<{ items: Market[] }>('/api/plot-seasons/market-options', { signal: c.signal })
      .then(result => setMarkets(result.items))
      .catch(e => { if (!c.signal.aborted) setError(current => `${current} Market options: ${errorMessage(e)}`.trim()); });
    void api<{ items: { id: string; name: string }[] }>('/api/active-substances?page=1&pageSize=100', { signal: c.signal })
      .then(result => setSubstances(result.items))
      .catch(e => { if (!c.signal.aborted) setError(current => `${current} Active substances: ${errorMessage(e)}`.trim()); });
    void api<{ items: UseRule[] }>('/api/preharvest/use-rules', { signal: c.signal })
      .then(result => setRules(result.items))
      .catch(e => { if (!c.signal.aborted) setError(current => `${current} Reviewed use rules: ${errorMessage(e)}`.trim()); });
    return () => c.abort();
  }, []);
  async function save(event: FormEvent) { event.preventDefault(); if (busy) return; setBusy(true); setError('');
    try { const row = await api<UseRule>('/api/preharvest/use-rules', { method: 'POST', body: JSON.stringify({
      marketId, substanceId, productName: productName.trim(), productUnit, maxAmountPerHa: Number(maxAmountPerHa),
      minimumDaysBeforeHarvest: Number(minimumDaysBeforeHarvest), decision, sourceReference: sourceReference.trim(),
      effectiveFrom, effectiveTo,
    }) }); setRules(current => [row, ...current]); setProductName(''); setSourceReference(''); }
    catch (e) { setError(errorMessage(e)); } finally { setBusy(false); }
  }
  return <section className="panel"><h2>Reviewed product and market use rules</h2><p className="muted">Customer Manager records a sourced product-use limit and minimum interval for the intended market. These rules screen field history; they are not MRL values or lab measurements. Mark simulated references clearly.</p>
    <form onSubmit={e => void save(e)}><div className="form-columns"><label>Market<select required value={marketId} onChange={e => setMarketId(e.target.value)}><option value="">Select market</option>{markets.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}</select></label><label>Active substance<select required value={substanceId} onChange={e => setSubstanceId(e.target.value)}><option value="">Select substance</option>{substances.map(x => <option key={x.id} value={x.id}>{x.name}</option>)}</select></label></div>
      <div className="form-columns"><label>Exact product name<input required maxLength={300} value={productName} onChange={e => setProductName(e.target.value)} /></label><label>Decision<select value={decision} onChange={e => setDecision(e.target.value)}><option value="ALLOWED">Allowed subject to limits</option><option value="PROHIBITED">Prohibited</option></select></label></div>
      <div className="form-columns"><label>Maximum product amount per ha<input required type="number" min="0.000001" step="any" value={maxAmountPerHa} onChange={e => setMaxAmountPerHa(e.target.value)} /></label><label>Product unit<select value={productUnit} onChange={e => setProductUnit(e.target.value)}><option>L</option><option>ML</option><option>KG</option><option>G</option></select></label></div>
      <label>Minimum days from spraying to harvest<input required type="number" min="0" max="3650" value={minimumDaysBeforeHarvest} onChange={e => setMinimumDaysBeforeHarvest(e.target.value)} /></label>
      <div className="form-columns"><label>Effective from<input required type="date" value={effectiveFrom} onChange={e => setEffectiveFrom(e.target.value)} /></label><label>Effective to<input required type="date" value={effectiveTo} onChange={e => setEffectiveTo(e.target.value)} /></label></div>
      <label>Reviewed source / label version / buyer reference<input required maxLength={1000} value={sourceReference} onChange={e => setSourceReference(e.target.value)} /></label><button disabled={busy}>{busy ? 'Saving…' : 'Add reviewed rule'}</button></form>
    {error && <p role="alert" className="notice error">{error}</p>}
    {rules.length > 0 && <ul>{rules.map(x => <li key={x.id}>{x.productName} · {markets.find(m => m.id === x.marketId)?.name ?? x.marketId} · {x.decision} · max {x.maxAmountPerHa} {x.productUnit}/ha · {x.minimumDaysBeforeHarvest} days · {x.effectiveFrom}–{x.effectiveTo} · {x.sourceReference}</li>)}</ul>}
  </section>;
}

export function PreharvestReviewPanel({ plotSeasonId, selectedId, onSelect, showSelection = true }: {
  plotSeasonId: string; selectedId: string; onSelect: (review: PreharvestReview | null) => void; showSelection?: boolean;
}) {
  const [rows, setRows] = useState<PreharvestReview[]>([]);
  const [result, setResult] = useState<{ status: PreharvestReview['status']; findings: string[] } | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    if (!plotSeasonId) { setRows([]); return; }
    const controller = new AbortController(); setError(''); setRows([]); setResult(null);
    void api<{ items: PreharvestReview[] }>(`/api/preharvest/reviews?plotSeasonId=${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal })
      .then(review => setRows(review.items))
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); });
    return () => controller.abort();
  }, [plotSeasonId]);
  async function check() {
    if (busy) return;
    setBusy(true); setError('');
    try {
      const row = await api<PreharvestReview | { status: PreharvestReview['status']; findings: string[] }>('/api/preharvest/quick-check', {
        method: 'POST', body: JSON.stringify({ plotSeasonId }),
      });
      setResult(row);
      if ('id' in row) {
        setRows(current => [row, ...current]);
        if (row.status === 'ELIGIBLE_FOR_SAMPLING') onSelect(row);
        else onSelect(null);
      } else onSelect(null);
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  return <div className="capture-item-row"><strong>Field screening before purchase</strong><p className="muted small">The system uses the plot-season target market, crop calendar, recorded Farmer declarations and market use rules. This is not an MRL pass or a lab result.</p>
    <button type="button" className="secondary" onClick={() => void check()} disabled={busy}>{busy ? 'Checking…' : 'Check eligibility'}</button>
    {result && <div role="status"><strong>{result.status}</strong><ul>{result.findings.map((finding, index) => <li key={index}>{finding}</li>)}</ul></div>}
    {showSelection && selectedId && rows.some(row => row.id === selectedId) && <p className="muted small">Eligible screening linked to this receipt.</p>}
    {error && <p role="alert" className="notice error">{error}</p>}
  </div>;
}
