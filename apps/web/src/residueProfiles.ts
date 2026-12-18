export type ResidueProcessStep = {
  id: string;
  process: string;
  inputStage: string;
  outputStage: string;
  outputFraction: string;
  conditions: string;
  factorLower: string;
  factorUpper: string;
  factorSemantics: string;
  anchorStage: string | null;
  homogeneousMixing: boolean;
};

export type AnalyticalMethod = {
  id: string;
  code: string;
  displayName: string;
  isActive: boolean;
  createdBy?: string | null;
  createdAt?: string;
};

export type MethodPolicyVersion = {
  id: string;
  methodId: string;
  methodCode: string;
  versionNo: number;
  supersedesId: string | null;
  numericInterpretationKind: string | null;
  relativeUncertaintyPercent: string | null;
  relativeUncertaintyAtZero: boolean;
  belowLimit: boolean;
  ndThresholdKind: string | null;
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null;
  note?: string | null;
  publishedBy?: string;
  publishedAt?: string;
};

export type MassDefaultVersion = {
  id: string;
  commodityId: string;
  versionNo: number;
  supersedesId: string | null;
  steps: ResidueProcessStep[];
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null;
  note?: string | null;
  publishedBy?: string;
  publishedAt?: string;
};

export type SubstanceFactorVersion = {
  id: string;
  companyId: string | null;
  commodityId: string;
  substanceId: string;
  versionNo: number;
  supersedesId: string | null;
  residueDefinition: string;
  unit: 'mg/kg';
  decimalPlaces: number;
  steps: ResidueProcessStep[];
  massOverrides: ResidueProcessStep[];
  asReceivedConfirmed: boolean;
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef?: string | null;
  note?: string | null;
  applicabilityStatement?: string | null;
  reviewedBy?: string | null;
  reviewAuthority?: string | null;
  reviewedAt?: string | null;
  publishedBy?: string;
  publishedAt?: string;
};

export type PolicyPackVersion = {
  id: string;
  code: string;
  commodityId: string;
  versionNo: number;
  supersedesId: string | null;
  massDefaultVersionId: string;
  methodPolicyVersionIds: string[];
  factorVersionIds: string[];
  asReceivedConfirmed: boolean;
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string;
  publishedAt?: string;
};

export type PolicyPackDetail = PolicyPackVersion & {
  massDefault: MassDefaultVersion | null;
  methodPolicies: MethodPolicyVersion[];
  factors: SubstanceFactorVersion[];
};

export type PackAdoptionVersion = {
  id: string;
  companyId: string;
  packCode: string;
  packVersionId: string;
  versionNo: number;
  supersedesId: string | null;
  overrideFactorVersionIds: string[];
  effectiveFrom: string;
  effectiveTo: string | null;
  evidenceRef: string;
  applicabilityStatement: string;
  reviewedBy: string;
  reviewAuthority: string;
  reviewedAt: string;
  publishedBy?: string;
  publishedAt?: string;
};

export type PackAdoptionDetail = PackAdoptionVersion & {
  pack: PolicyPackDetail | null;
  overrides: SubstanceFactorVersion[];
};

export type ChemicalMatrixPath = {
  key: string;
  label: string;
  process: 'DRYING' | 'MILLING';
  inputStage: string;
  outputStage: string;
  outputFraction: string;
};

export const CHEMICAL_MATRIX_PATHS: ChemicalMatrixPath[] = [
  { key: 'DRYING:RAW_PADDY:DRIED_PADDY:DRIED_PADDY', label: 'Drying (Dried Paddy)', process: 'DRYING', inputStage: 'RAW_PADDY', outputStage: 'DRIED_PADDY', outputFraction: 'DRIED_PADDY' },
  { key: 'MILLING:DRIED_PADDY:HEAD_RICE:HEAD_RICE', label: 'Milling: Head Rice', process: 'MILLING', inputStage: 'DRIED_PADDY', outputStage: 'HEAD_RICE', outputFraction: 'HEAD_RICE' },
  { key: 'MILLING:DRIED_PADDY:BROKEN_RICE:BROKEN_RICE', label: 'Milling: Broken Rice', process: 'MILLING', inputStage: 'DRIED_PADDY', outputStage: 'BROKEN_RICE', outputFraction: 'BROKEN_RICE' },
  { key: 'MILLING:DRIED_PADDY:BRAN:BRAN', label: 'Milling: Bran', process: 'MILLING', inputStage: 'DRIED_PADDY', outputStage: 'BRAN', outputFraction: 'BRAN' },
  { key: 'MILLING:DRIED_PADDY:HUSK:HUSK', label: 'Milling: Husk', process: 'MILLING', inputStage: 'DRIED_PADDY', outputStage: 'HUSK', outputFraction: 'HUSK' },
];

