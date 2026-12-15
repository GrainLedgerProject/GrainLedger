import { render, screen } from '@testing-library/react';
import { beforeEach, expect, it, vi } from 'vitest';
vi.mock('./api', () => ({ api: vi.fn(), errorMessage: (e: Error) => e.message, ApiError: class extends Error {} }));
import { api } from './api';
import { ProcurementCosts } from './ProcurementCosts';
beforeEach(() => { vi.clearAllMocks(); sessionStorage.clear(); });
it('shows server totals and incomplete prices instead of computing a zero-priced receipt', async () => {
  vi.mocked(api).mockResolvedValue({ items: [], purchaseTotal: '7000000', additionalTotal: '500000', recordedTotal: '7500000', purchaseLineCount: 1, totalLineCount: 2, completeness: 'PARTIAL', hasMore: false });
  render(<ProcurementCosts procurementId="p" lines={[]} userId="u" companyId="c" canWrite={false} />);
  expect(await screen.findByText('7500000 VND')).toBeInTheDocument();
  expect(screen.getByText(/1\/2 lines · PARTIAL/)).toBeInTheDocument();
  expect(screen.queryByRole('button', { name: 'Save cost' })).not.toBeInTheDocument();
});
