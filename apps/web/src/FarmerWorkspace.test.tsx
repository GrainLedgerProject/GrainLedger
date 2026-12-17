import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message, ApiError: class extends Error {} }));
import { api, type User } from './api';
import { FarmerWorkspace } from './FarmerWorkspace';
import { FarmerInvitationAccept } from './FarmerCommands';
const user: User = { id: 'farmer-1', email: 'farmer@example.test', displayName: 'Farmer A', phoneNumber: null, role: 'Farmer', organizationId: null, organizationName: null, isActive: true, permissions: ['farmer.self.read', 'farmer.submissions.write'] };
beforeEach(() => { vi.clearAllMocks(); sessionStorage.clear(); });
const emptyOverview = { plots: [], procurements: [], page: 1, totalCount: 0, hasMore: false, purchaseSummary: { currency: 'VND', recordedValue: '0', pricedLines: 0, totalLines: 0, completeness: 'NOT_RECORDED' } };
it('shows assigned companies without exposing procurement costs or stock controls', async () => {
  vi.mocked(api).mockImplementation(async path => {
    if (String(path).startsWith('/api/farmer/me/overview')) return emptyOverview as never;
    if (path === '/api/farmer/me/assignments') return { items: [{ id: 'assignment-1', companyId: 'company-1', companyName: 'Exporter A', plotSeasonId: 'ps-1', code: 'PLT-01', name: 'Season', riceVariety: 'ST25', targetMarketId: 'market-1', targetMarketName: 'Vietnam', commitmentNote: 'Reported field record', startsOn: '2026-01-01', endsOn: '2027-01-01' }] } as never;
    return { items: [], hasMore: false } as never;
  });
  render(<FarmerWorkspace user={user} onReload={() => {}} onLogout={() => {}} />);
  expect(await screen.findByText(/Exporter A · PLT-01 · Season · ST25/)).toBeInTheDocument();
  expect(screen.getByText(/Target market: Vietnam/)).toBeInTheDocument();
  expect(screen.getByText(/Commitment: Reported field record/)).toBeInTheDocument();
  expect(screen.queryByRole('heading', { name: 'Recorded actual costs' })).not.toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Ledger' })).not.toBeInTheDocument();
  expect(vi.mocked(api).mock.calls.every(([p]) => String(p).startsWith('/api/farmer/me/'))).toBe(true);
});
it('requires an assigned plot-season before saving a draft', async () => {
  vi.mocked(api).mockImplementation(async path => String(path).startsWith('/api/farmer/me/overview') ? emptyOverview as never : { items: [], hasMore: false } as never);
  render(<FarmerWorkspace user={user} onReload={() => {}} onLogout={() => {}} />);
  expect(await screen.findByText(/No active assignments available/)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Save draft' })).toBeDisabled();
});
it('shows own plots and PRC value without calling it a payment', async () => {
  vi.mocked(api).mockImplementation(async path => {
    if (String(path).startsWith('/api/farmer/me/overview')) return { plots: [{ id: 'plot-1', companyId: 'company-1', companyName: 'Exporter A', code: 'PLT-01', areaHa: 0.8 }], procurements: [{ id: 'prc-1', companyId: 'company-1', companyName: 'Exporter A', code: 'PRC-001', receivedAt: '2026-12-15T08:00:00Z', status: 'COMMITTED', lines: [{ id: 'line-1', lineNo: 1, plotSeasonId: 'ps-1', plotCode: 'PLT-01', riceVariety: 'ST25', netMassKg: '100.000000', moisturePercent: '22', unitPricePerKg: '7000', purchaseValueVnd: '700000' }] }], page: 1, totalCount: 1, hasMore: false, purchaseSummary: { currency: 'VND', recordedValue: '700000', pricedLines: 1, totalLines: 1, completeness: 'COMPLETE' } } as never;
    return { items: [], hasMore: false } as never;
  });
  render(<FarmerWorkspace user={user} onReload={() => {}} onLogout={() => {}} />);
  expect(await screen.findByText('PRC-001')).toBeInTheDocument();
  expect(screen.getAllByText('PLT-01').length).toBeGreaterThan(0);
  expect(screen.getAllByText('700,000 VND').length).toBeGreaterThan(0);
  expect(screen.getByText('100 kg')).toBeInTheDocument();
  expect(screen.getByText(/not an amount paid/)).toBeInTheDocument();
});
it('retries an uncertain invitation acceptance with the exact same operation', async () => {
  vi.mocked(api).mockRejectedValueOnce(new Error('Connection interrupted')).mockResolvedValueOnce({ id: 'link-1' });
  render(<FarmerInvitationAccept userId="pending-user" onAccepted={() => {}} />);
  const browser = userEvent.setup();
  await browser.type(screen.getByLabelText('Invitation token'), 'one-use-secret');
  await browser.click(screen.getByRole('button', { name: 'Accept invitation' }));
  expect(await screen.findByRole('alert')).toHaveTextContent('Connection interrupted');
  await browser.click(screen.getByRole('button', { name: 'Retry pending operation' }));
  await waitFor(() => expect(screen.getByText(/Invitation accepted/)).toBeInTheDocument());
  const calls = vi.mocked(api).mock.calls;
  expect(calls).toHaveLength(2); expect(calls[0][1]?.body).toEqual(calls[1][1]?.body);
  expect(sessionStorage.getItem('grainledger:farmer-command:pending-user:accept')).toBeNull();
});
