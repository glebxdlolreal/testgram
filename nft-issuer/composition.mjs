import { readFileSync } from 'node:fs';
import { init } from 'rlottie';
import sharp from 'sharp';

// Square collectible layout in a 512-unit canvas. Symbols nearer the model
// are larger and more opaque. The two outside the canvas are clipped.
const symbols = [
  [515,204,7.6,10], [382,35,7.6,10], [129,35,7.6,10], [-2,204,7.6,10], [257,485,7.4,10],
  [178,441,7.5,15], [446,441,7.6,15], [479,332,7.6,15], [256,47,7.5,15], [47,120,7.6,15],
  [32,332,7.6,15], [66,441,7.6,15], [335,441,7.5,15], [465,120,7.6,15],
  [336,100,10,24], [174,100,10,24], [256,393,9.1,24], [84,249,11,24], [426,249,11,24],
  [388,371,9.1,24], [398,163,8.1,24], [114,163,8.1,24], [123,371,9.1,24],
];

function rgb(color) {
  if (!Number.isInteger(color) || color < 0 || color > 0xffffff)
    throw Error('Invalid gift backdrop color');
  return [color >> 16, (color >> 8) & 255, color & 255].map(n => n / 255);
}

const fixed = k => ({ a: 0, k });
function transform(x = 256, y = 256, scale = 100, opacity = 100) {
  return { p: fixed([x,y,0]), a: fixed([256,256,0]), s: fixed([scale,scale,100]),
    o: fixed(opacity), r: fixed(0) };
}

export function composeGift(model, pattern, backdrop) {
  const { fr, ip, op } = model;
  if (!(fr > 0 && op > ip) || !model.layers.length || !pattern.layers.length ||
      pattern.assets?.length || pattern.layers.some(l => l.ty !== 4))
    throw Error('Invalid gift animation or symbol');
  const duration = op - ip;
  const base = { sr: 1, ip: 0, op: duration, st: 0, bm: 0, ddd: 0 };
  const layer = (ind, nm, refId, ks) => ({ ...base, ind, nm, ty: 0, refId, ks, w: 512, h: 512 });
  const fill = (ind, nm, paint) => ({ ...base, ind, nm, ty: 4, ks: transform(), shapes: [
    { ty: 'rc', p: fixed([256,256]), s: fixed([516,516]), r: fixed(0), d: 1 },
    { o: fixed(100), r: 1, ...paint },
  ] });
  // Keep the model's original nested precompositions and its in-point.
  const assets = model.assets ?? [];
  if (assets.some(a => ['G','P','I'].includes(a.id))) throw Error('Gift asset ID conflict');
  return {
    v: model.v, fr, ip: 0, op: duration, w: 512, h: 512, ddd: 0,
    assets: [
      { id: 'G', layers: model.layers },
      { id: 'P', layers: symbols.map(([x,y,size,alpha], i) =>
        layer(i+1, 'Icon', 'I', transform(x,y,size,alpha))) },
      // Static symbol documents can have a shorter timeline than the model.
      { id: 'I', layers: pattern.layers.map(l => ({ ...l, ip: 0, op: duration })) },
      ...assets,
    ],
    layers: [
      { ...layer(1, 'Gift', 'G', transform(256,256,63)), st: -ip },
      { ...layer(2, 'Pattern', 'P', transform()), td: 1 },
      { ...fill(3, 'Color Icon', { ty: 'fl', c: fixed([...rgb(backdrop.patternColor),1]) }), tt: 1 },
      fill(4, 'Background', { ty: 'gf', t: 2, s: fixed([258,248]), e: fixed([511,510]),
        h: fixed(0), a: fixed(0), g: { p: 2, k: fixed([0,...rgb(backdrop.centerColor),1,...rgb(backdrop.edgeColor)]) } }),
    ],
  };
}

// Render the exact same scene for clients which only display the WebP.
// Load the bundled WASM locally; no external artwork or network renderer.
const wasm = readFileSync(new URL(import.meta.resolve('rlottie/wasm')));
const wasmUrl = 'data:application/wasm;base64,' + wasm.toString('base64');
export async function renderCover(animation) {
  const api = await init(wasmUrl);
  const handle = api.lottie_init();
  try {
    const ptr = api._malloc(animation.length + 1);
    api.HEAPU8.set(animation, ptr);
    api.HEAPU8[ptr + animation.length] = 0;
    if (!(api.lottie_load_from_data(handle, ptr) > 0)) throw Error('Cannot render gift cover');
    api.lottie_resize(handle, 512, 512);
    api.lottie_render(handle, 0);
    const start = api.lottie_buffer(handle);
    const pixels = api.HEAPU8.slice(start, start + 512 * 512 * 4);
    // Glows can change the alpha even at the edges. Reject missing pixels,
    // not a partially transparent but fully rendered background.
    if (!start || pixels.length !== 512 * 512 * 4 ||
        [0, 511, 512 * 511, 512 * 512 - 1].some(i => !pixels[i * 4 + 3]))
      throw Error('Incomplete gift cover');
    return await sharp(pixels, { raw: { width: 512, height: 512, channels: 4 } }).webp({ quality: 95 }).toBuffer();
  } finally {
    api.lottie_destroy(handle);
  }
}
