import test from 'node:test';
import assert from 'node:assert/strict';
import { validateMetadata } from './metadata.mjs';

test('new metadata requires HTTPS image and matching per-item URI', () => {
  const image = 'https://testgramnft.xie.su/gift/Blue-Star-40.webp';
  const json = value => Buffer.from(JSON.stringify(value));
  assert.equal(validateMetadata(json({ image }), true, image).image, image);
  assert.throws(() => validateMetadata(json({ image: 'http://example.test/i.png' }), true, image), /invalid URI/);
  assert.throws(() => validateMetadata(json({ image: 'https://testgramnft.xie.su/images/mainnet-v2-1.png' }), true, image), /invalid URI/);
  assert.throws(() => validateMetadata(json({ image, lottie: 'http://example.test/a.json' }), true, image), /invalid URI/);
});

test('legacy published image URI remains accepted without rewriting', () => {
  const image = 'https://testgramnft.xie.su/images/testnet-1.png';
  assert.equal(validateMetadata(Buffer.from(JSON.stringify({ image })), false, image).image, image);
});

import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { gunzipSync } from 'node:zlib';
import { once } from 'node:events';
import { Address } from '@ton/core';
import { collection } from './contracts.mjs';
import { publishMetadata } from './metadata.mjs';
import sharp from 'sharp';

test('public gift site: immutable media, provenance, published address and strict routes', async t => {
  const root = mkdtempSync(tmpdir() + '/gift-site-');
  const artRoot = mkdtempSync(tmpdir() + '/gift-art-');
  const animationFixture = Buffer.from(JSON.stringify({ v: '5.7.0', fr: 60, ip: 0, op: 180,
    w: 512, h: 512, layers: [{ ty: 4, ind: 1, ip: 0, op: 180, ks: { p: { a: 0, k: [256,256] } }, shapes: [] }] }));
  const webpFixture = await sharp({ create: { width: 512, height: 512, channels: 4, background: '#1273de' } }).webp().toBuffer();
  writeFileSync(artRoot + '/2000001.lottie.json', animationFixture);
  writeFileSync(artRoot + '/2000002.lottie.json', animationFixture);
  writeFileSync(artRoot + '/collection-1.webp', webpFixture);
  process.env.NFT_DATA_ROOT = root;
  process.env.PORT = '0';
  const { site } = await import('../nft-site/server.mjs');
  if (!site.listening) await once(site, 'listening');
  t.after(() => { site.close(); rmSync(root, { recursive: true }); rmSync(artRoot, { recursive: true }); });
  const get = url => fetch('http://127.0.0.1:' + site.address().port + new URL(url).pathname);
  const giftBase = 'https://testgramnft.xie.su/gift';
  const config = { giftBase, root, artRoot, titles: {}, fetch: get };
  const series = collection(new Address(0, Buffer.alloc(32)), giftBase + '/collection', '1',
    { version: 'v2', itemBase: giftBase, slug: 'Blue-Star-42' });
  const attrs = [{ type: 'pattern', name: 'Dots', documentId: 2000002 }, { type: 'model', name: 'Sky', documentId: 2000001 },
    { type: 'backdrop', name: 'Mint', centerColor: 0x7ecb82, edgeColor: 0x459e5a, patternColor: 0x026b22 }];
  const props = { senderName: 'Kim', senderTelegramId: 17, recipientName: '星', recipientTelegramId: 21,
    date: 1748649600, messageText: '🌟 Привет! 🎁' };
  const put = (num, p) => publishMetadata(config, series, '1', num, 'Blue Star', p, attrs);
  const read = async num => (await get(series.item(num).uri)).json();
  await put(null);
  await Promise.all([put('42', props), put('42', props)]);
  const doc = await read('42');
  assert.equal(doc.image, giftBase + '/Blue-Star-42.webp');
  assert.equal(doc.lottie, giftBase + '/Blue-Star-42.lottie.json');
  assert.deepEqual(Object.keys(doc).sort(), ['attributes', 'description', 'image', 'lottie', 'name', 'original_details']);
  assert.deepEqual(doc.original_details, { sender_name: 'Kim', sender_telegram_id: 17, recipient_name: '星',
    recipient_telegram_id: 21, date: '2025-05-31', message: props.messageText });
  assert.deepEqual(doc.attributes.map(a => [a.trait_type, a.value]), [['Model','Sky'],['Backdrop','Mint'],['Symbol','Dots']]);
  const webp = await get(doc.image);
  assert.match(webp.headers.get('cache-control'), /immutable/);
  assert.equal(Buffer.from(await webp.arrayBuffer()).toString('ascii', 8, 12), 'WEBP');
  const lottie = await get(doc.lottie);
  assert.equal(lottie.headers.get('access-control-allow-origin'), '*');
  assert.equal((await get(giftBase + '/../withdraw')).headers.has('access-control-allow-origin'), false);
  const animation = Buffer.from(await lottie.arrayBuffer());
  assert.deepEqual(gunzipSync(await (await get(giftBase + '/Blue-Star-42.tgs')).arrayBuffer()), animation);
  assert.equal(JSON.parse(animation).fr, 60);
  assert.equal(JSON.parse(animation).op, 180);
  assert.deepEqual(JSON.parse(animation).layers.map(l => l.nm), ['Gift', 'Pattern', 'Color Icon', 'Background']);
  for (const ext of ['png','jpg','svg','mp4','gif','.json','%2ejson'])
    assert.equal((await get(giftBase + '/Blue-Star-42.' + ext)).status, 404);
  await put('42', { originalDetailsDropped: true });
  assert.deepEqual(await read('42'), doc);
  await put('43', { ...props, nameHidden: true, messageText: ' ' });
  assert.deepEqual((await read('43')).original_details, { recipient_name: '星', recipient_telegram_id: 21, date: '2025-05-31' });
  await put('44', { ...props, originalDetailsDropped: true });
  assert.equal((await read('44')).original_details, undefined);
  await put('45');
  assert.equal((await read('45')).original_details, undefined);
  const file = root + '/gifts/Blue-Star-42.json';
  writeFileSync(file, JSON.stringify({ ...doc, lottie: 'https://other.invalid/wrong.json' }));
  await assert.rejects(put('42', props), /identity mismatch/);
  assert.equal(JSON.parse(readFileSync(file)).lottie, 'https://other.invalid/wrong.json');
});
