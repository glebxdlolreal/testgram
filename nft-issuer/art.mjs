import { createHash } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import sharp from 'sharp';

const rgba = value => {
  const n = Number(value);
  return Number.isInteger(n) && n >= 0 && n <= 0xffffff ? n.toString(16).padStart(6, '0') : null;
};
const colour = (value, fallback) => rgba(value) || fallback;
const fixed = k => ({ a: 0, k });

function attrsFor(values = []) {
  return new Map(values.filter(a => a && typeof a.type === 'string').map(a => [a.type, a]));
}

function palette(seed, values) {
  const backdrop = attrsFor(values).get('backdrop') || {};
  return {
    center: colour(backdrop.centerColor, ['245f9b', '6f4b9a', '238b80', 'b34b72'][seed[0] % 4]),
    edge: colour(backdrop.edgeColor, ['12335e', '3c245e', '12554d', '6e264e'][seed[1] % 4]),
    pattern: colour(backdrop.patternColor, 'ffffff'),
    text: colour(backdrop.textColor, 'ffffff')
  };
}

function modelAsset(id, values) {
  const model = attrsFor(values).get('model');
  // The art volume may contain unrelated legacy previews. Never infer an asset from giftId;
  // only a file explicitly keyed by the selected model document is trusted.
  if (!model?.documentId) return null;
  const path = `/art/${String(model.documentId)}.png`;
  return existsSync(path) ? readFileSync(path) : null;
}

function svgFor(seed, values, collection) {
  const attrs = attrsFor(values);
  const colors = palette(seed, values);
  const model = attrs.get('model')?.name || 'Gift';
  const symbol = attrs.get('pattern')?.name || 'Symbol';
  const modelHash = createHash('sha256').update(model).digest();
  const iconCount = 8 + (modelHash[0] % 5);
  const icons = Array.from({ length: iconCount }, (_, i) => {
    const x = 42 + ((seed[(i * 3 + 2) % seed.length] * 1.7) % 428);
    const y = 42 + ((seed[(i * 3 + 3) % seed.length] * 1.7) % 428);
    const r = 7 + (seed[(i * 3 + 4) % seed.length] % 12);
    return `<g transform="translate(${x.toFixed(1)} ${y.toFixed(1)})" opacity=".28"><circle r="${r}" fill="#${colors.pattern}"/><path d="M0 ${-r * .6}L${r * .6} 0L0 ${r * .6}L${-r * .6} 0Z" fill="#${colors.text}"/></g>`;
  }).join('');
  const body = collection
    ? `<path d="M170 300h172v112H170z" fill="#${colors.edge}"/><path d="M153 290h206v34H153z" fill="#${colors.text}" opacity=".85"/><path d="M239 290h34v122h-34z" fill="#${colors.text}" opacity=".72"/><path d="M176 270c0-37 34-61 65-20 31-41 65-17 65 20v20H176z" fill="#${colors.center}"/><path d="M256 250v162" stroke="#${colors.text}" stroke-width="8" opacity=".55"/>`
    : `<path d="M166 291h180v126H166c-10 0-18-8-18-18V309c0-10 8-18 18-18Z" fill="#${colors.edge}"/><path d="M148 282h216v35H148z" fill="#${colors.text}" opacity=".9"/><path d="M239 282h34v135h-34z" fill="#${colors.text}" opacity=".75"/><path d="M177 261c0-39 35-64 79-19 44-45 79-20 79 19v21H177z" fill="#${colors.center}"/><circle cx="256" cy="247" r="20" fill="#${colors.text}" opacity=".7"/><path d="M256 228v189" stroke="#${colors.text}" stroke-width="7" opacity=".48"/>`;
  const label = collection ? '' : `<text x="256" y="470" text-anchor="middle" font-family="sans-serif" font-size="18" fill="#${colors.text}" opacity=".8">${String(symbol).replace(/[<&>]/g, '')}</text>`;
  return `<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512"><defs><linearGradient id="bg" x1="0" y1="0" x2="1" y2="1"><stop stop-color="#${colors.center}"/><stop offset="1" stop-color="#${colors.edge}"/></linearGradient></defs><rect width="512" height="512" rx="72" fill="url(#bg)"/>${icons}${body}${label}</svg>`;
}

