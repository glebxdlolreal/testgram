import test from 'node:test';
import assert from 'node:assert/strict';
import { validateMetadata } from './metadata.mjs';

test('new metadata requires HTTPS image and matching per-item URI', () => {
  const image = 'https://testgramnft.xie.su/images/mainnet-v2-1-40.png';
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
