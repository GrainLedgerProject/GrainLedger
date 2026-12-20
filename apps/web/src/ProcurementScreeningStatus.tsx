import { useEffect, useState } from 'react';
import { api, errorMessage } from './api';
import type { PreharvestReview } from './PreharvestReviewPanel';

export function ProcurementScreeningStatus({ plotSeasonId, harvestedOn, selectedId, required = false, onSelect }: {
  plotSeasonId: string;
  harvestedOn: string;
  selectedId: string;
  required?: boolean;
  onSelect: (review: PreharvestReview | null) => void;
}) {
  const [latest, setLatest] = useState<PreharvestReview | null>(null);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState('');

  useEffect(() => {
    const controller = new AbortController();
    setLatest(null); setLoading(true); setError('');
    void api<{ items: PreharvestReview[] }>(
      `/api/preharvest/reviews?plotSeasonId=${encodeURIComponent(plotSeasonId)}`,
      { signal: controller.signal },
    ).then(response => setLatest(response.items[0] ?? null))
      .catch(cause => { if (!controller.signal.aborted) setError(errorMessage(cause)); })
      .finally(() => { if (!controller.signal.aborted) setLoading(false); });
    return () => controller.abort();
  }, [plotSeasonId]);

  useEffect(() => {
    if (loading || error) return;
    const eligible = latest?.status === 'ELIGIBLE_FOR_SAMPLING' ? latest : null;
    if ((eligible?.id ?? '') !== selectedId) onSelect(eligible);
  }, [latest, loading, error, selectedId, onSelect]);

  return <div className="capture-item-row">
    <strong>Preharvest screening</strong>
    {loading && <p className="muted small">Loading the latest result…</p>}
    {error && <p className="notice error" role="alert">Could not load screening: {error}</p>}
    {!loading && !error && !latest && <p className="notice pending">{required ? 'No screening result yet. Check eligibility on the plot-season page before registering this receipt.' : 'No screening result has been recorded for this plot-season.'}</p>}
    {!loading && !error && latest && <>
      <p className="muted small">Latest result for harvest {latest.harvestOn}: <strong>{latest.status}</strong>.</p>
      {latest.status === 'ELIGIBLE_FOR_SAMPLING'
        ? <p className="muted small">Linked automatically. The actual harvest date and current rules will be checked again when this receipt is saved.</p>
        : <p className="notice pending">This plot-season needs a new eligibility check on its plot-season page before procurement.</p>}
      {harvestedOn && harvestedOn !== latest.harvestOn && <p className="muted small">Actual harvest {harvestedOn} differs from the screened date; the server will reassess it on save.</p>}
      {latest.status !== 'ELIGIBLE_FOR_SAMPLING' && latest.findings?.length > 0 && <ul>{latest.findings.map((finding, index) => <li key={index}>{finding}</li>)}</ul>}
    </>}
  </div>;
}