function shapeLayer(ind, nm, shapes, position = [0, 0, 0], opacity = 100) {
  return { ind, nm, ty: 4, ip: 0, op: 180, st: 0, sr: 1, ddd: 0, ao: 0,
    ks: { o: fixed(opacity), r: fixed(0), p: fixed(position), a: fixed([0, 0, 0]), s: fixed([100, 100, 100]) },
    shapes };
}

function fillRect(x, y, w, h, color, radius = 0) {
  return { ty: 'gr', it: [
    { ty: 'rc', d: 1, s: fixed([w, h]), p: fixed([x, y]), r: fixed(radius) },
    { ty: 'fl', c: fixed([...Buffer.from(color, 'hex')].map(v => v / 255).concat(1)), o: fixed(100), r: 1 },
    { ty: 'tr', p: fixed([0, 0]), a: fixed([0, 0]), s: fixed([100, 100]), r: fixed(0), o: fixed(100) }
  ] };
}

function animationFor(seed, values, collection, asset) {
  const colors = palette(seed, values);
  const gift = [fillRect(166, 354, 180, 126, colors.edge, 18), fillRect(148, 299, 216, 35, colors.text),
    fillRect(239, 350, 34, 135, colors.text), fillRect(177, 272, 158, 42, colors.center, 20)];
  const pattern = Array.from({ length: 7 }, (_, i) => fillRect(
    48 + seed[(i * 2 + 4) % seed.length] % 416, 48 + seed[(i * 2 + 5) % seed.length] % 300,
    18 + seed[(i + 8) % seed.length] % 20, 18 + seed[(i + 9) % seed.length] % 20, colors.pattern, 9));
  const layers = [shapeLayer(1, 'Gift', gift), shapeLayer(2, 'Pattern', pattern, [0, 0, 0], 85),
    shapeLayer(3, 'Color Icon', [fillRect(236, 227, 40, 40, colors.text, 20)], [0, 0, 0], 75),
    shapeLayer(4, 'Background', [fillRect(256, 256, 512, 512, colors.center, 72)])];
  const assets = [];
  if (asset && !collection) {
    assets.push({ id: 'gift-art', w: 512, h: 512, p: `data:image/png;base64,${asset.toString('base64')}`, e: 1 });
    layers.unshift({ ind: 5, nm: 'Model', ty: 2, refId: 'gift-art', ip: 0, op: 180, st: 0, sr: 1,
      ks: { o: fixed(100), r: fixed(0), p: fixed([256, 256, 0]), a: fixed([256, 256, 0]), s: fixed([100, 100, 100]) } });
  }
  if (!collection) layers[0].ks.p = { a: 1, k: [
    { t: 0, s: [0, 10, 0], i: { x: [0.6], y: [1] }, o: { x: [0.4], y: [0] } },
    { t: 90, s: [0, -8, 0] }, { t: 180, s: [0, 10, 0] }
  ] };
  return Buffer.from(JSON.stringify({ v: '5.5.2', fr: 60, ip: 0, op: 180, w: 512, h: 512, ddd: 0, assets, layers }));
}

// Both outputs are derived from the selected backdrop and attribute identity. TGS is gzip of this JSON.
export async function renderGift(id, num, values = []) {
  const seed = createHash('sha256').update(JSON.stringify([String(id), String(num), values])).digest();
  const collection = num === 'collection';
  const asset = modelAsset(id, values);
  let image = sharp(Buffer.from(svgFor(seed, values, collection)));
  if (asset && !collection) image = image.composite([{ input: asset, blend: 'over' }]);
  const webp = await image.webp({ quality: 92, effort: 6 }).toBuffer();
  return { webp, animation: animationFor(seed, values, collection, asset) };
}
