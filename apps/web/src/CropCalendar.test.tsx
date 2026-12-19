import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (error: Error) => error.message }));
import { api } from './api';
import { CropCalendar } from './CropCalendar';

beforeEach(() => vi.clearAllMocks());

it('shows Farmer harvest separately from the PRC and sends a revised Farmer date', async () => {
  vi.mocked(api).mockImplementation(async (_path, init) => init?.method === 'POST' ? {} as never : {
    plotSeasonId: 'ps-1', plotCode: 'PLT-01', seasonName: 'Winter', farmerCode: 'FRM-0013',
    status: 'PURCHASED', canRecordFarmerDates: true, canPlanProcurement: false,
    milestones: [{ kind: 'HARVEST_REPORTED', date: '2026-12-17', revision: 1, evidenceRef: null }],
    events: [
      { kind: 'HARVEST_REPORTED', date: '2026-12-17', label: 'Harvest reported by Farmer', source: 'Farmer declaration' },
      { kind: 'HARVEST_ON_PRC', date: '2026-12-18', label: 'Harvest date recorded on PRC', source: 'Purchasing receipt', reference: 'PRC-001' },
      { kind: 'PROCUREMENT', date: '2026-12-19', label: 'Paddy procurement', source: 'Committed PRC', reference: 'PRC-001' }
    ], warnings: ['Farmer harvest date differs from PRC-001 line 1; Purchasing must resolve the discrepancy.']
  } as never);
  render(<CropCalendar plotSeasonId="ps-1" />);
  expect(await screen.findAllByText('Harvest reported by Farmer')).not.toHaveLength(0);
  expect(screen.getAllByText('Harvest date recorded on PRC').length).toBeGreaterThan(0);
  expect(screen.getAllByText('Paddy procurement').length).toBeGreaterThan(0);
  expect(screen.getByRole('alert')).toHaveTextContent('differs from PRC-001');
  const user = userEvent.setup();
  await user.selectOptions(screen.getByLabelText('Mốc'), 'HARVEST_REPORTED');
  fireEvent.change(screen.getByLabelText('Ngày'), { target: { value: '2026-12-18' } });
  await user.click(screen.getByRole('button', { name: 'Lưu mốc' }));
  await waitFor(() => expect(vi.mocked(api).mock.calls.some(([path, init]) =>
    path === '/api/crop-calendar/plot-seasons/ps-1/milestones' && init?.method === 'POST' &&
    JSON.parse(String(init.body)).expectedRevision === 1)).toBe(true));
});
