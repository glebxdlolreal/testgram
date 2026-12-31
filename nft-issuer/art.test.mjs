import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { gzipSync } from 'node:zlib';
import sharp from 'sharp';
import { preserveDocumentId, renderGift } from './art.mjs';

const animation = Buffer.from(JSON.stringify({ v: '5.7.0', fr: 30, ip: 10, op: 70,
  w: 512, h: 512, layers: [{ ty: 4, ind: 1, ip: 0, op: 70, st: 0, ks: { o: { a: 0, k: 100 } },
    shapes: [{ ty: 'rc', p: { a: 0, k: [256,256] }, s: { a: 0, k: [256,256] }, r: { a: 0, k: 0 } },
      { ty: 'fl', c: { a: 0, k: [1,0,0,1] }, o: { a: 0, k: 100 } }] }] }));
const pattern = { type: 'pattern', documentId: '5199591943746650619' };
const backdrop = { type: 'backdrop', centerColor: 0x00ff00, edgeColor: 0x0000ff, patternColor: 0 };

async function fixture(id = '2000001') {
  const root = mkdtempSync(tmpdir() + '/gift-art-');
  const webp = await sharp({ create: { width: 512, height: 512, channels: 4, background: '#1273de' } })
    .webp().toBuffer();
  writeFileSync(root + '/' + id + '.lottie.json', animation);
  writeFileSync(root + '/' + pattern.documentId + '.tgs', gzipSync(animation));
  writeFileSync(root + '/collection-2.webp', webp);
  return { root, webp };
}

test('Messenger Int64 model IDs select the exact asset and reject unsafe paths', async () => {
  const { root } = await fixture('5355204183748291382');
  try {
    const { attributes } = JSON.parse('{"attributes":[{"type":"model","documentId":5355204183748291382},{"type":"pattern","documentId":5199591943746650619}]}', preserveDocumentId);
    await renderGift('2', '1', [...attributes, backdrop], { artRoot: root });
    await assert.rejects(renderGift('2', '1', attributes, { artRoot: root }), /backdrop/);
    await assert.rejects(renderGift('2', '1', [attributes[0], backdrop], { artRoot: root }), /pattern/);
    await assert.rejects(renderGift('2', '1', [...attributes, { ...backdrop, patternColor: null }], { artRoot: root }), /color/);
    for (const documentId of ['../2', '1e5', '9223372036854775808', 2 ** 60]) {
      await assert.rejects(renderGift('2', '1', [{ type: 'model', documentId }], { artRoot: root }), /documentId/);
    }
  } finally { rmSync(root, { recursive: true }); }
});

test('renderer refuses missing model artwork and never falls back to gift id', async () => {
  const root = mkdtempSync(tmpdir() + '/gift-art-missing-');
  try {
    writeFileSync(root + '/2.webp', Buffer.from('unrelated'));
    await assert.rejects(renderGift('2', '1', [{ type: 'model', name: 'Classic' }]), /documentId/);
    await assert.rejects(renderGift('2', '1', [{ type: 'model', name: 'Classic', documentId: 2000001 }], { artRoot: root }), /Missing real gift model animation/);
  } finally { rmSync(root, { recursive: true }); }
});

test('gift cover includes model, radial backdrop and a tinted repeating symbol', async () => {
  const { root, webp } = await fixture();
  try {
    const result = await renderGift('2', '1', [{ type: 'model', documentId: 2000001 }, pattern, backdrop], { artRoot: root });
    const scene = JSON.parse(result.animation);
    assert.deepEqual(scene.assets.find(a => a.id === scene.layers[0].refId).layers, JSON.parse(animation).layers);
    assert.equal(scene.op, 60);
    assert.equal(scene.layers[0].st, -10);
    const rgb = await sharp(result.webp).removeAlpha().raw().toBuffer();
    const channel = (x,y,c) => rgb[3*(512*y+x)+c];
    assert.ok(channel(256,256,0) > 240);
    assert.ok(channel(5,5,2) > 230);
    assert.ok(channel(84,249,1) < channel(84,215,1) - 15);
    assert.deepEqual((await renderGift('2', 'collection', [], { artRoot: root })).webp, webp);
    assert.deepEqual(gzipSync(result.animation).subarray(0, 2), Buffer.from([0x1f, 0x8b]));
  } finally { rmSync(root, { recursive: true }); }
});
