import { createHash } from 'node:crypto';
import sharp from 'sharp';

const fixed = k => ({ a: 0, k });
const palettes = [
  ['23376b', '528aff', 'a4e8ff', 'ffcf60'],
  ['522e75', 'ac67ed', 'f09cff', 'ffe58c'],
  ['124858', '17b9b3', '72f8d9', 'ffbd66'],
  ['722f56', 'f4678b', 'ffb7b0', 'fff39c']
];

// Both renderers use the same rounded rectangles, in painter's order.
export async function renderGift(id, num) {
  const seed = createHash('sha256').update(id + ':' + num).digest();
  const [bg, box, lid, ribbon] = palettes[seed[0] % palettes.length];
  const background = [[256, 256, 512, 512, 0, bg]];
  for (let i = 1; i < 31; i += 3) {
    const size = 5 + seed[i] % 14;
    background.push([24 + seed[i+1] * 1.8, 24 + seed[i+2] * 1.8, size, size, size / 2, lid]);
  }
  const band = 40 + seed[31] % 28;
  const gift = [
    [256, 303, 264, 192, 26, box], [256, 303, band, 192, 0, ribbon],
    [256, 240, 264, 22, 0, bg], [202, 163, 110, 82, 41, ribbon],
    [310, 163, 110, 82, 41, ribbon], [202, 163, 64, 38, 19, bg],
    [310, 163, 64, 38, 19, bg], [256, 175, 54, 62, 22, ribbon],
    [256, 213, 300, 66, 16, lid], [256, 213, band, 66, 0, ribbon]
  ];
  const svg = [...background, ...gift].map(([x,y,w,h,r,c]) =>
    `<rect x="${x-w/2}" y="${y-h/2}" width="${w}" height="${h}" rx="${r}" fill="#${c}"/>`).join('');
  const webp = await sharp(Buffer.from(`<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512">${svg}</svg>`))
    .webp({ quality: 90 }).toBuffer();
  function layer(ind, nm, rects, position) {
    return { ind, nm, ty: 4, ip: 0, op: 60, st: 0, sr: 1, ddd: 0, ao: 0,
      ks: { o: fixed(100), r: fixed(0), p: position, a: fixed([0,0,0]), s: fixed([100,100,100]) },
      shapes: rects.toReversed().map(([x,y,w,h,r,c]) => ({ ty: 'gr', it: [
        { ty: 'rc', d: 1, s: fixed([w,h]), p: fixed([x,y]), r: fixed(r) },
        { ty: 'fl', c: fixed([...Buffer.from(c, 'hex')].map(v => v / 255).concat(1)), o: fixed(100), r: 1 },
        { ty: 'tr', p: fixed([0,0]), a: fixed([0,0]), s: fixed([100,100]), r: fixed(0), o: fixed(100) }
      ] })) };
  }
  const frame = (t, y) => ({ t, s: [0,y,0], i: { x: [0.6], y: [1] }, o: { x: [0.4], y: [0] } });
  const animation = Buffer.from(JSON.stringify({
    v: '5.7.0', fr: 30, ip: 0, op: 60, w: 512, h: 512, ddd: 0, assets: [],
    layers: [layer(1, 'Gift', gift, { a: 1, k: [frame(0, 0), frame(30, -28), frame(60, 0)] }),
      layer(2, 'Backdrop', background, fixed([0,0,0]))]
  }));
  return { webp, animation };
}
