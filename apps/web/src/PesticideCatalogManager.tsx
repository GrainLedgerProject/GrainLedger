import { useEffect, useState, type FormEvent } from 'react';
import { api, errorMessage } from './api';

type Ingredient = { substanceId: string; concentration: string; concentrationUnit: string };
type Use = { targetPest: string; maxAmountPerHa: string; productUnit: string; phiDays: string; phiSimulated: boolean };
type Product = { id: string; marketId: string; name: string; category: string; sourceReference: string;
  isArchived: boolean; version: number; ingredients: { substanceId: string; substanceName: string; concentration: number; concentrationUnit: string }[];
  uses: { targetPest: string; maxAmountPerHa: number; productUnit: string; phiDays: number | null; phiSimulated: boolean }[] };
const blankIngredient = (): Ingredient => ({ substanceId: '', concentration: '', concentrationUnit: 'G/L' });
const blankUse = (): Use => ({ targetPest: '', maxAmountPerHa: '', productUnit: 'L', phiDays: '', phiSimulated: false });

export function PesticideCatalogManager() {
  const [products, setProducts] = useState<Product[]>([]);
  const [markets, setMarkets] = useState<{ id: string; code: string; name: string }[]>([]);
  const [substances, setSubstances] = useState<{ id: string; code: string; name: string }[]>([]);
  const [marketId, setMarketId] = useState(''); const [name, setName] = useState('');
  const [category, setCategory] = useState('Trừ sâu'); const [sourceReference, setSourceReference] = useState('DEMO · label not independently verified');
  const [ingredients, setIngredients] = useState<Ingredient[]>([blankIngredient()]);
  const [uses, setUses] = useState<Use[]>([blankUse()]); const [archived, setArchived] = useState(false);
  const [editing, setEditing] = useState<Product | null>(null);
  const [retry, setRetry] = useState(0); const [error, setError] = useState('');
  const [notice, setNotice] = useState(''); const [busy, setBusy] = useState(false);
  useEffect(() => {
    const controller = new AbortController();
    void Promise.all([
      api<{ items: Product[] }>('/api/pesticide-products?includeArchived=true', { signal: controller.signal }),
      api<{ items: typeof markets }>('/api/markets?pageSize=100', { signal: controller.signal }),
      api<{ items: typeof substances }>('/api/active-substances?pageSize=100', { signal: controller.signal })
    ]).then(([p, m, s]) => { setProducts(p.items); setMarkets(m.items); setSubstances(s.items); })
      .catch(cause => { if (!controller.signal.aborted) setError(errorMessage(cause)); });
    return () => controller.abort();
  }, [retry]);
  function reset() { setEditing(null); setName(''); setCategory('Trừ sâu'); setSourceReference('DEMO · label not independently verified');
    setIngredients([blankIngredient()]); setUses([blankUse()]); setArchived(false); }
  function select(product: Product) { setEditing(product); setMarketId(product.marketId); setName(product.name);
    setCategory(product.category); setSourceReference(product.sourceReference); setArchived(product.isArchived);
    setIngredients(product.ingredients.map(i => ({ substanceId: i.substanceId, concentration: String(i.concentration), concentrationUnit: i.concentrationUnit })));
    setUses(product.uses.map(u => ({ targetPest: u.targetPest, maxAmountPerHa: String(u.maxAmountPerHa), productUnit: u.productUnit,
      phiDays: u.phiDays === null ? '' : String(u.phiDays), phiSimulated: u.phiSimulated }))); }
  async function save(event: FormEvent) {
    event.preventDefault(); if (busy) return; setBusy(true); setError(''); setNotice('');
    try {
      const body = { marketId, name: name.trim(), category: category.trim(), sourceReference: sourceReference.trim(),
        isArchived: archived, expectedVersion: editing?.version ?? null,
        ingredients: ingredients.map(i => ({ ...i, concentration: Number(i.concentration) })),
        uses: uses.map(u => ({ ...u, maxAmountPerHa: Number(u.maxAmountPerHa), phiDays: u.phiDays ? Number(u.phiDays) : null })) };
      await api(editing ? `/api/pesticide-products/${editing.id}` : '/api/pesticide-products', {
        method: editing ? 'PUT' : 'POST', body: JSON.stringify(body) });
      setNotice('Đã lưu sản phẩm tham khảo. Quy tắc đủ điều kiện thu mua vẫn được quản lý riêng.'); reset(); setRetry(v => v + 1);
    } catch (cause) { setError(errorMessage(cause)); } finally { setBusy(false); }
  }
  return <section className="panel"><h2>Danh mục thuốc tham khảo</h2>
    <p className="muted">Một sản phẩm có thể chứa nhiều hoạt chất và nhiều đối tượng sử dụng. Dữ liệu demo không tự cho phép phun hoặc xác nhận đạt MRL.</p>
    {error && <p role="alert" className="notice error">{error}</p>}{notice && <p role="status" className="notice">{notice}</p>}
    <div className="table-scroll"><table><thead><tr><th>Thị trường</th><th>Sản phẩm</th><th>Hoạt chất</th><th>Liều tối đa / PHI tham khảo</th><th></th></tr></thead><tbody>
      {products.map(product => <tr key={product.id}><td>{markets.find(x => x.id === product.marketId)?.code ?? product.marketId}</td>
        <td>{product.name}{product.isArchived ? ' · archived' : ''}<div className="muted small">{product.category}</div></td>
        <td>{product.ingredients.map(i => i.substanceName).join(', ')}</td>
        <td>{product.uses.map(u => `${u.targetPest}: ${u.maxAmountPerHa} ${u.productUnit}/ha · PHI ${u.phiDays ?? '?'} ngày${u.phiSimulated ? ' (demo)' : ''}`).join('; ')}</td>
        <td><button type="button" className="text-button" onClick={() => select(product)}>Sửa</button></td></tr>)}</tbody></table></div>
    <form onSubmit={save}><h3>{editing ? `Sửa ${editing.name}` : 'Thêm sản phẩm tham khảo'}</h3>
      <div className="form-columns"><label>Thị trường<select required value={marketId} onChange={e => setMarketId(e.target.value)}><option value="">Chọn thị trường</option>{markets.map(m => <option key={m.id} value={m.id}>{m.code} · {m.name}</option>)}</select></label>
      <label>Tên sản phẩm<input required maxLength={300} value={name} onChange={e => setName(e.target.value)} /></label></div>
      <div className="form-columns"><label>Nhóm<input required maxLength={50} value={category} onChange={e => setCategory(e.target.value)} /></label>
      <label>Nguồn tham khảo<input required maxLength={1000} value={sourceReference} onChange={e => setSourceReference(e.target.value)} /></label></div>
      <h4>Hoạt chất trong sản phẩm</h4>{ingredients.map((i, index) => <div className="form-columns" key={index}>
        <label>Hoạt chất<select required value={i.substanceId} onChange={e => setIngredients(v => v.map((row, n) => n === index ? { ...row, substanceId: e.target.value } : row))}><option value="">Chọn</option>{substances.map(s => <option key={s.id} value={s.id}>{s.name}</option>)}</select></label>
        <label>Nồng độ<input required type="number" min="0.000001" step="any" value={i.concentration} onChange={e => setIngredients(v => v.map((row, n) => n === index ? { ...row, concentration: e.target.value } : row))} /></label>
        <label>Đơn vị<select value={i.concentrationUnit} onChange={e => setIngredients(v => v.map((row, n) => n === index ? { ...row, concentrationUnit: e.target.value } : row))}>{['G/L','G/KG','MG/L','MG/KG','%'].map(u => <option key={u}>{u}</option>)}</select></label>
        {ingredients.length > 1 && <button type="button" onClick={() => setIngredients(v => v.filter((_, n) => n !== index))}>Xóa</button>}</div>)}
      <button type="button" className="secondary" onClick={() => setIngredients(v => [...v, blankIngredient()])}>+ Hoạt chất</button>
      <h4>Đối tượng và liều tham khảo</h4>{uses.map((u, index) => <div className="form-columns" key={index}>
        <label>Đối tượng trên lúa<input required value={u.targetPest} onChange={e => setUses(v => v.map((row, n) => n === index ? { ...row, targetPest: e.target.value } : row))} /></label>
        <label>Liều cao / ha<input required type="number" min="0.000001" step="any" value={u.maxAmountPerHa} onChange={e => setUses(v => v.map((row, n) => n === index ? { ...row, maxAmountPerHa: e.target.value } : row))} /></label>
        <label>Đơn vị<select value={u.productUnit} onChange={e => setUses(v => v.map((row, n) => n === index ? { ...row, productUnit: e.target.value } : row))}><option value="L">L/ha</option><option value="KG">kg/ha</option></select></label>
        <label>PHI ngày (nếu biết)<input type="number" min="0" max="3650" value={u.phiDays} onChange={e => setUses(v => v.map((row, n) => n === index ? { ...row, phiDays: e.target.value } : row))} /></label>
        <label><input type="checkbox" checked={u.phiSimulated} onChange={e => setUses(v => v.map((row, n) => n === index ? { ...row, phiSimulated: e.target.checked } : row))} /> PHI giả lập</label>
        {uses.length > 1 && <button type="button" onClick={() => setUses(v => v.filter((_, n) => n !== index))}>Xóa</button>}</div>)}
      <button type="button" className="secondary" onClick={() => setUses(v => [...v, blankUse()])}>+ Đối tượng</button>
      <div className="form-footer"><label><input type="checkbox" checked={archived} onChange={e => setArchived(e.target.checked)} /> Ngừng hiển thị khi khai báo</label>
        <button disabled={busy} type="submit">{busy ? 'Đang lưu…' : 'Lưu sản phẩm'}</button>{editing && <button type="button" className="secondary" onClick={reset}>Hủy sửa</button>}</div>
    </form>
  </section>;
}
