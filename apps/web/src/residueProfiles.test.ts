import { expect, it } from 'vitest';
import {
  defaultMassDefaultSteps,
  formatFactorCell,
  groupVersionSeries,
  inEffectiveWindow,
  parseFactorCellInput,
} from './residueProfiles';

it('groups version series and keeps conflicting tips separate from linked history', () => {
  const items = [
    { id: 'v1', code: 'PACK_A', versionNo: 1, supersedesId: null },
    { id: 'v2', code: 'PACK_A', versionNo: 2, supersedesId: 'v1' },
    { id: 'v3-conflict', code: 'PACK_A', versionNo: 3, supersedesId: null },
    { id: 'other', code: 'PACK_B', versionNo: 1, supersedesId: null },
  ];
  const groups = groupVersionSeries(items, x => x.code);
  expect(groups).toHaveLength(2);
  expect(groups[0].tips.map(item => item.id)).toEqual(['v3-conflict', 'v2']);
  expect(groups[0].history.map(item => item.id)).toEqual(['v1']);
});

it('parses scalar and interval factor inputs and formats cells', () => {
  expect(parseFactorCellInput('0.5')).toEqual({ lower: '0.5', upper: '0.5' });
  expect(parseFactorCellInput('[0.4, 0.6]')).toEqual({ lower: '0.4', upper: '0.6' });
  expect(parseFactorCellInput('0.25..0.75')).toEqual({ lower: '0.25', upper: '0.75' });
  expect(parseFactorCellInput('bad')).toBeNull();
  expect(formatFactorCell({ factorLower: '0.5', factorUpper: '0.5' })).toBe('0.5');
  expect(formatFactorCell({ factorLower: '0.4', factorUpper: '0.6' })).toBe('0.4..0.6');
});

it('builds unit mass-conservation steps for all mass operations', () => {
  const steps = defaultMassDefaultSteps(true);
  expect(steps.length).toBeGreaterThanOrEqual(10);
  expect(steps.every(s => s.factorLower === '1' && s.factorUpper === '1' && s.homogeneousMixing)).toBe(true);
});

it('uses inclusive effective start and exclusive effective end', () => {
  const now = Date.parse('2026-10-23T00:00:00Z');
  expect(inEffectiveWindow({ effectiveFrom: '2026-10-23T00:00:00Z', effectiveTo: null }, now)).toBe(true);
  expect(inEffectiveWindow({ effectiveFrom: '2026-01-01T00:00:00Z', effectiveTo: '2026-10-23T00:00:00Z' }, now)).toBe(false);
  expect(inEffectiveWindow({ effectiveFrom: '2099-01-01T00:00:00Z', effectiveTo: null }, now)).toBe(false);
});
