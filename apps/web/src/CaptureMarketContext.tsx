import { useEffect, useState } from 'react';
import { api, errorMessage } from './api';

export type MarketContext = { targetMarketId?: string | null; targetMarketCode?: string | null; targetMarketName?: string | null; commitmentNote?: string | null };
type Market = { id: string; code: string; name: string };
export function MarketFields({ marketId, note, onMarket, onNote, disabled = false }: { marketId: string; note: string; onMarket: (id: string) => void; onNote: (note: string) => void; disabled?: boolean }) {
  const [markets, setMarkets] = useState<Market[]>([]); const [error, setError] = useState(''); const [retry, setRetry] = useState(0);
  useEffect(() => { const controller = new AbortController(); let active = true; setError('');
    void api<{ items: Market[] }>('/api/plot-seasons/market-options', { signal: controller.signal }).then(v => { if (active) setMarkets(v.items); }).catch(e => { if (active) setError(errorMessage(e)); });
    return () => { active = false; controller.abort(); };
  }, [retry]);
  return <><label>Target market <span className="optional">(optional)</span><select aria-label="Target market" value={marketId} disabled={disabled} onChange={e => onMarket(e.target.value)}><option value="">Not specified</option>{marketId && !markets.some(m => m.id === marketId) && <option value={marketId}>Recorded market</option>}{markets.map(m => <option key={m.id} value={m.id}>{m.name} ({m.code})</option>)}</select></label>
    {error && <p role="alert">Market reference unavailable: {error} <button type="button" className="text-button" onClick={() => setRetry(n => n + 1)}>Retry reference</button></p>}
    <label>Commitment note / reference <span className="optional">(optional)</span><textarea aria-label="Commitment note / reference" maxLength={2000} value={note} disabled={disabled} onChange={e => onNote(e.target.value)} /></label><p className="muted small">Cultivation context only. The export order determines its own destination and requirements.</p></>;
}

type Advisory = { advisoryKind: string; status: string; evaluatedAt: string; targetMarket: Market | null; commitmentNote: string | null; mrlVersion: { versionNo: number; sourceRef: string | null } | null; items: { substanceId: string; limitValue: string | null; unit: string | null; status: string }[] };
export function SprayMarketReference({ plotSeasonId, substanceIds = [] }: { plotSeasonId: string; substanceIds?: string[] }) {
  const [value, setValue] = useState<Advisory | null>(null); const [error, setError] = useState(''); const [retry, setRetry] = useState(0);
  const ids = [...new Set(substanceIds.filter(Boolean))].sort().join(',');
  useEffect(() => { let active = true; const controller = new AbortController(); setValue(null); setError('');
    void api<Advisory>(`/api/plot-seasons/${encodeURIComponent(plotSeasonId)}/spray-advisory-preview`, { method: 'POST', body: JSON.stringify({ substanceIds: ids ? ids.split(',') : [] }), signal: controller.signal }).then(v => { if (active) setValue(v); }).catch(e => { if (active) setError(errorMessage(e)); });
    return () => { active = false; controller.abort(); };
  }, [plotSeasonId, ids, retry]);
  return <section className="notice" aria-label="Market residue reference"><h3>Target-market reference</h3><p>Reference only: a pesticide declaration is not a measured residue or an MRL compliance decision.</p>
    {error ? <p role="alert">Reference unavailable: {error} <button className="text-button" type="button" onClick={() => setRetry(n => n + 1)}>Retry reference</button></p> : !value ? <p role="status">Loading reference…</p> : <><p>Market: {value.targetMarket?.name ?? 'Not specified'}</p>{value.commitmentNote && <p>Commitment: {value.commitmentNote}</p>}{value.targetMarket?.code === 'EU' ? <p>EU MRLs for rice apply directly to husked (brown) rice, not unprocessed paddy. This field declaration is traceability information, not a residue test or an EU compliance decision. Assess the appropriate rice sample and processing effects later.</p> : ids.length === 0 ? <p>Choose an active substance below to see whether a reference limit exists. A product name alone cannot identify its substances.</p> : <><p>Reference status: {value.status.replaceAll('_', ' ')}</p>{value.status === 'MRL_NOT_AVAILABLE' && <p>No published, currently effective PADDY MRL table is available for this market. An RICE table is not used for unprocessed paddy.</p>}{value.status === 'COMMODITY_NOT_AVAILABLE' && <p>The PADDY commodity is missing from the catalog.</p>}{value.status === 'NO_TARGET_MARKET' && <p>Set a target market on this plot-season to look up its reference table.</p>}{value.mrlVersion && <p>MRL version {value.mrlVersion.versionNo} · Source: {value.mrlVersion.sourceRef || 'Not stated'}</p>}{value.items.length > 0 && <ul>{value.items.map(i => <li key={i.substanceId}>{i.substanceId}: {i.limitValue === null ? 'No applicable limit available' : `${i.limitValue} ${i.unit ?? ''}`}</li>)}</ul>}</>}<p className="muted small">Checked: {new Date(value.evaluatedAt).toLocaleString()}. Missing reference data does not mean compliant or prohibited.</p></>}
  </section>;
}
