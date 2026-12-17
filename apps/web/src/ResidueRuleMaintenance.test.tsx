import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
import { clearLocalSession } from './api';
import { ResidueRuleMaintenance } from './ResidueRuleMaintenance';

const fetchMock = vi.fn<typeof fetch>();
const substanceId = '11111111-1111-4111-8111-111111111111';
const commodityId = '22222222-2222-4222-8222-222222222222';
const methodId = '33333333-3333-4333-8333-333333333333';
const massId = '44444444-4444-4444-8444-444444444444';
const methodPolicyId = '55555555-5555-4555-8555-555555555555';
const factorId = '66666666-6666-4666-8666-666666666666';

const response = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

let posted: Array<{ path: string; body: Record<string, unknown> }>;

beforeEach(() => {
  clearLocalSession();
  vi.stubGlobal('fetch', fetchMock);
  fetchMock.mockReset();
  posted = [];
  const methods = [{ id: methodId, code: 'LC-MS/MS', displayName: 'LC-MS/MS', isActive: true }];
  const massDefaults = [{ id: massId, commodityId, versionNo: 1, supersedesId: null, steps: [{ id: 's1', process: 'BLENDING', inputStage: 'HEAD_RICE', outputStage: 'BLENDED_RICE', outputFraction: 'BLENDED_RICE', conditions: 'UNCONDITIONAL', factorLower: '1', factorUpper: '1', factorSemantics: 'STEP_CONCENTRATION', anchorStage: null, homogeneousMixing: true }], effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: null }];
  const methodPolicies = [{ id: methodPolicyId, methodId, methodCode: 'LC-MS/MS', versionNo: 1, supersedesId: null, numericInterpretationKind: 'NUMERIC_ABSOLUTE_UNCERTAINTY', relativeUncertaintyPercent: null, relativeUncertaintyAtZero: false, belowLimit: true, ndThresholdKind: 'LOD', effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: null }];
  const factors = [{ id: factorId, companyId: null, commodityId, substanceId, versionNo: 1, supersedesId: null, residueDefinition: 'parent', unit: 'mg/kg', decimalPlaces: 4, steps: [{ id: 's2', process: 'DRYING', inputStage: 'RAW_PADDY', outputStage: 'DRIED_PADDY', outputFraction: 'DRIED_PADDY', conditions: 'UNCONDITIONAL', factorLower: '0.8', factorUpper: '0.8', factorSemantics: 'STEP_CONCENTRATION', anchorStage: null, homogeneousMixing: false }], massOverrides: [], asReceivedConfirmed: true, effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: null }];

  fetchMock.mockImplementation(async (url, init) => {
    const path = String(url).split('?')[0];
    if (path === '/api/auth/csrf') return response({ token: 'csrf' });
    if (init?.method === 'POST' || init?.method === 'PATCH') {
      const parsed = JSON.parse(String(init.body));
      posted.push({ path, body: parsed });
      return response(parsed, init.method === 'POST' ? 201 : 200);
    }
    if (path === '/api/analytical-methods') return response({ items: methods });
    if (path === '/api/residue-method-policies') return response({ items: methodPolicies });
    if (path === '/api/residue-mass-defaults') return response({ items: massDefaults });
    if (path === '/api/residue-substance-factors') return response({ items: factors });
    if (path === '/api/residue-packs') return response({ items: [] });
    if (path === '/api/active-substances') return response({ items: [{ id: substanceId, code: 'SUB', name: 'Substance' }], hasMore: false });
    if (path === '/api/commodities') return response({ items: [{ id: commodityId, code: 'RICE', name: 'Rice' }], hasMore: false });
    return response({ items: [], hasMore: false });
  });
});

