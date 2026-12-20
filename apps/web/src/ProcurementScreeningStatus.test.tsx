import { useState } from 'react';
import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (error: Error) => error.message }));
import { api } from './api';
import { ProcurementScreeningStatus } from './ProcurementScreeningStatus';
import type { PreharvestReview } from './PreharvestReviewPanel';

beforeEach(() => vi.clearAllMocks());

function Host({ harvestedOn = '2026-12-25' }: { harvestedOn?: string }) {
  const [selectedId, setSelectedId] = useState('');
  return <><ProcurementScreeningStatus plotSeasonId="ps-1" harvestedOn={harvestedOn} selectedId={selectedId}
    onSelect={(review: PreharvestReview | null) => setSelectedId(review?.id ?? '')} />
    <output data-testid="selected">{selectedId}</output></>;
}

it('links the latest eligible result without repeating the check in the PRC form', async () => {
  vi.mocked(api).mockResolvedValue({ items: [{ id: 'review-2', status: 'ELIGIBLE_FOR_SAMPLING', harvestOn: '2026-12-24' }] } as never);
  render(<Host />);
  await waitFor(() => expect(screen.getByTestId('selected')).toHaveTextContent('review-2'));
  expect(screen.getByText(/Actual harvest 2026-12-25 differs/)).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Check eligibility' })).not.toBeInTheDocument();
});

it('does not link a result that requires review', async () => {
  vi.mocked(api).mockResolvedValue({ items: [{ id: 'review-3', status: 'REVIEW_REQUIRED', harvestOn: '2026-12-24', findings: ['Spray history changed.'] }] } as never);
  render(<Host />);
  expect(await screen.findByText('Spray history changed.')).toBeInTheDocument();
  expect(screen.getByTestId('selected')).toHaveTextContent('');
});
