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

it('explains the EU rice MRL scope without presenting a paddy limit as legal evidence', async () => {
  vi.mocked(api).mockResolvedValue({ advisoryKind: 'REFERENCE_ONLY', status: 'AVAILABLE', evaluatedAt: '2026-12-14T00:00:00Z', targetMarket: { id: 'eu', code: 'EU', name: 'European Union' }, commitmentNote: null, mrlVersion: { versionNo: 1, sourceRef: 'SIMULATED PADDY REFERENCE' }, items: [{ substanceId: 'a', limitValue: '0.5', unit: 'mg/kg', status: 'AVAILABLE' }] });
  const view = render(<SprayMarketReference plotSeasonId="ps" />);
  expect(await screen.findByText(/EU MRLs for rice apply directly to husked/)).toBeInTheDocument();
  view.rerender(<SprayMarketReference plotSeasonId="ps" substanceIds={['a']} />);
  expect(await screen.findByText(/EU MRLs for rice apply directly to husked/)).toBeInTheDocument();
  expect(screen.queryByText(/SIMULATED PADDY REFERENCE/)).not.toBeInTheDocument();
  expect(screen.queryByText(/0.5 mg\/kg/)).not.toBeInTheDocument();
  expect(screen.queryByText('Reference status: AVAILABLE')).not.toBeInTheDocument();
});
