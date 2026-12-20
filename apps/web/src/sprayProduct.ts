export type IngredientDraft = { substanceId: string; labelConcentration: string; labelConcentrationUnit: string };
export type ProductDraft = IngredientDraft & {
  productName: string;
  appliedAmount: string;
  appliedUnit: string;
  additionalIngredients: IngredientDraft[];
};

export type CatalogPesticideProduct = { id: string; marketId: string; name: string; status: string;
  ingredients: { substanceId: string; substanceName: string; concentration: number; concentrationUnit: string }[];
  uses: { targetPest: string; maxAmountPerHa: number; productUnit: string; phiDays: number | null; phiSimulated: boolean }[] };

export function productFromCatalog(product: CatalogPesticideProduct): ProductDraft {
  const [first, ...rest] = product.ingredients;
  return { productName: product.name, appliedAmount: '', appliedUnit: product.uses[0]?.productUnit ?? 'L',
    substanceId: first?.substanceId ?? '', labelConcentration: first ? String(first.concentration) : '',
    labelConcentrationUnit: first?.concentrationUnit ?? 'G/L',
    additionalIngredients: rest.map(i => ({ substanceId: i.substanceId,
      labelConcentration: String(i.concentration), labelConcentrationUnit: i.concentrationUnit })) };
}

export type SprayItemPayload = {
  productName: string | null;
  substanceId: string | null;
  appliedAmount: string | null;
  appliedUnit: string | null;
  labelConcentration: string | null;
  labelConcentrationUnit: string | null;
  ingredients?: { substanceId: string; labelConcentration: string | null; labelConcentrationUnit: string | null }[];
};

export function blankProduct(): ProductDraft {
  return { productName: '', substanceId: '', appliedAmount: '', appliedUnit: 'L',
    labelConcentration: '', labelConcentrationUnit: 'G/L', additionalIngredients: [] };
}

export function ingredientDraft(unit = 'G/L'): IngredientDraft {
  return { substanceId: '', labelConcentration: '', labelConcentrationUnit: unit };
}

export function productFromPayload(item: SprayItemPayload): ProductDraft {
  const ingredients = item.ingredients ?? [];
  const first = ingredients[0];
  return {
    productName: item.productName ?? '', substanceId: first?.substanceId ?? item.substanceId ?? '',
    appliedAmount: item.appliedAmount ?? '', appliedUnit: item.appliedUnit ?? 'L',
    labelConcentration: first?.labelConcentration ?? item.labelConcentration ?? '',
    labelConcentrationUnit: first?.labelConcentrationUnit ?? item.labelConcentrationUnit ?? 'G/L',
    additionalIngredients: ingredients.slice(1).map(i => ({ substanceId: i.substanceId,
      labelConcentration: i.labelConcentration ?? '', labelConcentrationUnit: i.labelConcentrationUnit ?? 'G/L' }))
  };
}

export function productToPayload(item: ProductDraft): SprayItemPayload {
  const common = { productName: item.productName.trim() || null,
    appliedAmount: item.appliedAmount.trim() || null,
    appliedUnit: item.appliedAmount.trim() ? item.appliedUnit : null };
  if (item.additionalIngredients.length === 0) return { ...common,
    substanceId: item.substanceId || null,
    labelConcentration: item.labelConcentration.trim() || null,
    labelConcentrationUnit: item.labelConcentration.trim() ? item.labelConcentrationUnit : null };
  const all = [item, ...item.additionalIngredients];
  return { ...common, substanceId: null, labelConcentration: null, labelConcentrationUnit: null,
    ingredients: all.map(i => ({ substanceId: i.substanceId,
      labelConcentration: i.labelConcentration.trim() || null,
      labelConcentrationUnit: i.labelConcentration.trim() ? i.labelConcentrationUnit : null })) };
}

export function invalidIngredientSelection(item: ProductDraft): boolean {
  if (item.additionalIngredients.length === 0) return false;
  const ids = [item.substanceId, ...item.additionalIngredients.map(i => i.substanceId)];
  return !item.productName.trim() || ids.some(id => !id) || new Set(ids).size !== ids.length;
}
