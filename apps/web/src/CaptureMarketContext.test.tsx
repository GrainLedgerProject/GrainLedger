import { render, screen, waitFor } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
import { MarketFields, SprayMarketReference } from './CaptureMarketContext';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message }));
import { api } from './api';
beforeEach(() => vi.clearAllMocks());
it('keeps optional input usable if market references fail', async () => {
  vi.mocked(api).mockRejectedValue(new Error('offline'));
  render(<MarketFields marketId="" note="" onMarket={() => {}} onNote={() => {}} />);
  expect(await screen.findByRole('alert')).toHaveTextContent('Market reference unavailable');
  expect(screen.getByRole('combobox', { name: 'Target market' })).not.toBeRequired();
});
it('asks for a substance before showing the missing paddy MRL reason', async () => {
  vi.mocked(api).mockResolvedValue({ advisoryKind: 'REFERENCE_ONLY', status: 'MRL_NOT_AVAILABLE', evaluatedAt: '2026-12-14T00:00:00Z', targetMarket: { id: 'm', code: 'VN', name: 'Vietnam' }, commitmentNote: null, mrlVersion: null, items: [] });
  const view = render(<SprayMarketReference plotSeasonId="ps" />);
  await waitFor(() => expect(screen.getByText(/Choose an active substance below/)).toBeInTheDocument());
  expect(screen.queryByText('Reference status: MRL NOT AVAILABLE')).not.toBeInTheDocument();
  view.rerender(<SprayMarketReference plotSeasonId="ps" substanceIds={['a']} />);
  await waitFor(() => expect(screen.getByText('Reference status: MRL NOT AVAILABLE')).toBeInTheDocument());
  expect(screen.getByText(/No published, currently effective PADDY MRL table/)).toBeInTheDocument();
  expect(screen.getByText(/not a measured residue/)).toBeInTheDocument();
  expect(screen.queryByText(/^PASS$/)).not.toBeInTheDocument();
});
