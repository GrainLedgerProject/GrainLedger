import { render, screen } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
import userEvent from '@testing-library/user-event';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message, ApiError: class extends Error {} }));
import { api, type User } from './api';
import { FarmerStaff } from './FarmerStaff';
const user: User = { id: 'staff', email: 'staff@example.test', displayName: 'Buyer', phoneNumber: null, role: 'PurchasingStaff', organizationId: 'company-1', organizationName: 'Company', isActive: true, permissions: ['farmer-access.manage', 'farmer-submissions.review'] };
beforeEach(() => { vi.clearAllMocks(); sessionStorage.clear(); });
it('sends an invitation for the farmer whose record is open', async () => {
  vi.mocked(api).mockImplementation(async path => path === '/api/farmer-access/invitations' ? { emailSent: true } as never : { items: [] } as never);
  render(<FarmerStaff user={user} farmerId="farmer-1" farmerName="Farmer A" farmerEmail="farmer@example.test" />);
  const browser = userEvent.setup();
  await browser.click(screen.getByRole('button', { name: 'Send invitation email' }));
  expect(await screen.findByRole('status')).toHaveTextContent('Invitation link sent to farmer@example.test');
  const request = vi.mocked(api).mock.calls.find(([path]) => path === '/api/farmer-access/invitations')?.[1];
  expect(JSON.parse(String(request?.body)).payload).toMatchObject({ farmerId: 'farmer-1' });
  expect(screen.queryByLabelText('Registered farmer')).not.toBeInTheDocument();
});
it('shows recorded Farmer declarations without a staff review step', async () => {
  const submission = { id: 's1', companyId: 'company-1', assignmentId: 'a', status: 'RECORDED', version: 1, revisionNo: 1, payload: '{"appliedOn":"2026-12-01","items":[{"productName":"Product A"}]}', officialDeclarationId: 'spray-1' };
  vi.mocked(api).mockImplementation(async path => {
    if (String(path).startsWith('/api/farmer-spray-reviews?')) return { items: [submission], hasMore: false } as never;
    return { items: [] } as never;
  });
  render(<FarmerStaff user={user} farmerId="farmer-1" farmerName="Farmer A" farmerEmail="farmer@example.test" />);
  expect(await screen.findByText(/2026-12-01 · Product A · Recorded/)).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Review declaration' })).not.toBeInTheDocument();
});
