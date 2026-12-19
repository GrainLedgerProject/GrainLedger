import { SprayMarketReference } from './CaptureMarketContext';
import { useEffect, useState, type FormEvent } from 'react';
import { api, errorMessage } from './api';
import { newRequest, pendingRequest, submitCapture, wasRejected, type Envelope } from './captureWrite';
import { blankProduct, ingredientDraft, invalidIngredientSelection, productFromPayload, productToPayload, type ProductDraft, type SprayItemPayload } from './sprayProduct';

type SprayItem = SprayItemPayload & { id?: string };
type Spray = { id: string; plotSeasonId: string; appliedOn: string; informationSource: string; evidenceRef: string | null; treatedAreaHa?: string | null; capturedAt: string; recordedAt: string; items: SprayItem[] };
type SpraySummary = { id: string; plotSeasonId: string; plotCode?: string | null; seasonName?: string | null; appliedOn: string; itemCount: number; recordedAt: string };
type SprayList = { items: SpraySummary[]; page: number; hasMore: boolean };
type Substance = { id: string; code: string; name: string };
type SubstanceList = { items: Substance[]; hasMore: boolean };
type SprayPayload = { entityId: string; plotSeasonId: string; appliedOn: string; informationSource: string; evidenceRef: string | null; treatedAreaHa: string | null; items: SprayItemPayload[] };

export function SprayDeclarations({ onOpen, onOpenPlotSeason, initialPage = 1, onPageChange }: { onOpen: (id: string) => void; onOpenPlotSeason: (id: string) => void; initialPage?: number; onPageChange?: (page: number) => void }) {
  const [page, setPage] = useState(initialPage); const [retry, setRetry] = useState(0);
  const [list, setList] = useState<SprayList | null>(null); const [error, setError] = useState(''); const [loading, setLoading] = useState(true);
  useEffect(() => {
    let active = true; const controller = new AbortController(); setLoading(true); setError(''); setList(null);
    void api<SprayList>(`/api/spray-declarations?page=${page}&pageSize=20`, { signal: controller.signal })
      .then(value => { if (active) setList(value); }).catch(cause => { if (active) setError(errorMessage(cause)); })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; controller.abort(); };
  }, [page, retry]);
  return <><div className="page-heading"><span className="eyebrow">FIELD RECORDS</span><h1>Spray declarations</h1><p className="muted">Pesticide applications reported for your company.</p></div><section className="panel"><h2>All declarations</h2>{loading && <p role="status">Loading declarations…</p>}{error && <div className="notice error" role="alert">{error} <button className="text-button" type="button" onClick={() => setRetry(value => value + 1)}>Try again</button></div>}{list && (list.items.length ? <div className="table-scroll"><table><thead><tr><th>Applied on</th><th>Plot season</th><th>Products</th><th>Recorded</th><th>Detail</th></tr></thead><tbody>{list.items.map(item => <tr key={item.id}><td>{item.appliedOn}</td><td><button className="text-button" type="button" onClick={() => onOpenPlotSeason(item.plotSeasonId)}>{item.plotCode ?? item.plotSeasonId} · {item.seasonName ?? 'Season'} ↗</button></td><td>{item.itemCount}</td><td>{new Date(item.recordedAt).toLocaleString()}</td><td><button className="text-button" type="button" onClick={() => onOpen(item.id)}>Open ↗</button></td></tr>)}</tbody></table></div> : <p className="empty">No spray declarations found.</p>)}{list && <div className="farmer-pagination"><span>Page {list.page}</span><button className="secondary" type="button" disabled={page === 1 || loading} onClick={() => { const next = page - 1; setPage(next); onPageChange?.(next); }}>Previous</button><button className="secondary" type="button" disabled={!list.hasMore || loading} onClick={() => { const next = page + 1; setPage(next); onPageChange?.(next); }}>Next</button></div>}</section></>;
}

