import { useEffect, useRef, useState, type FormEvent } from 'react';
import { api, ApiError, errorMessage } from './api';
import { newRequest, type Envelope } from './captureWrite';

export type CostItem = { id: string; procurementItemId: string | null; category: string; status: string; version: number; action: string; currency: string; quantityBasisKg: string | null; unitPricePerKg: string | null; amount: string; occurredOn: string; description: string | null; evidenceRef: string | null; reason: string | null; recordedBy: string; recordedAt: string };
type Costs = { items: CostItem[]; purchaseTotal: string; additionalTotal: string; recordedTotal: string; purchaseLineCount: number; totalLineCount: number; completeness: string; page: number; totalCount: number; hasMore: boolean };
type Pending = { path: string; request: Envelope<Record<string, unknown>> };
function readPending(key: string): Pending | null { try { const v = JSON.parse(sessionStorage.getItem(key) || 'null') as Pending | null; return v?.request?.clientOperationId && v.path ? v : null; } catch { return null; } }
function clearPending(key: string) { try { sessionStorage.removeItem(key); } catch { /* In-memory retry state still works. */ } }
function today() { return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Asia/Ho_Chi_Minh' }).format(new Date()); }

export function ProcurementCosts({ procurementId, lines, userId, companyId, canWrite }: { procurementId: string; lines: { id: string; lineNo: number; netMassKg: string }[]; userId: string; companyId: string; canWrite: boolean }) {
  const key = `grainledger:procurement-cost:${userId}:${companyId}:${procurementId}`;
  const [data, setData] = useState<Costs | null>(null); const [error, setError] = useState(''); const [busy, setBusy] = useState(false); const sending = useRef(false);
  const [retry, setRetry] = useState(0); const [page, setPage] = useState(1); const [pending, setPending] = useState<Pending | null>(() => readPending(key));
  const [category, setCategory] = useState('PURCHASE'); const [lineId, setLineId] = useState(lines[0]?.id ?? ''); const [price, setPrice] = useState(''); const [amount, setAmount] = useState(''); const [date, setDate] = useState(today);
  const [description, setDescription] = useState(''); const [evidence, setEvidence] = useState(''); const [reason, setReason] = useState(''); const [editing, setEditing] = useState<CostItem | null>(null); const [history, setHistory] = useState<CostItem[] | null>(null);
  const base = `/api/procurements/${encodeURIComponent(procurementId)}/costs`;
  useEffect(() => { let active = true; const c = new AbortController(); setData(null); setError('');
    void api<Costs>(`${base}?page=${page}&pageSize=25`, { signal: c.signal }).then(v => { if (active) setData(v); }).catch(e => { if (active) setError(errorMessage(e)); });
    return () => { active = false; c.abort(); };
  }, [base, page, retry]);
  function reset() { setEditing(null); setPrice(''); setAmount(''); setDescription(''); setEvidence(''); setReason(''); setDate(today()); }
  async function send(path: string, payload: Record<string, unknown>) {
    if (sending.current) return; sending.current = true; setBusy(true); setError('');
    const operation = pending ?? { path, request: newRequest(payload) };
    setPending(operation); try { sessionStorage.setItem(key, JSON.stringify(operation)); } catch { /* Retry stays in memory. */ }
    try { await api(operation.path, { method: 'POST', body: JSON.stringify(operation.request) }); clearPending(key); setPending(null); reset(); setHistory(null); setRetry(n => n + 1); }
    catch (e) { setError(errorMessage(e)); if (e instanceof ApiError && ([400, 403, 404, 412, 422].includes(e.status) || e.status === 409 && e.code !== 'OPERATION_CONFLICT')) { clearPending(key); setPending(null); } }
    finally { sending.current = false; setBusy(false); }
  }
  async function save(e: FormEvent) { e.preventDefault(); const values = { currency: 'VND', unitPricePerKg: (editing?.category ?? category) === 'PURCHASE' ? price : null, amount: (editing?.category ?? category) === 'PURCHASE' ? null : amount, occurredOn: date, description: description.trim() || null, evidenceRef: evidence.trim() || null };
    await send(editing ? `${base}/${editing.id}/revisions` : base, editing ? { ...values, expectedVersion: editing.version, reason: reason.trim() } : { ...values, entityId: crypto.randomUUID(), category, procurementItemId: category === 'PURCHASE' ? lineId : null });
  }
  function edit(item: CostItem) { setEditing(item); setPrice(item.unitPricePerKg ?? ''); setAmount(item.amount); setDate(item.occurredOn); setDescription(item.description ?? ''); setEvidence(item.evidenceRef ?? ''); setReason(''); }
  async function showHistory(id: string) { try { const items: CostItem[] = []; for (let historyPage = 1; historyPage <= 100; historyPage++) { const value = await api<{ items: CostItem[]; hasMore: boolean }>(`${base}/${id}/history?page=${historyPage}&pageSize=100`); items.push(...value.items); if (!value.hasMore) { setHistory(items); return; } } throw new Error('Too many cost revisions to display.'); } catch (e) { setError(errorMessage(e)); } }
  const disabled = busy || !!pending;
  return <section className="panel capture-section" aria-label="Recorded procurement costs"><h2>Recorded actual costs</h2><p>Amounts in VND. These records do not indicate payment or finished-rice production cost. Missing purchase prices are not zero.</p>
    {error && <div role="alert" className="notice error">{error} <button className="text-button" type="button" onClick={() => setRetry(n => n + 1)}>Reload costs</button></div>}
    {!data && !error && <p role="status">Loading costs…</p>}
    {data && <><div className="capture-stat-grid"><div><span>Recorded purchase</span><strong>{data.purchaseTotal} VND</strong></div><div><span>Additional costs</span><strong>{data.additionalTotal} VND</strong></div><div><span>Total recorded</span><strong>{data.recordedTotal} VND</strong></div></div><p>Purchase prices recorded: {data.purchaseLineCount}/{data.totalLineCount} lines · {data.completeness}</p>
      {data.items.length ? <div className="table-scroll"><table><thead><tr><th>Category / line</th><th>Amount (VND)</th><th>Date</th><th>Status</th><th>Actions</th></tr></thead><tbody>{data.items.map(item => <tr key={item.id}><td>{item.category}{item.procurementItemId ? ` · line ${lines.find(l => l.id === item.procurementItemId)?.lineNo ?? '?'}` : ''}<div className="muted">{item.description}</div></td><td>{item.amount}</td><td>{item.occurredOn}</td><td>{item.status} · revision {item.version}</td><td><button className="text-button" type="button" onClick={() => void showHistory(item.id)}>History</button>{canWrite && item.status !== 'VOID' && item.status !== 'VOIDED' && <button disabled={disabled} className="text-button" type="button" onClick={() => edit(item)}>Revise / void</button>}</td></tr>)}</tbody></table></div> : <p>No costs recorded.</p>}
      <button className="secondary" disabled={page === 1} onClick={() => setPage(n => n - 1)}>Previous costs</button> <button className="secondary" disabled={!data.hasMore} onClick={() => setPage(n => n + 1)}>Next costs</button></>}
    {history && <div className="notice"><h3>Cost revision history</h3>{history.map((item, i) => <p key={i}>{item.action} · {item.amount} VND · {item.reason || item.description || 'Initial record'} · {item.recordedBy} · {new Date(item.recordedAt).toLocaleString()}</p>)}<button className="text-button" onClick={() => setHistory(null)}>Close history</button></div>}
    {canWrite && <>{pending && <p className="notice pending">A save outcome is uncertain. <button disabled={busy} type="button" onClick={() => void send(pending.path, pending.request.payload)}>Retry pending save</button> sends the exact same operation.</p>}
      <form onSubmit={save}><h3>{editing ? 'Revise recorded cost' : 'Add recorded cost'}</h3>{!editing && <><label>Cost category<select value={category} onChange={e => setCategory(e.target.value)} disabled={disabled}><option>PURCHASE</option><option>TRANSPORT</option><option>HANDLING</option><option>OTHER</option></select></label>{category === 'PURCHASE' && <label>Procurement line<select required value={lineId} onChange={e => setLineId(e.target.value)} disabled={disabled}><option value="">Select line</option>{lines.map(l => <option key={l.id} value={l.id}>Line {l.lineNo} · {l.netMassKg} kg</option>)}</select></label>}</>}
      {(editing?.category ?? category) === 'PURCHASE' ? <label>Unit price (VND/kg)<input inputMode="decimal" required pattern="[0-9]+([.][0-9]{1,6})?" value={price} disabled={disabled} onChange={e => setPrice(e.target.value)} /></label> : <label>Amount (VND)<input inputMode="numeric" required pattern="[0-9]+" value={amount} disabled={disabled} onChange={e => setAmount(e.target.value)} /></label>}
      <label>Incurred on<input type="date" required value={date} max={today()} disabled={disabled} onChange={e => setDate(e.target.value)} /></label><label>Description<input maxLength={2000} required={(editing?.category ?? category) === 'OTHER' || price === '0'} value={description} disabled={disabled} onChange={e => setDescription(e.target.value)} /></label><label>Evidence reference (optional)<input maxLength={500} value={evidence} disabled={disabled} onChange={e => setEvidence(e.target.value)} /></label>
      {editing && <label>Reason for revision / void<input required maxLength={2000} value={reason} disabled={disabled} onChange={e => setReason(e.target.value)} /></label>}
      <div className="form-footer"><button disabled={disabled} type="submit">Save cost</button>{editing && <><button type="button" disabled={disabled || !reason.trim()} onClick={() => void send(`${base}/${editing.id}/void`, { expectedVersion: editing.version, reason: reason.trim() })}>Void cost</button><button type="button" disabled={disabled} className="secondary" onClick={reset}>Cancel revision</button></>}</div></form></>}
  </section>;
}
