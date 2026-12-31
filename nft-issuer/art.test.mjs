import test from 'node:test';
import assert from 'node:assert/strict';
import { renderGift } from './art.mjs';

test('renderer never infers a model image from gift id', async () => {
  const withoutModelDocument = await renderGift('2', '1', [{ type: 'model', name: 'Classic' }]);
  const withUnknownModelDocument = await renderGift('2', '1', [{ type: 'model', name: 'Classic', documentId: 2000001 }]);
  assert.equal(JSON.parse(withoutModelDocument.animation).assets.length, 0);
  assert.equal(JSON.parse(withUnknownModelDocument.animation).assets.length, 0);
  assert.notDeepEqual(withoutModelDocument.webp, Buffer.alloc(0));
});