function vietnamToday() { return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Asia/Ho_Chi_Minh', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date()); }

function defaultConcentrationUnit(amountUnit: string) { return amountUnit === 'L' || amountUnit === 'ML' ? 'G/L' : 'G/KG'; }
function concentrationUnitNote(amountUnit: string, concentrationUnit: string) {
  if (concentrationUnit === '%') return 'A label percentage does not state whether it is by mass or volume. Keep the label value as reported; no active-substance amount is calculated.';
  const amountByVolume = amountUnit === 'L' || amountUnit === 'ML';
  const concentrationByVolume = concentrationUnit === 'G/L' || concentrationUnit === 'MG/L';
  return amountByVolume === concentrationByVolume ? null
    : 'The product amount and label concentration use different bases (volume and mass). Keep both as reported; product density is needed to convert them.';
}

export function SpraySection({ plotSeasonId, canCreate, userId, companyId, onOpen }: { plotSeasonId: string; canCreate: boolean; userId: string; companyId: string; onOpen: (id: string) => void }) {
  const [page, setPage] = useState(1);
  const [retry, setRetry] = useState(0);
  const [list, setList] = useState<SprayList | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');
  const [creating, setCreating] = useState(false);
  useEffect(() => {
    let active = true;
    const controller = new AbortController();
    setLoading(true); setError(''); setList(null);
    void api<SprayList>(`/api/spray-declarations?plotSeasonId=${encodeURIComponent(plotSeasonId)}&page=${page}&pageSize=10`, { signal: controller.signal })
      .then(value => { if (active) setList(value); })
      .catch(cause => { if (active) setError(errorMessage(cause)); })
      .finally(() => { if (active) setLoading(false); });
    return () => { active = false; controller.abort(); };
  }, [plotSeasonId, page, retry]);
  return <section className="panel capture-section">
    <div className="capture-section-heading"><div><span className="eyebrow">SOURCE EVIDENCE</span><h2>Pesticide declarations</h2><p className="muted">Farmer-reported applications; these are not lab results or MRL approval.</p></div>{canCreate && <button onClick={() => setCreating(true)}>+ Record application</button>}</div>
    {loading && <p role="status">Loading declarations…</p>}
    {error && <div className="notice error" role="alert">{error} <button className="text-button" onClick={() => setRetry(value => value + 1)}>Try again</button></div>}
    {list && (list.items.length ? <div className="table-scroll"><table><thead><tr><th>Date applied</th><th>Items</th><th>Recorded</th></tr></thead><tbody>{list.items.map(item => <tr key={item.id}><td><button className="text-button farmer-plot-link" onClick={() => onOpen(item.id)}>{item.appliedOn} ↗</button></td><td>{item.itemCount}</td><td>{new Date(item.recordedAt).toLocaleString()}</td></tr>)}</tbody></table></div> : <p className="empty">No pesticide declarations for this plot season.</p>)}
    {list && <div className="farmer-pagination"><span>Page {list.page}</span><button className="secondary" disabled={page === 1 || loading} onClick={() => setPage(p => p - 1)}>Previous</button><button className="secondary" disabled={!list.hasMore || loading} onClick={() => setPage(p => p + 1)}>Next</button></div>}
    {creating && <SprayCreate plotSeasonId={plotSeasonId} userId={userId} companyId={companyId} onCancel={() => setCreating(false)} onCreated={onOpen} />}
  </section>;
}

function SprayCreate({ plotSeasonId, userId, companyId, onCancel, onCreated }: { plotSeasonId: string; userId: string; companyId: string; onCancel: () => void; onCreated: (id: string) => void }) {
  const key = `grainledger:spray-create:${userId}:${companyId}:${plotSeasonId}`;
  const [pending, setPending] = useState<Envelope<SprayPayload> | null>(() => {
    const value = pendingRequest<SprayPayload>(key); return value?.payload.plotSeasonId === plotSeasonId ? value : null;
  });
  const [appliedOn, setAppliedOn] = useState(pending?.payload.appliedOn ?? '');
  const [source, setSource] = useState(pending?.payload.informationSource ?? '');
  const [evidence, setEvidence] = useState(pending?.payload.evidenceRef ?? '');
  const [treatedAreaHa, setTreatedAreaHa] = useState(pending?.payload.treatedAreaHa ?? '');
  const [items, setItems] = useState<ProductDraft[]>(pending?.payload.items.map(productFromPayload) ?? [blankProduct()]);
  const [substances, setSubstances] = useState<Substance[]>([]);
  const [catalogError, setCatalogError] = useState('');
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  useEffect(() => {
    let active = true;
    const controller = new AbortController();
    void (async () => {
      const found: Substance[] = [];
      for (let page = 1; page <= 100; page++) {
        const result = await api<SubstanceList>(`/api/active-substances?page=${page}&pageSize=100`, { signal: controller.signal });
        found.push(...result.items);
        if (!result.hasMore) return found;
      }
      throw new Error('Too many active substances to load.');
    })().then(value => { if (active) setSubstances(value); }).catch(cause => { if (active) setCatalogError(errorMessage(cause)); });
    return () => { active = false; controller.abort(); };
  }, []);
  function editItem(index: number, patch: Partial<(typeof items)[number]>) { setItems(rows => rows.map((row, i) => i === index ? { ...row, ...patch } : row)); }
  function editIngredient(index: number, ingredientIndex: number, patch: Partial<ProductDraft['additionalIngredients'][number]>) {
    setItems(rows => rows.map((row, i) => i === index ? { ...row, additionalIngredients: row.additionalIngredients.map((ingredient, n) => n === ingredientIndex ? { ...ingredient, ...patch } : ingredient) } : row));
  }
  async function save(event: FormEvent) {
    event.preventDefault();
    if (busy) return;
    if (!pending && (appliedOn > vietnamToday() || !/^(?:\d+)(?:\.\d{1,4})?$/.test(treatedAreaHa) || Number(treatedAreaHa) <= 0 || items.length === 0 || items.some(item =>
      (!item.productName.trim() && !item.substanceId) || !/^(?:\d+)(?:\.\d{1,12})?$/.test(item.appliedAmount) || Number(item.appliedAmount) <= 0 ||
      invalidIngredientSelection(item) ||
      (item.labelConcentration !== '' && (!item.substanceId || !/^(?:\d+)(?:\.\d{1,12})?$/.test(item.labelConcentration) || Number(item.labelConcentration) <= 0 || (item.labelConcentrationUnit === '%' && Number(item.labelConcentration) > 100))) ||
      item.additionalIngredients.some(i => i.labelConcentration !== '' && (!/^(?:\d+)(?:\.\d{1,12})?$/.test(i.labelConcentration) || Number(i.labelConcentration) <= 0 || i.labelConcentrationUnit === '%' && Number(i.labelConcentration) > 100))))) {
      setError('Enter a valid date, treated area, product or active substance, and amount for every item. Label concentration requires an active substance; percentage cannot exceed 100.'); return;
    }
    setBusy(true); setError('');
    const request = pending ?? newRequest<SprayPayload>({ entityId: crypto.randomUUID(), plotSeasonId, appliedOn,
      informationSource: source.trim(), evidenceRef: evidence.trim() || null, treatedAreaHa,
      items: items.map(productToPayload) }, 2);
    if (!pending) setPending(request);
    try {
      const created = await submitCapture<SprayPayload, Spray>(key, '/api/spray-declarations', request);
      onCreated(created.id);
    } catch (cause) { if (wasRejected(cause)) setPending(null); setError(errorMessage(cause)); }
    finally { setBusy(false); }
  }
  return <div className="farmer-modal-backdrop"><section className="farmer-modal capture-modal-wide" role="dialog" aria-modal="true" aria-labelledby="spray-create-title" onKeyDown={event => { if (event.key === 'Escape' && !busy) onCancel(); }}>
    <div className="farmer-modal-heading"><div><span className="eyebrow">SOURCE EVIDENCE</span><h2 id="spray-create-title">Record pesticide application</h2></div><button className="farmer-modal-close" type="button" aria-label="Close declaration form" disabled={busy} onClick={onCancel}>×</button></div>
    <p className="muted">Record what the farmer reported. This declaration does not prove MRL compliance.</p>
    <SprayMarketReference plotSeasonId={plotSeasonId} substanceIds={items.flatMap(item => [item.substanceId, ...item.additionalIngredients.map(i => i.substanceId)]).filter(Boolean)} />
    <form onSubmit={save}>
      <div className="form-columns"><label>Application date<input type="date" value={appliedOn} max={vietnamToday()} onChange={e => setAppliedOn(e.target.value)} required disabled={busy || !!pending} /></label><label>Information source<input value={source} onChange={e => setSource(e.target.value)} required disabled={busy || !!pending} placeholder="Farmer's notebook" /></label></div>
      <label>Treated area (ha)<input type="number" min="0.0001" step="0.0001" value={treatedAreaHa} onChange={e => setTreatedAreaHa(e.target.value)} required disabled={busy || !!pending} placeholder="0.8" /></label>
      <label>Evidence reference <span className="optional">(optional)</span><input value={evidence} onChange={e => setEvidence(e.target.value)} disabled={busy || !!pending} placeholder="Notebook page or document reference" /></label>
      <h3 className="capture-form-subheading">Declared products or substances</h3>
      <p className="muted small">Record the quantity of product actually used, not the volume of diluted spray mixture. Copy the concentration unit exactly from the product label.</p>
      {catalogError && <p className="muted small">Active-substance catalog unavailable. You can still enter a product name.</p>}
      {items.map((item, index) => <div className="capture-item-row" key={index}><div className="form-columns"><label>Product name <span className="optional">(or substance)</span><input value={item.productName} onChange={e => editItem(index, { productName: e.target.value })} disabled={busy || !!pending} /></label><label>Active substance <span className="optional">(optional)</span><select value={item.substanceId} onChange={e => editItem(index, { substanceId: e.target.value })} disabled={busy || !!pending}><option value="">Not specified</option>{substances.map(s => <option value={s.id} key={s.id}>{s.name}</option>)}</select></label></div><div className="form-columns"><label>Amount applied<input type="number" min="0.000000000001" step="any" value={item.appliedAmount} onChange={e => editItem(index, { appliedAmount: e.target.value })} required disabled={busy || !!pending} placeholder="0.5" /></label><label>Amount unit<select value={item.appliedUnit} onChange={e => editItem(index, { appliedUnit: e.target.value, ...(!item.labelConcentration ? { labelConcentrationUnit: defaultConcentrationUnit(e.target.value) } : {}) })} disabled={busy || !!pending}><option value="L">L (litres of product)</option><option value="ML">mL (millilitres of product)</option><option value="KG">kg (kilograms of product)</option><option value="G">g (grams of product)</option></select></label></div><div className="form-columns"><label>Active substance concentration on label <span className="optional">(optional)</span><input type="number" min="0.000000000001" step="any" value={item.labelConcentration} onChange={e => editItem(index, { labelConcentration: e.target.value })} disabled={busy || !!pending} placeholder="250" /></label><label>Concentration unit<select value={item.labelConcentrationUnit} onChange={e => editItem(index, { labelConcentrationUnit: e.target.value })} disabled={busy || !!pending}><option value="G/L">g/L (grams per litre of product)</option><option value="G/KG">g/kg (grams per kilogram of product)</option><option value="MG/L">mg/L (milligrams per litre of product)</option><option value="MG/KG">mg/kg (milligrams per kilogram of product)</option><option value="%">% (basis as printed on label)</option></select></label></div>{item.labelConcentration && concentrationUnitNote(item.appliedUnit, item.labelConcentrationUnit) && <p className="muted small" role="note">{concentrationUnitNote(item.appliedUnit, item.labelConcentrationUnit)}</p>}{items.length > 1 && !pending && <button className="text-button" type="button" onClick={() => setItems(rows => rows.filter((_, i) => i !== index))}>Remove item</button>}</div>)}
      {items.map((item, index) => <div className="capture-item-row" key={`ingredients-${index}`}>
        <strong>Active substances in {item.productName || `product ${index + 1}`}</strong>
        <p className="muted small">Add another active substance only when it is listed in the same commercial product. Enter the product amount once above.</p>
        {item.additionalIngredients.map((ingredient, ingredientIndex) => <div className="form-columns" key={ingredientIndex}>
          <label>Additional active substance<select value={ingredient.substanceId} disabled={busy || !!pending} onChange={e => editIngredient(index, ingredientIndex, { substanceId: e.target.value })}><option value="">Select a substance</option>{substances.map(s => <option key={s.id} value={s.id}>{s.name}</option>)}</select></label>
          <label>Concentration on label<input type="number" min="0.000000000001" step="any" value={ingredient.labelConcentration} disabled={busy || !!pending} onChange={e => editIngredient(index, ingredientIndex, { labelConcentration: e.target.value })} /></label>
          <label>Concentration unit<select value={ingredient.labelConcentrationUnit} disabled={busy || !!pending} onChange={e => editIngredient(index, ingredientIndex, { labelConcentrationUnit: e.target.value })}><option value="G/L">g/L</option><option value="G/KG">g/kg</option><option value="MG/L">mg/L</option><option value="MG/KG">mg/kg</option><option value="%">%</option></select></label>
          {!pending && <button type="button" className="text-button" onClick={() => editItem(index, { additionalIngredients: item.additionalIngredients.filter((_, n) => n !== ingredientIndex) })}>Remove substance</button>}
        </div>)}
        {!pending && <button type="button" className="secondary" disabled={busy || item.additionalIngredients.length >= 19} onClick={() => editItem(index, { additionalIngredients: [...item.additionalIngredients, ingredientDraft(defaultConcentrationUnit(item.appliedUnit))] })}>+ Add active substance to this product</button>}
      </div>)}
      {!pending && <button className="secondary" type="button" onClick={() => setItems(rows => [...rows, blankProduct()])}>+ Add product</button>}
      {pending && !busy && <div className="notice pending">The outcome is uncertain. Retry sends the exact same request.</div>}
      {error && <div className="notice error" role="alert">{error}</div>}
      <div className="form-footer"><button className="secondary" type="button" onClick={onCancel} disabled={busy}>Cancel</button><button type="submit" disabled={busy}>{busy ? 'Saving…' : pending ? 'Retry save' : 'Save declaration'}</button></div>
    </form>
  </section></div>;
}

export function SprayDetail({ id, onBack, backLabel = 'Back to plot season' }: { id: string; onBack: (plotSeasonId: string | null) => void; backLabel?: string }) {
  const [record, setRecord] = useState<Spray | null>(null);
  const [error, setError] = useState('');
  const [retry, setRetry] = useState(0);
  useEffect(() => {
    let active = true; const controller = new AbortController(); setRecord(null); setError('');
    void api<Spray>(`/api/spray-declarations/${encodeURIComponent(id)}`, { signal: controller.signal })
      .then(value => { if (active) setRecord(value); }).catch(cause => { if (active) setError(errorMessage(cause)); });
    return () => { active = false; controller.abort(); };
  }, [id, retry]);
  return <><div className="page-heading"><span className="eyebrow">SOURCE EVIDENCE</span><h1>Pesticide declaration</h1><p className="muted">Farmer-reported information, not a laboratory result. Preharvest screening reviews are shown on the plot-season page.</p></div><button className="text-button" onClick={() => onBack(record?.plotSeasonId ?? null)}>← {backLabel}</button>
    {!record && !error && <p role="status">Loading declaration…</p>}{error && <div className="notice error" role="alert">{error} <button className="text-button" onClick={() => setRetry(n => n + 1)}>Try again</button></div>}
    {record && <section className="panel capture-detail"><h2>Applied on {record.appliedOn}</h2><dl><dt>Information source</dt><dd>{record.informationSource}</dd><dt>Treated area</dt><dd>{record.treatedAreaHa ? `${record.treatedAreaHa} ha` : 'Not recorded'}</dd><dt>Evidence reference</dt><dd>{record.evidenceRef || 'Not provided'}</dd><dt>Captured</dt><dd>{new Date(record.capturedAt).toLocaleString()}</dd></dl><h3 className="capture-form-subheading">Declared products</h3><div className="table-scroll"><table><thead><tr><th>Product</th><th>Active substances</th><th>Total product amount</th></tr></thead><tbody>{record.items.map((item, index) => <tr key={item.id ?? index}><td>{item.productName || '—'}</td><td>{item.ingredients?.length ? <ul>{item.ingredients.map(i => <li key={i.substanceId}>{i.substanceId}{i.labelConcentration ? ` · ${i.labelConcentration} ${i.labelConcentrationUnit}` : ''}</li>)}</ul> : item.substanceId ? `${item.substanceId}${item.labelConcentration ? ` · ${item.labelConcentration} ${item.labelConcentrationUnit}` : ''}` : 'Not identified'}</td><td>{item.appliedAmount ? `${item.appliedAmount} ${item.appliedUnit}` : 'Not recorded'}</td></tr>)}</tbody></table></div></section>}
  </>;
}