it('renders the 4 composable policy pack tabs and publishes mass defaults', async () => {
  const user = userEvent.setup();
  render(<ResidueRuleMaintenance active allowed />);
  await waitFor(() => expect(screen.getByRole('tab', { name: 'Mass-Conservation Defaults' })).toBeInTheDocument());
  expect(screen.getByRole('tab', { name: /Analytical Methods/ })).toBeInTheDocument();
  expect(screen.getByRole('tab', { name: 'Processing Factors Matrix' })).toBeInTheDocument();
  expect(screen.getByRole('tab', { name: 'Commodity Policy Packs' })).toBeInTheDocument();

  await user.selectOptions(screen.getByLabelText('Mass default commodity'), commodityId);
  fireEvent.change(screen.getByLabelText('Mass default effective from'), { target: { value: '2026-10-01T00:00' } });
  await user.click(screen.getByRole('button', { name: 'Publish mass defaults' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-mass-defaults')).toBe(true));
  const payload = posted.find(x => x.path === '/api/residue-mass-defaults')!.body;
  expect(payload).toMatchObject({ commodityId, versionNo: 2, supersedesId: massId });
});

it('manages analytical methods and publishes method policies on tab 2', async () => {
  const user = userEvent.setup();
  render(<ResidueRuleMaintenance active allowed />);
  await waitFor(() => expect(screen.getByRole('tab', { name: /Analytical Methods/ })).toBeInTheDocument());
  await user.click(screen.getByRole('tab', { name: /Analytical Methods/ }));
  await user.type(screen.getByLabelText('Method code'), 'ELISA-2');
  await user.type(screen.getByLabelText('Display name'), 'ELISA Rapid');
  await user.click(screen.getByRole('button', { name: 'Add analytical method' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/analytical-methods')).toBe(true));

  await user.click(screen.getByRole('button', { name: 'Deactivate LC-MS/MS' }));
  await waitFor(() => expect(posted.some(x => x.path === `/api/analytical-methods/${methodId}/status`)).toBe(true));
});

it('edits 5-factor substance matrix cells and publishes a commodity policy pack', async () => {
  const user = userEvent.setup();
  render(<ResidueRuleMaintenance active allowed />);
  await waitFor(() => expect(screen.getByRole('tab', { name: 'Processing Factors Matrix' })).toBeInTheDocument());
  await user.click(screen.getByRole('tab', { name: 'Processing Factors Matrix' }));
  await user.selectOptions(screen.getByLabelText('Matrix commodity'), commodityId);
  await user.selectOptions(screen.getByLabelText('Matrix substance'), substanceId);
  fireEvent.change(screen.getByLabelText('Factor effective from'), { target: { value: '2026-10-01T00:00' } });
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg/));
  await user.click(screen.getByRole('button', { name: 'Publish substance factors' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-substance-factors')).toBe(true));

  await user.click(screen.getByRole('tab', { name: 'Commodity Policy Packs' }));
  await user.type(screen.getByLabelText('Pack code'), 'PADDY_STD');
  await user.selectOptions(screen.getByLabelText('Pack commodity'), commodityId);
  await user.selectOptions(screen.getByLabelText('Mass-conservation default'), massId);
  await user.click(screen.getByRole('checkbox', { name: /LC-MS\/MS v1/ }));
  await user.click(screen.getByRole('checkbox', { name: /SUB · Substance/ }));
  fireEvent.change(screen.getByLabelText('Pack effective from'), { target: { value: '2026-10-01T00:00' } });
  await user.type(screen.getByLabelText('Pack evidence reference'), 'EFSA-2026');
  await user.type(screen.getByLabelText('Pack applicability statement'), 'Standard paddy pack');
  await user.type(screen.getByLabelText('Pack reviewer'), 'Dr. Reviewer');
  await user.type(screen.getByLabelText('Pack review authority'), 'QA Board');
  fireEvent.change(screen.getByLabelText('Pack reviewed at'), { target: { value: '2026-09-30T00:00' } });
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg/));
  await user.click(screen.getByLabelText(/I reviewed the complete commodity policy pack/));
  await user.click(screen.getByRole('button', { name: 'Publish commodity policy pack' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-packs')).toBe(true));
});
