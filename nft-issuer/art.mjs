import { PNG } from 'pngjs';
import { createHash } from 'node:crypto';

// Original gift-box cover, with a stable palette for each new catalogue series.
export function cover(giftId) {
  const seed = createHash('sha256').update(giftId).digest();
  const image = new PNG({ width: 512, height: 512 });
  const color = [0, 1, 2].map(i => Math.round(145 + 90 * Math.cos(seed[0] / 256 * 2 * Math.PI + i * 2.094)));
  const ribbon = [255, 205 + seed[1] % 46, 128 + seed[2] % 80];
  for (let y = 0; y < 512; y++) {
    for (let x = 0; x < 512; x++) {
      const dx = Math.abs(x - 256);
      const bow = Math.hypot((dx - 44) / 44, (y - 140 + dx * 0.4) / 27);
      const lid = dx < 162 && y >= 168 && y < 231;
      const box = dx < 144 && y >= 231 && y < 399;
      const band = (box || lid) && dx < 25;
      const loop = y < 168 && ((bow < 1.25 && bow > 0.6) || Math.hypot(dx, y - 157) < 30);
      const rgb = band || loop ? ribbon : color;
      const light = lid || loop ? 1.12 : box ? (y < 245 ? 0.72 : 1 - 0.25 * x / 512)
        : 0.14 + 0.35 * Math.max(0, 1 - Math.hypot(dx, y - 205) / 320);
      const offset = (y * 512 + x) * 4;
      for (let i = 0; i < 3; i++) image.data[offset + i] = Math.min(255, Math.round(rgb[i] * light));
      image.data[offset + 3] = 255;
    }
  }
  return PNG.sync.write(image);
}
