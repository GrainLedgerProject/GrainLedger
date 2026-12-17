import { useEffect, useState } from 'react';
import { api, errorMessage } from './api';

export type PreharvestReview = { id: string; plotSeasonId: string; marketId: string; harvestOn: string;
  status: 'ELIGIBLE_FOR_SAMPLING' | 'REVIEW_REQUIRED' | 'INELIGIBLE'; sprayCount: number;
  pendingFarmerSubmissionCount: number; incompleteSprayItemCount: number;
  evidenceRef: string; reason: string; reviewedAt: string };
type Market = { id: string; code: string; name: string };
type Policy = { requireReviewForProcurement: boolean; version: number };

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
  return <section className="panel"><h2>Preharvest purchase screening</h2><p className="muted">A favorable field review qualifies a plot for conditional receipt and sampling. Laboratory evidence is still required for residue assessment.</p>
    {policy && <><p>Review required on every new PRC line: <strong>{policy.requireReviewForProcurement ? 'Yes' : 'No'}</strong></p><button type="button" disabled={busy} onClick={() => void change()}>{busy ? 'Saving…' : policy.requireReviewForProcurement ? 'Disable requirement' : 'Require review for PRC'}</button></>}
    {error && <p role="alert" className="notice error">{error}</p>}
  </section>;
}

export function PreharvestReviewPanel({ plotSeasonId, selectedId, onSelect }: {
  plotSeasonId: string; selectedId: string; onSelect: (review: PreharvestReview | null) => void;
}) {
  const [rows, setRows] = useState<PreharvestReview[]>([]);
  const [markets, setMarkets] = useState<Market[]>([]);
  const [marketId, setMarketId] = useState('');
  const [harvestOn, setHarvestOn] = useState('');
  const [historyComplete, setHistoryComplete] = useState(false);
  const [useChecked, setUseChecked] = useState(false);
  const [buyerChecked, setBuyerChecked] = useState(false);
  const [noSprays, setNoSprays] = useState(false);
  const [conflict, setConflict] = useState(false);
  const [evidenceRef, setEvidenceRef] = useState('');
  const [reason, setReason] = useState('');
  const [open, setOpen] = useState(false);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    if (!plotSeasonId) { setRows([]); return; }
    const controller = new AbortController(); setError(''); setRows([]);
    void Promise.all([
      api<{ items: PreharvestReview[] }>(`/api/preharvest/reviews?plotSeasonId=${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal }),
      api<{ items: Market[] }>('/api/plot-seasons/market-options', { signal: controller.signal }),
    ]).then(([review, market]) => { setRows(review.items); setMarkets(market.items); })
      .catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); });
    return () => controller.abort();
  }, [plotSeasonId]);
  async function save() {
    if (busy) return;
    if (!marketId || !harvestOn || !evidenceRef.trim() || !reason.trim()) { setError('Select a market and harvest date, then provide the evidence reference and reason.'); return; }
    setBusy(true); setError('');
    try {
      const row = await api<PreharvestReview>('/api/preharvest/reviews', { method: 'POST', body: JSON.stringify({
        plotSeasonId, marketId, harvestOn, applicationHistoryComplete: historyComplete,
        useConditionsChecked: useChecked, buyerRequirementsChecked: buyerChecked,
        noSpraysConfirmed: noSprays, disqualifyingConflict: conflict, evidenceRef: evidenceRef.trim(), reason: reason.trim(),
      }) });
      setRows(current => [row, ...current]); setOpen(false);
      if (row.status === 'ELIGIBLE_FOR_SAMPLING') onSelect(row);
    } catch (e) { setError(errorMessage(e)); }
    finally { setBusy(false); }
  }
  return <div className="capture-item-row"><strong>Field screening before purchase</strong><p className="muted small">This is a documented review of reported spraying and buyer conditions. It is not an MRL pass or a lab result.</p>
    <label>Preharvest review<select value={selectedId} onChange={e => onSelect(rows.find(x => x.id === e.target.value) ?? null)}><option value="">Select a favorable review</option>{rows.map(row => <option key={row.id} value={row.id} disabled={row.status !== 'ELIGIBLE_FOR_SAMPLING'}>{row.harvestOn} · {markets.find(x => x.id === row.marketId)?.name ?? row.marketId} · {row.status}</option>)}</select></label>
    {rows.length > 0 && <ul>{rows.slice(0, 3).map(row => <li key={row.id}>{row.harvestOn}: {row.status} · {row.sprayCount} spray declaration(s), {row.pendingFarmerSubmissionCount} pending Farmer submission(s), {row.incompleteSprayItemCount} spray item(s) lacking an identified substance, dose or treated area. {row.reason}</li>)}</ul>}
    <button type="button" className="secondary" onClick={() => setOpen(value => !value)}>{open ? 'Close screening form' : 'Record a preharvest review'}</button>
    {open && <div><div className="form-columns"><label>Intended destination market<select required value={marketId} onChange={e => setMarketId(e.target.value)}><option value="">Select market</option>{markets.map(m => <option key={m.id} value={m.id}>{m.name} ({m.code})</option>)}</select></label><label>Harvest date<input type="date" required value={harvestOn} onChange={e => setHarvestOn(e.target.value)} /></label></div>
      <label><input type="checkbox" checked={historyComplete} onChange={e => setHistoryComplete(e.target.checked)} /> Complete spray history was reviewed</label>
      <label><input type="checkbox" checked={useChecked} onChange={e => setUseChecked(e.target.checked)} /> Product label and cultivation-use conditions were checked</label>
      <label><input type="checkbox" checked={buyerChecked} onChange={e => setBuyerChecked(e.target.checked)} /> Intended buyer and market restrictions were checked</label>
      <label><input type="checkbox" checked={noSprays} onChange={e => setNoSprays(e.target.checked)} /> Farmer confirmed no pesticide application where no spray record exists</label>
      <label><input type="checkbox" checked={conflict} onChange={e => setConflict(e.target.checked)} /> A disqualifying conflict was found</label>
      <label>Evidence reference<input required maxLength={1000} value={evidenceRef} onChange={e => setEvidenceRef(e.target.value)} placeholder="Label version and buyer requirement reference" /></label>
      <label>Reason / finding<textarea required maxLength={2000} value={reason} onChange={e => setReason(e.target.value)} /></label>
      <button type="button" onClick={() => void save()} disabled={busy}>{busy ? 'Saving…' : 'Save screening decision'}</button>
    </div>}
    {error && <p role="alert" className="notice error">{error}</p>}
  </div>;
}
