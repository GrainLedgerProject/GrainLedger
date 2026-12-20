import { ingredientDraft, productFromCatalog, type CatalogPesticideProduct, type ProductDraft } from './sprayProduct';

type SubstanceOption = { id: string; name: string; code?: string };
type Props = {
  item: ProductDraft;
  index: number;
  substances: SubstanceOption[];
  catalogProducts: CatalogPesticideProduct[];
  disabled: boolean;
  amountLabel: string;
  onChange: (item: ProductDraft) => void;
  onRemove?: () => void;
};

const concentrationUnits = [
  ['G/L', 'g/L'], ['G/KG', 'g/kg'], ['MG/L', 'mg/L'], ['MG/KG', 'mg/kg'], ['%', '%'],
];
function defaultConcentrationUnit(amountUnit: string) {
  return amountUnit === 'L' || amountUnit === 'ML' ? 'G/L' : 'G/KG';
}
function concentrationUnitNote(amountUnit: string, concentrationUnit: string) {
  if (concentrationUnit === '%') return 'The label percentage does not state a mass or volume basis; no active-substance amount is calculated.';
  const byVolume = amountUnit === 'L' || amountUnit === 'ML';
  const concentrationByVolume = concentrationUnit === 'G/L' || concentrationUnit === 'MG/L';
  return byVolume === concentrationByVolume ? null : 'The product amount and label concentration use different bases; product density is needed to convert them.';
}

export function SprayProductCard({ item, index, substances, catalogProducts, disabled, amountLabel, onChange, onRemove }: Props) {
  const ingredients = [{ substanceId: item.substanceId, labelConcentration: item.labelConcentration,
    labelConcentrationUnit: item.labelConcentrationUnit }, ...item.additionalIngredients];
  function changeIngredient(position: number, patch: Partial<(typeof ingredients)[number]>) {
    if (position === 0) onChange({ ...item, ...patch });
    else onChange({ ...item, additionalIngredients: item.additionalIngredients.map((row, n) => n === position - 1 ? { ...row, ...patch } : row) });
  }
  function removeIngredient(position: number) {
    onChange({ ...item, additionalIngredients: item.additionalIngredients.filter((_, n) => n !== position - 1) });
  }
  return <section className="capture-product-card" aria-label={`Product ${index + 1}`}>
    <div className="capture-product-heading"><div><span className="eyebrow">PRODUCT {index + 1}</span><h4>{item.productName || 'Product details'}</h4></div>
      {onRemove && <button type="button" className="text-button" disabled={disabled} onClick={onRemove}>Remove product</button>}</div>
    {catalogProducts.length > 0 && <label>Reference product<select value="" disabled={disabled} onChange={event => {
      const product = catalogProducts.find(row => row.id === event.target.value);
      if (product) onChange(productFromCatalog(product));
    }}><option value="">Choose product or enter manually</option>{catalogProducts.map(product =>
      <option key={product.id} value={product.id}>{product.name} · {product.ingredients.length} active substance(s)</option>)}</select></label>}
    <div className="form-columns"><label>Product name<input maxLength={300} value={item.productName} disabled={disabled}
      onChange={event => onChange({ ...item, productName: event.target.value })} /></label>
      <label>{amountLabel}<input type="number" min="0.000000000001" step="any" value={item.appliedAmount} disabled={disabled}
        onChange={event => onChange({ ...item, appliedAmount: event.target.value })} /></label></div>
    <label>Amount unit<select value={item.appliedUnit} disabled={disabled} onChange={event => onChange({ ...item,
      appliedUnit: event.target.value,
      ...(!item.labelConcentration ? { labelConcentrationUnit: defaultConcentrationUnit(event.target.value) } : {}) })}>
      <option value="L">L · litres of product</option><option value="ML">mL · millilitres of product</option>
      <option value="KG">kg · kilograms of product</option><option value="G">g · grams of product</option></select></label>
    <div className="capture-ingredients-heading"><div><strong>Active substances in this product</strong>
      <p className="muted small">The amount above applies to the whole product. Each row below describes one ingredient.</p></div>
      <span className="capture-ingredient-count">{ingredients.filter(row => row.substanceId).length} listed</span></div>
    <div className="capture-ingredients-list">{ingredients.map((ingredient, position) => <div className="capture-ingredient-row" key={position}>
      <span className="capture-ingredient-number">{position + 1}</span>
      <label>Active substance<select value={ingredient.substanceId} disabled={disabled} onChange={event => changeIngredient(position, { substanceId: event.target.value })}>
        <option value="">Not identified</option>{substances.map(row => <option key={row.id} value={row.id}>{row.name}</option>)}
      </select></label>
      <label>Concentration on label<input type="number" min="0.000000000001" step="any" value={ingredient.labelConcentration} disabled={disabled}
        onChange={event => changeIngredient(position, { labelConcentration: event.target.value })} /></label>
      <label>Concentration unit<select value={ingredient.labelConcentrationUnit} disabled={disabled}
        onChange={event => changeIngredient(position, { labelConcentrationUnit: event.target.value })}>
        {concentrationUnits.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
      </select></label>
      {position > 0 && <button type="button" className="text-button capture-ingredient-remove" disabled={disabled}
        onClick={() => removeIngredient(position)}>Remove</button>}
      {ingredient.labelConcentration && concentrationUnitNote(item.appliedUnit, ingredient.labelConcentrationUnit) &&
        <p className="muted small capture-ingredient-note" role="note">{concentrationUnitNote(item.appliedUnit, ingredient.labelConcentrationUnit)}</p>}
    </div>)}</div>
    <button type="button" className="secondary" disabled={disabled || ingredients.length >= 20}
      onClick={() => onChange({ ...item, additionalIngredients: [...item.additionalIngredients,
        ingredientDraft(defaultConcentrationUnit(item.appliedUnit))] })}>+ Add active substance</button>
  </section>;
}
