import { render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message, ApiError: class extends Error {} }));
import { api, type User } from './api';
import { FarmerWorkspace } from './FarmerWorkspace';
import { FarmerInvitationAccept } from './FarmerCommands';
const user: User = { id: 'farmer-1', email: 'farmer@example.test', displayName: 'Farmer A', phoneNumber: null, role: 'Farmer', organizationId: null, organizationName: null, isActive: true, permissions: ['farmer.self.read', 'farmer.submissions.write'] };
beforeEach(() => { vi.clearAllMocks(); sessionStorage.clear(); });
it('shows assigned companies without exposing procurement costs or stock controls', async () => {
  vi.mocked(api).mockImplementation(async path => {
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
  vi.mocked(api).mockResolvedValue({ items: [], hasMore: false });
  render(<FarmerWorkspace user={user} onReload={() => {}} onLogout={() => {}} />);
  expect(await screen.findByText(/No active assignments available/)).toBeInTheDocument();
  expect(screen.getByRole('button', { name: 'Save draft' })).toBeDisabled();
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
