import { render, screen } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
import userEvent from '@testing-library/user-event';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message, ApiError: class extends Error {} }));
import { api, type User } from './api';
import { FarmerStaff } from './FarmerStaff';
const user: User = { id: 'staff', email: 'staff@example.test', displayName: 'Buyer', phoneNumber: null, role: 'PurchasingStaff', organizationId: 'company-1', organizationName: 'Company', isActive: true, permissions: ['farmer-access.manage', 'farmer-submissions.review'] };
beforeEach(() => { vi.clearAllMocks(); sessionStorage.clear(); });
it('sends an invitation for the farmer whose record is open', async () => {
  vi.mocked(api).mockImplementation(async path => path === '/api/farmer-access/invitations' ? { token: 'one-time-token' } as never : { items: [] } as never);
  render(<FarmerStaff user={user} farmerId="farmer-1" farmerName="Farmer A" farmerEmail="farmer@example.test" />);
  const browser = userEvent.setup();
  await browser.click(screen.getByRole('button', { name: 'Create invitation' }));
  expect((await screen.findByLabelText('Farmer invitation link') as HTMLInputElement).value).toContain('#farmer-invite=');
  const request = vi.mocked(api).mock.calls.find(([path]) => path === '/api/farmer-access/invitations')?.[1];
  expect(JSON.parse(String(request?.body)).payload).toMatchObject({ farmerId: 'farmer-1' });
  expect(screen.queryByLabelText('Registered farmer')).not.toBeInTheDocument();
});
it('requires choosing an existing declaration and a reason before linking a possible duplicate', async () => {
  const submission = { id: 's1', companyId: 'company-1', assignmentId: 'a', status: 'SUBMITTED', version: 3, revisionNo: 1, payload: '{"appliedOn":"2026-12-01","items":[{"productName":"Product A"}]}', officialDeclarationId: null };
  vi.mocked(api).mockImplementation(async path => {
    if (path === '/api/farmer-spray-reviews/s1') return { submission, candidates: [{ id: 'existing', appliedOn: '2026-12-01', evidenceRef: 'Notebook' }], reviews: [], corrections: [] } as never;
    if (String(path).startsWith('/api/farmer-spray-reviews?')) return { items: [submission], hasMore: false } as never;
    return { items: [] } as never;
  });
  render(<FarmerStaff user={user} farmerId="farmer-1" farmerName="Farmer A" farmerEmail="farmer@example.test" />);
  const browser = userEvent.setup();
  await browser.click(await screen.findByRole('button', { name: 'Review declaration' }));
  expect(await screen.findByText(/Other declarations exist/)).toBeInTheDocument();
  expect(screen.getByLabelText('Decision')).toHaveValue('LINK_EXISTING');
  expect(screen.getByRole('button', { name: 'Record decision' })).toBeDisabled();
  await browser.selectOptions(screen.getByLabelText('Existing declaration'), 'existing');
  await browser.type(screen.getByLabelText('Review reason'), 'The same notebook entry');
  expect(screen.getByRole('button', { name: 'Record decision' })).toBeEnabled();
});
