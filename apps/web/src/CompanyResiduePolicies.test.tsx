import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { beforeEach, expect, it, vi } from 'vitest';
import { clearLocalSession } from './api';
import { CompanyResiduePolicies } from './CompanyResiduePolicies';

const fetchMock = vi.fn<typeof fetch>();
const companyId = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';
const commodityId = '22222222-2222-4222-8222-222222222222';
const substanceId = '11111111-1111-4111-8111-111111111111';
const packIdV1 = '33333333-3333-4333-8333-333333333333';
const packIdV2 = '44444444-4444-4444-8444-444444444444';
const factorId = '55555555-5555-4555-8555-555555555555';

const sysFactor = {
  id: factorId,
  companyId: null,
  commodityId,
  substanceId,
  versionNo: 1,
  supersedesId: null,
  residueDefinition: 'parent compound',
  unit: 'mg/kg',
  decimalPlaces: 3,
  steps: [{ id: 's1', process: 'DRYING', inputStage: 'RAW_PADDY', outputStage: 'DRIED_PADDY', outputFraction: 'DRIED_PADDY', conditions: 'UNCONDITIONAL', factorLower: '0.8', factorUpper: '0.8', factorSemantics: 'STEP_CONCENTRATION', anchorStage: null, homogeneousMixing: false }],
  massOverrides: [],
  asReceivedConfirmed: true,
  effectiveFrom: '2026-01-01T00:00:00Z',
  effectiveTo: null,
};

const packV1 = {
  id: packIdV1,
  code: 'PADDY_STD',
  commodityId,
  versionNo: 1,
  supersedesId: null,
  massDefaultVersionId: 'mass-1',
  methodPolicyVersionIds: ['mp-1'],
  factorVersionIds: [factorId],
  asReceivedConfirmed: true,
  effectiveFrom: '2026-01-01T00:00:00Z',
  effectiveTo: null,
  evidenceRef: 'EFSA-2026',
  applicabilityStatement: 'Paddy standard',
  reviewedBy: 'Dr A',
  reviewAuthority: 'QA',
  reviewedAt: '2026-01-01T00:00:00Z',
  massDefault: null,
  methodPolicies: [{ id: 'mp-1', methodId: 'm-1', methodCode: 'LC-MS/MS', versionNo: 1, supersedesId: null, numericInterpretationKind: 'NUMERIC_ABSOLUTE_UNCERTAINTY', relativeUncertaintyPercent: null, relativeUncertaintyAtZero: false, belowLimit: true, ndThresholdKind: 'LOD', effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: null }],
  factors: [sysFactor],
};

let packs: Array<Record<string, unknown>>;
let adoptions: Array<Record<string, unknown>>;
let factors: Array<Record<string, unknown>>;
let failAdoption: 'reject' | 'uncertain' | null;
let failFactor: boolean;
let posted: Array<{ path: string; body: Record<string, unknown> }>;

const response = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

beforeEach(() => {
  clearLocalSession();
  vi.stubGlobal('fetch', fetchMock);
  fetchMock.mockReset();
  packs = [packV1];
  adoptions = [];
  factors = [];
  failAdoption = null;
  failFactor = false;
  posted = [];
  fetchMock.mockImplementation(async (url, init) => {
    const path = String(url).split('?')[0];
    if (path === '/api/auth/csrf') return response({ token: 'csrf' });
    if (init?.method === 'POST') {
      const payload = JSON.parse(String(init.body));
      posted.push({ path, body: payload });
      if (path === '/api/residue-substance-factors') {
        factors = [...factors, payload];
        if (failFactor) { failFactor = false; throw new TypeError('Network error'); }
      }
      if (path === '/api/residue-pack-adoptions') {
        const pack = packs.find(p => p.id === payload.packVersionId);
        adoptions = [...adoptions, { ...payload, pack, overrides: [] }];
        if (failAdoption === 'reject') { failAdoption = null; adoptions = adoptions.slice(0, -1); return response({ detail: 'Adoption failed' }, 400); }
        if (failAdoption === 'uncertain') { failAdoption = null; throw new TypeError('Network error'); }
      }
      return response(payload, 201);
    }
    if (path === '/api/residue-packs') return response({ items: packs });
    if (path === '/api/residue-substance-factors') return response({ items: factors });
    if (path === '/api/residue-pack-adoptions') return response({ items: adoptions });
    if (path === '/api/active-substances') return response({ items: [{ id: substanceId, code: 'SUB', name: 'Human substance' }], hasMore: false });
    if (path === '/api/commodities') return response({ items: [{ id: commodityId, code: 'RICE', name: 'Paddy Rice' }], hasMore: false });
    return response({ items: [], hasMore: false });
  });
});

