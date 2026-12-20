import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (error: Error) => error.message, ApiError: class extends Error {} }));
import { api } from './api';
import { PreharvestPolicyControl, PreharvestReviewPanel } from './PreharvestReviewPanel';

beforeEach(() => vi.clearAllMocks());

it('checks eligibility with one click and shows the recorded reasons', async () => {
  vi.mocked(api).mockImplementation(async (path, options) => {
    if (path === '/api/preharvest/reviews?plotSeasonId=ps-1') return { items: [] } as never;
    if (path === '/api/preharvest/quick-check' && options?.method === 'POST') return {
      id: 'review-1', plotSeasonId: 'ps-1', marketId: 'market-1', harvestOn: '2026-12-30',
      status: 'REVIEW_REQUIRED', recordedStatus: 'REVIEW_REQUIRED', sprayCount: 1,
      pendingFarmerSubmissionCount: 0, incompleteSprayItemCount: 0, noSpraysConfirmed: false,
      evidenceRef: 'Notebook page 4', reason: 'Label rule missing',
      findings: ['An effective reviewed rule is required.'], harvestDateSource: 'Farmer estimate dated 2026-12-17',
      reviewedAt: '2026-12-17T00:00:00Z', reviewedBy: 'user-1',
    } as never;
    throw new Error(`Unexpected request: ${path}`);
  });
  const user = userEvent.setup();
  render(<PreharvestReviewPanel plotSeasonId="ps-1" selectedId="" onSelect={() => {}} showSelection={false} />);
  await user.click(screen.getByRole('button', { name: 'Check eligibility' }));
  await waitFor(() => expect(vi.mocked(api).mock.calls.some(([path]) => path === '/api/preharvest/quick-check')).toBe(true));
  const posted = vi.mocked(api).mock.calls.find(([path]) => path === '/api/preharvest/quick-check');
  const body = JSON.parse(String(posted?.[1]?.body));
  expect(body).toEqual({ plotSeasonId: 'ps-1' });
  expect(screen.getByRole('status')).toHaveTextContent('REVIEW_REQUIRED');
  expect(screen.getByRole('status')).toHaveTextContent('An effective reviewed rule is required.');
});

it('links an eligible check to the procurement line automatically', async () => {
  vi.mocked(api).mockImplementation(async (path, options) => {
    if (path === '/api/preharvest/reviews?plotSeasonId=ps-1') return { items: [] } as never;
    if (path === '/api/preharvest/quick-check' && options?.method === 'POST') return {
      id: 'review-1', plotSeasonId: 'ps-1', marketId: 'market-1', harvestOn: '2026-12-30',
      status: 'ELIGIBLE_FOR_SAMPLING', findings: ['Sampling may proceed.'],
    } as never;
    throw new Error(`Unexpected request: ${path}`);
  });
  const onSelect = vi.fn();
  render(<PreharvestReviewPanel plotSeasonId="ps-1" selectedId="" onSelect={onSelect} />);
  await userEvent.setup().click(screen.getByRole('button', { name: 'Check eligibility' }));
  await waitFor(() => expect(onSelect).toHaveBeenCalledWith(expect.objectContaining({ id: 'review-1' })));
  expect(screen.getByRole('status')).toHaveTextContent('Sampling may proceed.');
});

it('keeps market and substance options when loading reviewed rules fails', async () => {
  vi.mocked(api).mockImplementation(async path => {
    if (path === '/api/preharvest/policy') return { requireReviewForProcurement: false, version: 0 } as never;
    if (path === '/api/plot-seasons/market-options') return { items: [{ id: 'eu', code: 'EU', name: 'European Union' }] } as never;
    if (path === '/api/active-substances?page=1&pageSize=100') return { items: [{ id: 'aceta', name: 'Acetamiprid' }] } as never;
    if (path === '/api/preharvest/use-rules') throw new Error('Rule table unavailable');
    if (path === '/api/pesticide-products?includeArchived=true') return { items: [] } as never;
    if (path === '/api/markets?pageSize=100') return { items: [{ id: 'eu', code: 'EU', name: 'European Union' }] } as never;
    if (path === '/api/active-substances?pageSize=100') return { items: [{ id: 'aceta', name: 'Acetamiprid' }] } as never;
    throw new Error(`Unexpected request: ${path}`);
  });
  render(<PreharvestPolicyControl />);
  expect(await screen.findByRole('option', { name: 'European Union' })).toBeInTheDocument();
  expect((await screen.findAllByRole('option', { name: 'Acetamiprid' })).length).toBeGreaterThan(0);
  expect((await screen.findAllByRole('alert')).some(node => node.textContent?.includes('Reviewed use rules: Rule table unavailable'))).toBe(true);
});
