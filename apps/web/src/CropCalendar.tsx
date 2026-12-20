import { useEffect, useMemo, useState, type FormEvent } from 'react';
import { api, errorMessage } from './api';

type MilestoneKind = 'SOWN' | 'PLANNED_HARVEST' | 'HARVEST_REPORTED' | 'PLANNED_PROCUREMENT';
type Milestone = { kind: MilestoneKind; date: string; revision: number; evidenceRef: string | null; recordedAt: string };
type CalendarSprayProduct = { name: string; appliedAmount: number | null; appliedUnit: string | null;
  activeSubstances: string[]; phiDays: number | null; phiSimulated: boolean; earliestHarvestOn: string | null; phiNote: string };
type CalendarEvent = { kind: string; date: string; label: string; source: string; reference: string | null;
  treatedAreaHa?: number | null; sprayProducts?: CalendarSprayProduct[] | null };
type CalendarData = { plotSeasonId: string; plotCode: string; seasonName: string; farmerCode: string; status: string;
  canRecordFarmerDates: boolean; canPlanProcurement: boolean; milestones: Milestone[]; events: CalendarEvent[]; warnings: string[] };
const labels: Record<MilestoneKind, string> = {
  SOWN: 'Ngày gieo', PLANNED_HARVEST: 'Ngày dự kiến thu hoạch',
  HARVEST_REPORTED: 'Ngày đã thu hoạch (Farmer khai)', PLANNED_PROCUREMENT: 'Ngày hẹn thu mua'
};
function localToday() { return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Asia/Ho_Chi_Minh' }).format(new Date()); }
function monthStart(date: string) { return date.slice(0, 7); }
function shiftMonth(month: string, amount: number) { const [year, value] = month.split('-').map(Number); return new Date(Date.UTC(year, value - 1 + amount, 1)).toISOString().slice(0, 7); }
function daysInMonth(month: string) { const [year, value] = month.split('-').map(Number); return new Date(Date.UTC(year, value, 0)).getUTCDate(); }
function mondayOffset(month: string) { const day = new Date(`${month}-01T00:00:00Z`).getUTCDay(); return (day + 6) % 7; }

export function CropCalendar({ plotSeasonId }: { plotSeasonId: string }) {
  const [data, setData] = useState<CalendarData | null>(null);
  const [month, setMonth] = useState(() => monthStart(localToday()));
  const [kind, setKind] = useState<MilestoneKind>('SOWN'); const [date, setDate] = useState('');
  const [evidenceRef, setEvidenceRef] = useState(''); const [busy, setBusy] = useState(false);
  const [error, setError] = useState(''); const [notice, setNotice] = useState(''); const [retry, setRetry] = useState(0);
  useEffect(() => {
    if (!plotSeasonId) { setData(null); return; }
    const controller = new AbortController(); setData(null); setError('');
    void api<CalendarData>(`/api/crop-calendar/plot-seasons/${encodeURIComponent(plotSeasonId)}`, { signal: controller.signal })
      .then(value => { setData(value); if (value.events.length) setMonth(monthStart(value.events[value.events.length - 1].date)); })
      .catch(cause => { if (!controller.signal.aborted) setError(errorMessage(cause)); });
    return () => controller.abort();
  }, [plotSeasonId, retry]);
  const allowed = data?.canRecordFarmerDates ? (['SOWN', 'PLANNED_HARVEST', 'HARVEST_REPORTED'] as MilestoneKind[])
    : data?.canPlanProcurement ? (['PLANNED_PROCUREMENT'] as MilestoneKind[]) : [];
  const chosenKind = allowed.includes(kind) ? kind : allowed[0];
  const eventsByDate = useMemo(() => new Map<string, CalendarEvent[]>(
    [...new Set((data?.events ?? []).map(event => event.date))].map(day => [day, data?.events.filter(event => event.date === day) ?? []])), [data]);
  const offset = mondayOffset(month); const days = daysInMonth(month);
  const cells = Array.from({ length: Math.ceil((offset + days) / 7) * 7 }, (_, index) => {
    const day = index - offset + 1; return day > 0 && day <= days ? `${month}-${String(day).padStart(2, '0')}` : null;
  });
  async function save(event: FormEvent) {
    event.preventDefault(); if (!chosenKind || !date || busy) return;
    setBusy(true); setError(''); setNotice('');
    try {
      await api(`/api/crop-calendar/plot-seasons/${encodeURIComponent(plotSeasonId)}/milestones`, {
        method: 'POST', body: JSON.stringify({ kind: chosenKind, date,
          expectedRevision: data?.milestones.find(row => row.kind === chosenKind)?.revision ?? 0,
          evidenceRef: evidenceRef.trim() || null }) });
      setNotice('Đã ghi nhận ngày. Lịch sẽ tải lại để hiển thị thông tin mới.');
      setDate(''); setEvidenceRef(''); setRetry(value => value + 1);
    } catch (cause) { setError(errorMessage(cause)); }
    finally { setBusy(false); }
  }
  return <section className="panel crop-calendar"><div className="crop-calendar-title"><div><h2>Lịch mùa vụ</h2>
    <p className="muted">{data ? `${data.farmerCode} · ${data.plotCode} · ${data.seasonName} · ${data.status}` : 'Các mốc gắn với từng thửa trong vụ.'}</p></div>
    <div><button type="button" className="secondary" onClick={() => setMonth(value => shiftMonth(value, -1))}>←</button>
      <strong>{month}</strong><button type="button" className="secondary" onClick={() => setMonth(value => shiftMonth(value, 1))}>→</button></div></div>
    {!plotSeasonId && <p>Chọn một thửa–vụ để xem lịch.</p>}
    {error && <p role="alert" className="notice error">{error} <button type="button" onClick={() => setRetry(value => value + 1)}>Tải lại</button></p>}
    {notice && <p role="status" className="notice">{notice}</p>}
    {plotSeasonId && !data && !error && <p>Đang tải lịch…</p>}
    {data && <><div className="crop-calendar-grid" role="grid" aria-label={`Lịch ${month}`}>
      {['T2', 'T3', 'T4', 'T5', 'T6', 'T7', 'CN'].map(day => <strong key={day} className="crop-calendar-weekday">{day}</strong>)}
      {cells.map((day, index) => <div key={index} className={`crop-calendar-day${day ? '' : ' empty'}`} role="gridcell">
        {day && <><strong>{Number(day.slice(-2))}</strong>{eventsByDate.get(day)?.map((item, n) =>
          <span key={`${item.kind}-${n}`} className={`crop-calendar-event${item.kind === 'PHI_END' ? ' phi-end' : ''}`} title={`${item.source}${item.reference ? ` · ${item.reference}` : ''}`}>{item.label}</span>)}</>}
      </div>)}</div>
      {data.warnings.map((warning, index) => <p key={index} className="notice error" role="alert">{warning}</p>)}
      <div className="crop-calendar-history"><h3>Các mốc của thửa–vụ</h3>{data.events.length ? <ul>{data.events.map((item, index) =>
        <li key={`${item.kind}-${item.date}-${index}`}><strong>{item.date}</strong> · {item.label} <span className="muted">({item.source}{item.reference ? ` · ${item.reference}` : ''})</span>
          {item.kind === 'SPRAY' && <div className="crop-calendar-spray-detail">
            <div>Diện tích đã phun: {item.treatedAreaHa == null ? 'chưa ghi' : `${item.treatedAreaHa} ha`}</div>
            {item.sprayProducts?.map((product, productIndex) => <div key={productIndex}>
              <strong>{product.name}</strong> · Lượng thuốc: {product.appliedAmount == null ? 'chưa ghi' : `${product.appliedAmount} ${product.appliedUnit ?? ''}`}
              {product.activeSubstances.length > 0 && <> · Hoạt chất: {product.activeSubstances.join(', ')}</>}
              <div>PHI tham khảo: {product.phiDays == null ? 'chưa có' : `${product.phiDays} ngày${product.phiSimulated ? ' (demo)' : ''}`}
                {product.earliestHarvestOn && ` · Mốc hết PHI: ${product.earliestHarvestOn}`}. {product.phiNote}</div>
            </div>)}
          </div>}
        </li>)}</ul> : <p>Chưa có mốc nào.</p>}</div>
      {allowed.length > 0 && <form onSubmit={save} className="crop-calendar-form"><h3>Ghi nhận mốc mới hoặc điều chỉnh</h3>
        <p className="muted">Điều chỉnh tạo một phiên bản mới; lịch giữ lại bản ghi cũ để truy vết. Ngày Farmer báo thu hoạch chưa thay thế ngày Purchasing ghi trên PRC.</p>
        <div className="form-columns"><label>Mốc<select value={chosenKind} onChange={event => { setKind(event.target.value as MilestoneKind); setDate(''); }} disabled={busy}>
          {allowed.map(option => <option key={option} value={option}>{labels[option]}</option>)}</select></label>
        <label>Ngày<input type="date" required value={date} max={chosenKind === 'SOWN' || chosenKind === 'HARVEST_REPORTED' ? localToday() : undefined}
          onChange={event => setDate(event.target.value)} disabled={busy} /></label></div>
        <label>Tham chiếu chứng cứ (nếu có)<input value={evidenceRef} maxLength={500} onChange={event => setEvidenceRef(event.target.value)} disabled={busy} /></label>
        <button disabled={busy || !date}>{busy ? 'Đang lưu…' : 'Lưu mốc'}</button></form>}
    </>}
  </section>;
}
