import { useEffect, useState } from 'react';
import { api, errorMessage } from './api';

type CalendarRow = { plotSeasonId: string; plotCode: string; farmerCode: string; farmerName: string;
  seasonName: string; plannedHarvestOn: string | null; reportedHarvestOn: string | null;
  plannedProcurementOn: string | null; lastSprayOn: string | null; sprayCount: number;
  purchasedOn: string | null; recordedReviewStatus: string | null; status: string; attention: string | null };
type CalendarPage = { items: CalendarRow[]; page: number; totalCount: number; hasMore: boolean; from: string; to: string };
function currentMonth() { return new Intl.DateTimeFormat('sv-SE', { timeZone: 'Asia/Ho_Chi_Minh', year: 'numeric', month: '2-digit' }).format(new Date()); }
function shift(month: string, offset: number) { const [year, value] = month.split('-').map(Number); return new Date(Date.UTC(year, value - 1 + offset, 1)).toISOString().slice(0, 7); }
const attentionText: Record<string, string> = {
  APPOINTMENT_BEFORE_HARVEST: 'Ngày hẹn sớm hơn ngày Farmer báo đã thu hoạch',
  HARVEST_DATE_MISSING: 'Chưa có ngày thu hoạch',
  SCREENING_NOT_RECORDED: 'Chưa có review trước thu mua'
};

export function PurchasingCalendar({ onOpenPlotSeason }: { onOpenPlotSeason: (id: string) => void }) {
  const [month, setMonth] = useState(currentMonth);
  const [query, setQuery] = useState(''); const [search, setSearch] = useState('');
  const [page, setPage] = useState(1); const [data, setData] = useState<CalendarPage | null>(null);
  const [error, setError] = useState(''); const [retry, setRetry] = useState(0);
  useEffect(() => {
    const controller = new AbortController(); setData(null); setError('');
    const [year, value] = month.split('-').map(Number);
    const last = new Date(Date.UTC(year, value, 0)).getUTCDate();
    const params = new URLSearchParams({ from: `${month}-01`, to: `${month}-${String(last).padStart(2, '0')}`,
      page: String(page), pageSize: '30' });
    if (search) params.set('q', search);
    void api<CalendarPage>(`/api/crop-calendar/overview?${params}`, { signal: controller.signal })
      .then(setData).catch(cause => { if (!controller.signal.aborted) setError(errorMessage(cause)); });
    return () => controller.abort();
  }, [month, page, search, retry]);
  return <section className="panel capture-section"><div className="capture-section-heading"><div>
    <span className="eyebrow">PURCHASING PLAN</span><h2>Lịch thu mua theo thửa–vụ</h2>
    <p className="muted">Ngày Farmer khai, ngày hẹn và phiếu PRC được hiển thị riêng. Trạng thái review là bản ghi lịch sử; mở thửa để kiểm tra hiệu lực trước khi thu mua.</p>
  </div><div className="calendar-month-controls"><button className="secondary" onClick={() => { setMonth(v => shift(v, -1)); setPage(1); }}>←</button>
    <strong>{month}</strong><button className="secondary" onClick={() => { setMonth(v => shift(v, 1)); setPage(1); }}>→</button></div></div>
    <form onSubmit={event => { event.preventDefault(); setSearch(query.trim()); setPage(1); }} className="calendar-search">
      <label>Tìm Farmer hoặc thửa<input value={query} onChange={event => setQuery(event.target.value)} maxLength={100} placeholder="Tên hoặc mã" /></label>
      <button type="submit">Tìm</button></form>
    {error && <p role="alert" className="notice error">{error} <button type="button" onClick={() => setRetry(v => v + 1)}>Tải lại</button></p>}
    {!data && !error && <p>Đang tải lịch…</p>}
    {data && <><div className="table-scroll"><table><thead><tr><th>Farmer / thửa</th><th>Trạng thái</th><th>Phun gần nhất</th>
      <th>Dự kiến thu hoạch</th><th>Đã thu hoạch (Farmer)</th><th>Hẹn thu mua</th><th>PRC</th><th>Cần chú ý</th></tr></thead><tbody>
      {data.items.map(row => <tr key={row.plotSeasonId}><td><button className="text-button" onClick={() => onOpenPlotSeason(row.plotSeasonId)}>
        {row.farmerCode} · {row.farmerName} / {row.plotCode} ↗</button><div className="muted small">{row.seasonName}</div></td>
        <td>{row.status}<div className="muted small">Review: {row.recordedReviewStatus ?? 'chưa ghi'}</div></td>
        <td>{row.lastSprayOn ?? '—'}{row.sprayCount ? ` · ${row.sprayCount} lần` : ''}</td>
        <td>{row.plannedHarvestOn ?? '—'}</td><td>{row.reportedHarvestOn ?? '—'}</td>
        <td>{row.plannedProcurementOn ?? '—'}</td><td>{row.purchasedOn ?? '—'}</td>
        <td>{row.attention ? attentionText[row.attention] ?? row.attention : '—'}</td></tr>)}</tbody></table></div>
      {!data.items.length && <p>Không có thửa–vụ trong khoảng này.</p>}
      <div className="farmer-pagination"><span>Trang {data.page} · {data.totalCount} thửa–vụ</span>
        <button className="secondary" disabled={page === 1} onClick={() => setPage(v => v - 1)}>Trước</button>
        <button className="secondary" disabled={!data.hasMore} onClick={() => setPage(v => v + 1)}>Sau</button></div></>}
  </section>;
}
