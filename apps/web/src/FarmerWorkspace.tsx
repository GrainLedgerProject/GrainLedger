import { useEffect, useState } from 'react';
import { api, errorMessage, type User } from './api';
import { FarmerInvitationAccept, useFarmerCommand } from './FarmerCommands';
import { FarmerOverview } from './FarmerOverview';
import { CropCalendar } from './CropCalendar';
import { blankProduct, invalidIngredientSelection, productFromPayload, productToPayload, type CatalogPesticideProduct, type ProductDraft, type SprayItemPayload } from './sprayProduct';
import { SprayProductCard } from './SprayProductCard';

type Assignment = { id: string; companyId: string; companyName: string; plotSeasonId: string; code: string; name: string; riceVariety: string; targetMarketId: string | null; targetMarketName: string | null; commitmentNote: string | null; startsOn: string; endsOn: string };
export type FarmerSubmission = { id: string; companyId: string; assignmentId: string; status: string; version: number; revisionNo: number; payload: string; officialDeclarationId: string | null };
type Item = ProductDraft;
type Payload = { assignmentId: string; appliedOn: string; evidenceRef: string | null; treatedAreaHa?: string | null; noSpraysConfirmed?: boolean; items: SprayItemPayload[] };
const blankItem = blankProduct;
function today() { return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Asia/Ho_Chi_Minh' }).format(new Date()); }
function parsed(row: FarmerSubmission): Payload | null { try { return JSON.parse(row.payload) as Payload; } catch { return null; } }

export function FarmerWorkspace({ user, onLogout, onReload, invitationToken }: { user: User; onLogout: () => void; onReload: () => void; invitationToken?: string }) {
  const [assignments, setAssignments] = useState<Assignment[]>([]); const [substances, setSubstances] = useState<{ id: string; name: string; code: string }[]>([]);
  const [rows, setRows] = useState<FarmerSubmission[]>([]); const [retry, setRetry] = useState(0); const [page, setPage] = useState(1); const [hasMore, setHasMore] = useState(false); const [error, setError] = useState('');
  const [assignmentId, setAssignmentId] = useState(''); const [date, setDate] = useState(today); const [evidence, setEvidence] = useState(''); const [treatedAreaHa, setTreatedAreaHa] = useState(''); const [noSprays, setNoSprays] = useState(false); const [items, setItems] = useState<Item[]>([blankItem()]);
  const [calendarPlotSeasonId, setCalendarPlotSeasonId] = useState('');
  const [catalogProducts, setCatalogProducts] = useState<CatalogPesticideProduct[]>([]);
  const [editing, setEditing] = useState<FarmerSubmission | null>(null); const [notice, setNotice] = useState('');
  const cmd = useFarmerCommand(`${user.id}:workspace`, () => setRetry(n => n + 1));
  useEffect(() => { const c = new AbortController(); let active = true; setError(''); setAssignments([]); setRows([]);
    void Promise.all([api<{ items: Assignment[] }>('/api/farmer/me/assignments', { signal: c.signal }), api<{ items: typeof substances }>('/api/farmer/me/substances', { signal: c.signal }), api<{ items: FarmerSubmission[]; hasMore: boolean }>(`/api/farmer/me/spray-submissions?page=${page}&pageSize=25`, { signal: c.signal })]).then(([a, s, r]) => { if (active) { setAssignments(a.items); setCalendarPlotSeasonId(current => a.items.some(item => item.plotSeasonId === current) ? current : a.items[0]?.plotSeasonId ?? ''); setSubstances(s.items); setRows(r.items); setHasMore(r.hasMore); } }).catch(e => { if (active) setError(errorMessage(e)); });
    return () => { active = false; c.abort(); };
  }, [user.id, retry, page]);
  useEffect(() => {
    const chosen = assignments.find(a => a.id === assignmentId);
    if (!chosen) { setCatalogProducts([]); return; }
    const controller = new AbortController();
    const params = new URLSearchParams({ companyId: chosen.companyId });
    if (chosen.targetMarketId) params.set('marketId', chosen.targetMarketId);
    void api<{ items: CatalogPesticideProduct[] }>(`/api/pesticide-products?${params}`, { signal: controller.signal })
      .then(result => setCatalogProducts(result.items)).catch(() => setCatalogProducts([]));
    return () => controller.abort();
  }, [assignmentId, assignments]);
  function edit(row: FarmerSubmission) { const v = parsed(row); if (!v) { setError('Cannot read this saved declaration.'); return; } setEditing(row); setAssignmentId(v.assignmentId); setDate(v.appliedOn); setEvidence(v.evidenceRef ?? ''); setTreatedAreaHa(v.treatedAreaHa ?? ''); setNoSprays(!!v.noSpraysConfirmed); setItems(v.items.map(productFromPayload)); }
  async function save() { const payload = { assignmentId, appliedOn: date, evidenceRef: evidence.trim() || null, treatedAreaHa: noSprays ? null : treatedAreaHa.trim() || null, noSpraysConfirmed: noSprays, items: noSprays ? [] : items.map(productToPayload) };
    const value = await cmd.execute<FarmerSubmission>(editing ? `/api/farmer/me/spray-submissions/${editing.id}` : '/api/farmer/me/spray-records', payload, editing?.version ?? 0, editing ? 'PUT' : 'POST');
    if (value) { setEditing(null); setEvidence(''); setTreatedAreaHa(''); setNoSprays(false); setItems([blankItem()]); setNotice(editing ? 'Changes saved. Select Record declaration to finish.' : 'Declaration recorded. It is available for field screening, which does not replace laboratory testing.'); }
  }
  const locked = cmd.busy || !!cmd.pending; const selected = assignments.find(a => a.id === assignmentId);
  return <div className="workspace-body"><header className="topbar"><strong>GrainLedger · Farmer workspace</strong><span>{user.displayName}</span><button onClick={onLogout}>Sign out</button></header><main className="content"><h1>My crop declarations</h1><p>Your declarations provide cultivation information. Receiving them does not certify laboratory results or MRL compliance.</p>{error && <p role="alert" className="notice error">{error} <button onClick={() => setRetry(n => n + 1)}>Reload workspace</button></p>}{notice && <p role="status" className="notice">{notice}</p>}{cmd.feedback}
    <FarmerInvitationAccept userId={user.id} onAccepted={onReload} initialToken={invitationToken} />
    <FarmerOverview />
    <section className="panel"><h2>Assigned plot-seasons</h2>{assignments.length ? <ul>{assignments.map(a => <li key={a.id}>{a.companyName} · {a.code} · {a.name} · {a.riceVariety} · {a.startsOn} – {a.endsOn}{a.targetMarketName && <span> · Target market: {a.targetMarketName}</span>}{a.commitmentNote && <span> · Commitment: {a.commitmentNote}</span>}</li>)}</ul> : <p>No active assignments available. Ask your purchasing officer to assign a plot-season.</p>}</section>
    {assignments.length > 0 && <><label>Thửa–vụ trên lịch<select value={calendarPlotSeasonId} onChange={event => setCalendarPlotSeasonId(event.target.value)}>{assignments.map(a => <option key={a.id} value={a.plotSeasonId}>{a.companyName} · {a.code} · {a.name}</option>)}</select></label><CropCalendar plotSeasonId={calendarPlotSeasonId} /></>}
    <section className="panel"><h2>{editing ? 'Edit unrecorded declaration' : 'Record pesticide application'}</h2><form onSubmit={e => { e.preventDefault(); void save(); }}>
      <label>Assigned plot-season<select required value={assignmentId} onChange={e => setAssignmentId(e.target.value)} disabled={locked || !!editing}><option value="">Select your plot-season</option>{assignments.map(a => <option key={a.id} value={a.id}>{a.companyName} · {a.code} · {a.name}</option>)}</select></label>
      <label><input type="checkbox" checked={noSprays} onChange={e => setNoSprays(e.target.checked)} disabled={locked} /> I declare that no pesticide was applied to this plot-season</label>
      <label>{noSprays ? 'Declaration date' : 'Application date'}<input type="date" required min={selected?.startsOn} max={selected && selected.endsOn < today() ? selected.endsOn : today()} value={date} onChange={e => setDate(e.target.value)} disabled={locked} /></label>
      {!noSprays && <label>Treated area (ha)<input type="number" min="0.0001" step="0.0001" value={treatedAreaHa} onChange={e => setTreatedAreaHa(e.target.value)} disabled={locked} placeholder="0.8" /></label>}
      <label>Evidence reference (optional)<input value={evidence} maxLength={500} onChange={e => setEvidence(e.target.value)} disabled={locked} /></label>
      {!noSprays && catalogProducts.length > 0 && <p className="muted small">Demo product references copy ingredient details only. Check the real label before application.</p>}
      {!noSprays && items.map((item, index) => <SprayProductCard key={index} item={item} index={index} substances={substances} catalogProducts={catalogProducts} disabled={locked} amountLabel="Product amount applied" onChange={next => setItems(rows => rows.map((row, n) => n === index ? next : row))} onRemove={items.length > 1 ? () => setItems(rows => rows.filter((_, n) => n !== index)) : undefined} />)}
      {!noSprays && <button type="button" disabled={locked || items.length >= 50} onClick={() => setItems(v => [...v, blankItem()])}>Add product</button>} <button disabled={locked || !assignmentId || !date || !noSprays && (!items.length || items.some(i => !i.productName.trim() && !i.substanceId || !!i.appliedAmount && !treatedAreaHa || !!i.labelConcentration && !i.substanceId || invalidIngredientSelection(i)))}>{editing ? 'Save changes' : 'Record declaration'}</button>{editing && <button type="button" disabled={locked} onClick={() => setEditing(null)}>Cancel editing</button>}
    </form></section>
    <section className="panel"><h2>My declaration history</h2>
      {rows.length ? <div className="table-scroll"><table><thead><tr><th>Application date</th><th>Plot / crop season</th><th>Product</th><th>State</th><th>Details</th></tr></thead>
        <tbody>{rows.map(row => { const payload = parsed(row); const legacy = ['DRAFT', 'SUBMITTED', 'NEEDS_INFORMATION'].includes(row.status);
          const assignment = assignments.find(item => item.id === row.assignmentId);
          return <tr key={row.id}><td>{payload?.appliedOn ?? 'Unknown'}</td>
            <td>{assignment ? `${assignment.code} · ${assignment.name} · ${assignment.companyName}` : 'Plot assignment unavailable'}</td>
            <td>{payload?.noSpraysConfirmed ? 'No spraying declared' : payload?.items.map(item => item.productName || 'Unidentified product').join(', ') || '—'}</td>
            <td>{row.status === 'RECORDED' || row.status === 'ACCEPTED' ? 'Recorded' : legacy ? 'Not yet recorded' : row.status}</td>
            <td><details><summary>View details</summary><p>{payload?.noSpraysConfirmed ? 'Farmer declared no spraying.' : payload?.items.map(item => `${item.productName || 'Product'}: ${item.appliedAmount ?? '—'} ${item.appliedUnit ?? ''}`).join('; ')}</p>
              {payload?.evidenceRef && <p>Evidence: {payload.evidenceRef}</p>}</details>
              {legacy && <><button type="button" disabled={locked} onClick={() => void cmd.execute(`/api/farmer/me/spray-submissions/${row.id}/record`, {}, row.version)}>Record declaration</button>
                {row.status !== 'SUBMITTED' && <button type="button" disabled={locked} onClick={() => edit(row)}>Edit first</button>}</>}</td></tr>; })}</tbody></table></div> : <p>No declarations recorded yet.</p>}
      <button disabled={page === 1} onClick={() => setPage(n => n - 1)}>Previous declarations</button>{' '}
      <button disabled={!hasMore} onClick={() => setPage(n => n + 1)}>Next declarations</button>
    </section>  </main></div>;
}
