import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (error: Error) => error.message, ApiError: class extends Error {} }));
import { api } from './api';
import { PreharvestPolicyControl, PreharvestReviewPanel } from './PreharvestReviewPanel';

beforeEach(() => vi.clearAllMocks());

it('records a sourced planned harvest date without manual eligibility checkboxes', async () => {
  vi.mocked(api).mockImplementation(async (path, options) => {
    if (path === '/api/preharvest/reviews?plotSeasonId=ps-1') return { items: [] } as never;
    if (path === '/api/plot-seasons/market-options') return { items: [{ id: 'market-1', code: 'VN', name: 'Vietnam' }] } as never;
    if (path === '/api/preharvest/reviews' && options?.method === 'POST') return {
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
  await user.click(screen.getByRole('button', { name: 'Record a preharvest review' }));
  await user.selectOptions(await screen.findByLabelText('Intended destination market'), 'market-1');
  await user.type(screen.getByLabelText('Planned harvest date'), '2026-12-30');
  await user.type(screen.getByLabelText('Source of planned harvest date'), 'Farmer estimate dated 2026-12-17');
  await user.type(screen.getByLabelText('Evidence reference'), 'Notebook page 4');
  await user.type(screen.getByLabelText('Reason / finding'), 'Label rule missing');
  expect(screen.queryByLabelText(/Product label and cultivation-use conditions were checked/)).not.toBeInTheDocument();
  await user.click(screen.getByRole('button', { name: 'Check and record screening' }));
  await waitFor(() => expect(vi.mocked(api).mock.calls.some(([path]) => path === '/api/preharvest/reviews')).toBe(true));
  const posted = vi.mocked(api).mock.calls.find(([path]) => path === '/api/preharvest/reviews');
  const body = JSON.parse(String(posted?.[1]?.body));
  expect(body).toMatchObject({ plotSeasonId: 'ps-1', marketId: 'market-1', harvestOn: '2026-12-30', harvestDateSource: 'Farmer estimate dated 2026-12-17' });
  expect(body).not.toHaveProperty('useConditionsChecked');
  expect(body).not.toHaveProperty('noSpraysConfirmed');
});

it('keeps market and substance options when loading reviewed rules fails', async () => {
  vi.mocked(api).mockImplementation(async path => {
    if (path === '/api/preharvest/policy') return { requireReviewForProcurement: false, version: 0 } as never;
    if (path === '/api/plot-seasons/market-options') return { items: [{ id: 'eu', code: 'EU', name: 'European Union' }] } as never;
    if (path === '/api/active-substances?page=1&pageSize=100') return { items: [{ id: 'aceta', name: 'Acetamiprid' }] } as never;
    if (path === '/api/preharvest/use-rules') throw new Error('Rule table unavailable');
    throw new Error(`Unexpected request: ${path}`);
  });
  render(<PreharvestPolicyControl />);
  expect(await screen.findByRole('option', { name: 'European Union' })).toBeInTheDocument();
  expect(await screen.findByRole('option', { name: 'Acetamiprid' })).toBeInTheDocument();
  expect(await screen.findByRole('alert')).toHaveTextContent('Reviewed use rules: Rule table unavailable');
});
