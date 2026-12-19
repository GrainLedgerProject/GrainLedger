import { useEffect, useState, type FormEvent } from 'react';
import { api, ApiError, errorMessage } from './api';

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
  return <section className="panel"><h2>Preharvest screening reviews</h2>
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
  </section><PreharvestUseRules /></>;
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
  const [markets, setMarkets] = useState<Market[]>([]);
  const [marketId, setMarketId] = useState('');
  const [harvestOn, setHarvestOn] = useState('');
  const [harvestDateSource, setHarvestDateSource] = useState('');
  const [reportedHarvest, setReportedHarvest] = useState('');
  const [evidenceRef, setEvidenceRef] = useState('');
  const [reason, setReason] = useState('');
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    if (!plotSeasonId) { setRows([]); return; }
    const controller = new AbortController(); setError(''); setRows([]);
    setReportedHarvest(''); setHarvestOn(''); setHarvestDateSource('');
    void api<{ milestones: { kind: string; date: string }[] }>(`/api/crop-calendar/plot-seasons/${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal })
      .then(calendar => {
        const actual = calendar.milestones.find(item => item.kind === 'HARVEST_REPORTED');
        const planned = calendar.milestones.find(item => item.kind === 'PLANNED_HARVEST');
        if (actual) { setReportedHarvest(actual.date); setHarvestOn(actual.date); setHarvestDateSource('Farmer-reported actual harvest in crop calendar'); }
        else if (planned) { setHarvestOn(planned.date); setHarvestDateSource('Farmer planned harvest in crop calendar'); }
      }).catch(() => { /* Screening still works when the optional calendar cannot be loaded. */ });
    void Promise.all([
      api<{ items: PreharvestReview[] }>(`/api/preharvest/reviews?plotSeasonId=${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal }),
      api<{ items: Market[] }>('/api/plot-seasons/market-options', { signal: controller.signal }),
    ]).then(([review, market]) => { setRows(review.items); setMarkets(market.items); })
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); });
    return () => controller.abort();
  }, [plotSeasonId]);
  async function save() {
    if (busy) return;
    if (!marketId || !harvestOn || !harvestDateSource.trim() || !evidenceRef.trim() || !reason.trim()) { setError('Select a market and harvest date, then provide the date source, evidence and finding.'); return; }
    setBusy(true); setError('');
    try {
      const row = await api<PreharvestReview>('/api/preharvest/reviews', { method: 'POST', body: JSON.stringify({
        plotSeasonId, marketId, harvestOn, harvestDateSource: harvestDateSource.trim(),
        evidenceRef: evidenceRef.trim(), reason: reason.trim(),
      }) });
      setRows(current => [row, ...current]); setOpen(false);
      if (row.status === 'ELIGIBLE_FOR_SAMPLING') onSelect(row);
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  return <div className="capture-item-row"><strong>Field screening before purchase</strong><p className="muted small">The system checks accepted Farmer declarations or recorded spraying against reviewed product and market use rules. Missing rules require review. This is not an MRL pass or a lab result.</p>
    {showSelection && <label>Preharvest review<select value={selectedId} onChange={e => onSelect(rows.find(x => x.id === e.target.value) ?? null)}><option value="">Select a favorable review</option>{rows.map(row => <option key={row.id} value={row.id} disabled={row.status !== 'ELIGIBLE_FOR_SAMPLING'}>{row.harvestOn} · {markets.find(x => x.id === row.marketId)?.name ?? row.marketId} · {row.status}</option>)}</select></label>}
    {rows.length > 0 && <ul>{rows.slice(0, 3).map(row => <li key={row.id}>Screened harvest {row.harvestOn}: {row.status} · {row.sprayCount} spray declaration(s), {row.pendingFarmerSubmissionCount} pending Farmer submission(s). {row.recordedStatus && row.recordedStatus !== row.status && `Previously recorded as ${row.recordedStatus}; current rules require review. `}Source: {row.harvestDateSource ?? 'not recorded'}. Evidence: {row.evidenceRef}. {row.findings?.join(' ')}</li>)}</ul>}
    <button type="button" className="secondary" onClick={() => setOpen(value => !value)}>{open ? 'Close screening form' : 'Record a preharvest review'}</button>
    {open && <div><div className="form-columns"><label>Intended destination market<select required value={marketId} onChange={e => setMarketId(e.target.value)}><option value="">Select market</option>{markets.map(m => <option key={m.id} value={m.id}>{m.name} ({m.code})</option>)}</select></label><label>Harvest date for screening<input type="date" required value={harvestOn} onChange={e => setHarvestOn(e.target.value)} /></label></div>
      {reportedHarvest && <p className="muted small">Farmer reported actual harvest on {reportedHarvest}. Screening must use this date until the Farmer corrects it.</p>}
      <label>Source of harvest date<input required maxLength={500} value={harvestDateSource} onChange={e => setHarvestDateSource(e.target.value)} placeholder="Farmer calendar declaration or dated field estimate" /></label>
      <label>Evidence reference<input required maxLength={1000} value={evidenceRef} onChange={e => setEvidenceRef(e.target.value)} placeholder="Label version and buyer requirement reference" /></label>
      <label>Reason / finding<textarea required maxLength={2000} value={reason} onChange={e => setReason(e.target.value)} /></label>
      <button type="button" onClick={() => void save()} disabled={busy}>{busy ? 'Checking…' : 'Check and record screening'}</button>
    </div>}
    {error && <p role="alert" className="notice error">{error}</p>}
  </div>;
}