async function fillAdoptionReview() {
  const user = userEvent.setup();
  fireEvent.change(screen.getByLabelText('Effective from'), { target: { value: '2026-10-01T00:00' } });
  await user.type(screen.getByLabelText('Adoption reviewer'), 'Company Manager');
  await user.type(screen.getByLabelText('Review authority'), 'Company QA');
  fireEvent.change(screen.getByLabelText('Reviewed at'), { target: { value: '2026-09-30T00:00' } });
  await user.click(screen.getByRole('checkbox', { name: /I reviewed the commodity policy pack/ }));
}

it('adopts a commodity policy pack in 1 click', async () => {
  const user = userEvent.setup();
  render(<CompanyResiduePolicies active allowed companyId={companyId} />);
  const adoptBtn = await screen.findByRole('button', { name: 'Adopt PADDY_STD v1' });
  expect(adoptBtn).toBeDisabled();
  await fillAdoptionReview();
  expect(adoptBtn).toBeEnabled();
  await user.click(adoptBtn);
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-pack-adoptions')).toBe(true));
  expect(posted[0].body).toMatchObject({ companyId, packCode: 'PADDY_STD', packVersionId: packIdV1, versionNo: 1, overrideFactorVersionIds: [] });
});

it('upgrades an adopted pack and publishes inline single-cell company override', async () => {
  packs = [packV1, { ...packV1, id: packIdV2, versionNo: 2, supersedesId: packIdV1 }];
  adoptions = [{ id: 'ad-1', companyId, packCode: 'PADDY_STD', packVersionId: packIdV1, versionNo: 1, supersedesId: null, overrideFactorVersionIds: [], effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: null, evidenceRef: 'EFSA', applicabilityStatement: 'Paddy', reviewedBy: 'Mgr', reviewAuthority: 'QA', reviewedAt: '2026-01-01T00:00:00Z', pack: packV1, overrides: [] }];
  const user = userEvent.setup();
  render(<CompanyResiduePolicies active allowed companyId={companyId} />);
  const upgradeBtn = await screen.findByRole('button', { name: 'Upgrade PADDY_STD to v2' });
  await fillAdoptionReview();
  await user.click(upgradeBtn);
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-pack-adoptions')).toBe(true));
  expect(posted[0].body).toMatchObject({ packVersionId: packIdV2, versionNo: 2, supersedesId: 'ad-1' });

  const overrideBtns = screen.getAllByRole('button', { name: /^Override Human substance|^Override SUB/ });
  await user.click(overrideBtns[0]);
  await user.clear(screen.getByLabelText(/Override concentration factor/));
  await user.type(screen.getByLabelText(/Override concentration factor/), '0.65');
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg as received/));
  await fillAdoptionReview();
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-substance-factors')).toBe(true));
  expect(posted.find(x => x.path === '/api/residue-substance-factors')!.body).toMatchObject({ companyId, commodityId, substanceId });
});