export const MASS_CONSERVATION_MATERIALS = [
  ...['RAW_PADDY', 'DRIED_PADDY', 'HEAD_RICE', 'BROKEN_RICE', 'BRAN', 'HUSK', 'BLENDED_RICE'].map(stage => ({ stage, product: stage })),
  ...['HEAD_RICE', 'BROKEN_RICE', 'BLENDED_RICE'].map(product => ({ stage: 'BAGGED_RICE', product })),
];

export function massProcessPaths(operation: string): Array<Pick<ResidueProcessStep, 'inputStage' | 'outputStage' | 'outputFraction'>> {
  switch (operation) {
    case 'BLENDING':
      return ['HEAD_RICE', 'BROKEN_RICE', 'BLENDED_RICE'].map(stage => ({ inputStage: stage, outputStage: 'BLENDED_RICE', outputFraction: 'BLENDED_RICE' }));
    case 'BAGGING':
      return ['HEAD_RICE', 'BROKEN_RICE', 'BLENDED_RICE'].map(stage => ({ inputStage: stage, outputStage: 'BAGGED_RICE', outputFraction: stage }));
    case 'MERGE':
    case 'CUSTODY_INGRESS':
    case 'CUSTODY_WITHDRAW':
      return MASS_CONSERVATION_MATERIALS.map(m => ({ inputStage: m.stage, outputStage: m.stage, outputFraction: m.product }));
    default:
      return [];
  }
}

export function defaultMassDefaultSteps(homogeneousMixing = true): ResidueProcessStep[] {
  const operations = ['BLENDING', 'BAGGING', 'MERGE', 'CUSTODY_INGRESS', 'CUSTODY_WITHDRAW'] as const;
  return operations.flatMap(process =>
    massProcessPaths(process).map(path => ({
      id: crypto.randomUUID(),
      process,
      ...path,
      conditions: 'UNCONDITIONAL',
      factorLower: '1',
      factorUpper: '1',
      factorSemantics: 'STEP_CONCENTRATION',
      anchorStage: null,
      homogeneousMixing,
    })),
  );
}

export const inEffectiveWindow = (item: { effectiveFrom: string; effectiveTo: string | null }, now = Date.now()) =>
  Date.parse(item.effectiveFrom) <= now && (!item.effectiveTo || now < Date.parse(item.effectiveTo));

export const effectiveWindowLabel = (item: { effectiveFrom: string; effectiveTo: string | null }, now = Date.now()) =>
  inEffectiveWindow(item, now) ? 'Within effective window now' : Date.parse(item.effectiveFrom) > now ? 'Scheduled' : 'Outside effective window';

export function groupVersionSeries<T extends { id: string; versionNo: number; supersedesId: string | null }>(
  items: T[],
  seriesKey: (item: T) => string,
) {
  const groups = new Map<string, T[]>();
  for (const item of items) {
    const key = seriesKey(item);
    const list = groups.get(key);
    if (list) list.push(item);
    else groups.set(key, [item]);
  }
  return Array.from(groups, ([key, versions]) => {
    const predecessors = new Set(versions.map(v => v.supersedesId).filter((x): x is string => !!x));
    const ordered = [...versions].sort((a, b) => b.versionNo - a.versionNo);
    return {
      key,
      versions: ordered,
      tips: ordered.filter(v => !predecessors.has(v.id)),
      history: ordered.filter(v => predecessors.has(v.id)),
    };
  });
}

const DECIMAL_RE = /^[0-9]{1,24}(\.[0-9]{1,18})?$/;

export function parseFactorCellInput(raw: string): { lower: string; upper: string } | null {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  if (DECIMAL_RE.test(trimmed)) return { lower: trimmed, upper: trimmed };
  const bracketed = trimmed.replace(/^\[/, '').replace(/\]$/, '');
  const parts = bracketed.split(/\s*(?:,|to|\.\.|-)\s*/i).filter(Boolean);
  if (parts.length === 2 && DECIMAL_RE.test(parts[0]) && DECIMAL_RE.test(parts[1])) {
    return { lower: parts[0], upper: parts[1] };
  }
  return null;
}

export function formatFactorCell(step: Pick<ResidueProcessStep, 'factorLower' | 'factorUpper'> | undefined): string {
  if (!step) return '';
  return step.factorLower === step.factorUpper ? step.factorLower : `${step.factorLower}..${step.factorUpper}`;
}

export function stepPathKey(step: Pick<ResidueProcessStep, 'process' | 'inputStage' | 'outputStage' | 'outputFraction'>): string {
  return `${step.process}:${step.inputStage}:${step.outputStage}:${step.outputFraction}`;
}
