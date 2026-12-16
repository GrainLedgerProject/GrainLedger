import { useEffect, useState } from 'react';
import { api, errorMessage } from './api';

type Plot = { id: string; companyId: string; companyName: string; code: string; areaHa: number };
type Line = { id: string; lineNo: number; plotSeasonId: string; plotCode: string; riceVariety: string; netMassKg: string; moisturePercent: string; unitPricePerKg: string | null; purchaseValueVnd: string | null };
type Receipt = { id: string; companyId: string; companyName: string; code: string; receivedAt: string; status: string; lines: Line[] };
type Overview = { plots: Plot[]; procurements: Receipt[]; page: number; totalCount: number; hasMore: boolean; purchaseSummary: { currency: string; recordedValue: string; pricedLines: number; totalLines: number; completeness: string } };

function grouped(value: string) {
  const [whole, fraction] = value.split('.');
  const decimal = fraction?.replace(/0+$/, '');
  return whole.replace(/\B(?=(\d{3})+(?!\d))/g, ',') + (decimal ? `.${decimal}` : '');
}

export function FarmerOverview() {
  const [data, setData] = useState<Overview | null>(null);
  const [page, setPage] = useState(1);
  const [error, setError] = useState('');
  useEffect(() => {
    const controller = new AbortController();
    setError('');
    void api<Overview>(`/api/farmer/me/overview?page=${page}&pageSize=25`, { signal: controller.signal })
      .then(setData).catch(e => { if (!controller.signal.aborted) setError(errorMessage(e)); });
    return () => controller.abort();
  }, [page]);
  return <>
    {error && <p role="alert" className="notice error">{error}</p>}
    {!data && !error && <p role="status">Loading plots and procurement receipts…</p>}
    <section className="panel"><h2>My plots</h2>{data?.plots.length ? <div className="table-scroll"><table><thead><tr><th>Company</th><th>Plot</th><th>Area (ha)</th></tr></thead><tbody>{data.plots.map(plot => <tr key={plot.id}><td>{plot.companyName}</td><td>{plot.code}</td><td>{plot.areaHa}</td></tr>)}</tbody></table></div> : data && <p>No linked plots are available.</p>}</section>
    <section className="panel"><h2>My procurement receipts</h2><p>Purchase value recorded on PRC lines: <strong>{data?.purchaseSummary.pricedLines ? `${grouped(data.purchaseSummary.recordedValue)} VND` : 'No price recorded'}</strong>. {data && `${data.purchaseSummary.pricedLines}/${data.purchaseSummary.totalLines} lines have a price.`} This uses the registered PRC mass and recorded purchase price, not an amount paid. Check the receiving status for whether the mill has accepted the paddy.</p>
      {data?.procurements.length ? <div className="table-scroll"><table><thead><tr><th>Receipt</th><th>Receiving status</th><th>Recorded at</th><th>Company</th><th>Plot / variety</th><th>Registered mass</th><th>Moisture</th><th>Price / kg</th><th>Recorded value</th></tr></thead><tbody>{data.procurements.flatMap(receipt => receipt.lines.map(line => <tr key={line.id}><td>{receipt.code}</td><td>{receipt.status}</td><td>{new Date(receipt.receivedAt).toLocaleString()}</td><td>{receipt.companyName}</td><td>{line.plotCode} · {line.riceVariety}</td><td>{grouped(line.netMassKg)} kg</td><td>{line.moisturePercent}%</td><td>{line.unitPricePerKg ? `${grouped(line.unitPricePerKg)} VND` : 'Not recorded'}</td><td>{line.purchaseValueVnd ? `${grouped(line.purchaseValueVnd)} VND` : 'Not recorded'}</td></tr>))}</tbody></table></div> : data && <p>No procurement receipts recorded for this farmer.</p>}
      <p>{data?.totalCount ?? 0} receipt(s)</p><button disabled={page === 1} onClick={() => setPage(n => n - 1)}>Previous receipts</button> <button disabled={!data?.hasMore} onClick={() => setPage(n => n + 1)}>Next receipts</button>
    </section>
  </>;
}