it('uses company-wide factor history while preserving the adopted override', async () => {
  const otherFactor = { ...sysFactor, id: 'other-factor', companyId, versionNo: 3, supersedesId: 'earlier-factor' };
  const existingOverride = { ...sysFactor, id: 'existing-factor', companyId, versionNo: 1, note: 'Keep note', massOverrides: [{ ...sysFactor.steps[0], id: 'mass-step' }] };
  factors = [existingOverride, otherFactor];
  adoptions = [{ id: 'ad-1', companyId, packCode: 'PADDY_STD', packVersionId: packIdV1, versionNo: 1, supersedesId: null, overrideFactorVersionIds: ['existing-factor', 'another-substance-factor'], pack: packV1, overrides: [existingOverride] }];
  const user = userEvent.setup();
  render(<CompanyResiduePolicies active allowed companyId={companyId} />);
  await user.click((await screen.findAllByRole('button', { name: /^Override SUB/ }))[0]);
  await user.clear(screen.getByLabelText(/Override concentration factor/));
  await user.type(screen.getByLabelText(/Override concentration factor/), '0.65');
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg as received/));
  await fillAdoptionReview();
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await waitFor(() => expect(posted.some(x => x.path === '/api/residue-pack-adoptions')).toBe(true));
  expect(posted.find(x => x.path === '/api/residue-substance-factors')?.body).toMatchObject({
    versionNo: 4, supersedesId: 'other-factor', note: 'Keep note', massOverrides: existingOverride.massOverrides,
  });
  expect(posted.find(x => x.path === '/api/residue-pack-adoptions')?.body.overrideFactorVersionIds).toEqual([
    'another-substance-factor', posted.find(x => x.path === '/api/residue-substance-factors')?.body.id,
  ]);
});

it.each(['reject', 'uncertain'] as const)('retries %s adoption without publishing another factor', async outcome => {
  adoptions = [{ id: 'ad-1', companyId, packCode: 'PADDY_STD', packVersionId: packIdV1, versionNo: 1, supersedesId: null, overrideFactorVersionIds: [], pack: packV1, overrides: [] }];
  failAdoption = outcome;
  const user = userEvent.setup();
  render(<CompanyResiduePolicies active allowed companyId={companyId} />);
  await user.click((await screen.findAllByRole('button', { name: /^Override SUB/ }))[0]);
  await user.clear(screen.getByLabelText(/Override concentration factor/));
  await user.type(screen.getByLabelText(/Override concentration factor/), '0.65');
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg as received/));
  await fillAdoptionReview();
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await screen.findByRole('alert');
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await screen.findByText('Company factor override published and pinned to pack adoption.');
  expect(posted.filter(x => x.path === '/api/residue-substance-factors')).toHaveLength(1);
  expect(adoptions.at(-1)?.overrideFactorVersionIds).toEqual([posted.find(x => x.path === '/api/residue-substance-factors')?.body.id]);
});

it('recovers when factor publication succeeds but its response is lost', async () => {
  adoptions = [{ id: 'ad-1', companyId, packCode: 'PADDY_STD', packVersionId: packIdV1, versionNo: 1, supersedesId: null, overrideFactorVersionIds: [], pack: packV1, overrides: [] }];
  failFactor = true;
  const user = userEvent.setup();
  render(<CompanyResiduePolicies active allowed companyId={companyId} />);
  await user.click((await screen.findAllByRole('button', { name: /^Override SUB/ }))[0]);
  await user.clear(screen.getByLabelText(/Override concentration factor/));
  await user.type(screen.getByLabelText(/Override concentration factor/), '0.65');
  await user.click(screen.getByLabelText(/I confirm concentrations are mg\/kg as received/));
  await fillAdoptionReview();
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await screen.findByRole('alert');
  await user.click(screen.getByRole('button', { name: 'Save company factor override' }));
  await screen.findByText('Company factor override published and pinned to pack adoption.');
  expect(posted.filter(x => x.path === '/api/residue-substance-factors')).toHaveLength(1);
  expect(adoptions.at(-1)?.overrideFactorVersionIds).toEqual([posted.find(x => x.path === '/api/residue-substance-factors')?.body.id]);
});
