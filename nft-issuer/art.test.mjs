import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { gzipSync } from 'node:zlib';
import sharp from 'sharp';
import { renderGift } from './art.mjs';

const animation = Buffer.from(JSON.stringify({ v: '5.7.0', fr: 30, ip: 0, op: 60,
  w: 512, h: 512, layers: [{ ty: 4, nm: 'real model' }] }));

async function fixture() {
  const root = mkdtempSync(tmpdir() + '/gift-art-');
  const webp = await sharp({ create: { width: 512, height: 512, channels: 4, background: '#1273de' } })
    .webp().toBuffer();
  writeFileSync(root + '/2000001.lottie.json', animation);
  writeFileSync(root + '/2000001.webp', webp);
  writeFileSync(root + '/collection-2.webp', webp);
  return { root, webp };
}

test('renderer refuses missing model artwork and never falls back to gift id', async () => {
  const root = mkdtempSync(tmpdir() + '/gift-art-missing-');
  try {
    writeFileSync(root + '/2.webp', Buffer.from('unrelated'));
    await assert.rejects(renderGift('2', '1', [{ type: 'model', name: 'Classic' }]), /documentId/);
    await assert.rejects(renderGift('2', '1', [{ type: 'model', name: 'Classic', documentId: 2000001 }], { artRoot: root }), /Missing real gift model animation/);
  } finally { rmSync(root, { recursive: true }); }
});

test('renderer preserves the real model Lottie bytes and matching WebP', async () => {
  const { root, webp } = await fixture();
  try {
    const result = await renderGift('2', '1', [{ type: 'model', name: 'Classic', documentId: 2000001 }], { artRoot: root });
    assert.deepEqual(result.animation, animation);
    assert.deepEqual(result.webp, webp);
    assert.deepEqual((await renderGift('2', 'collection', [], { artRoot: root })).webp, webp);
    assert.deepEqual(gzipSync(result.animation).subarray(0, 2), Buffer.from([0x1f, 0x8b]));
  } finally { rmSync(root, { recursive: true }); }
});
