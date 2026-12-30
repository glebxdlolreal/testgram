import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { Address, external } from '@ton/core';
import { Journal } from './journal.mjs';

test('a crash before broadcast preserves one signed message and recipient', async t => {
  const dir = mkdtempSync(tmpdir() + '/gift-journal-');
  t.after(() => rmSync(dir, { recursive: true }));
  const path = dir + '/sends.db';
  const journal = new Journal(path);
  const prepare = (store, to, now, sign) => store.prepare('item', to, now, sign);
  const signed = await prepare(journal, 'alice', 500, async (seq, created) => {
    assert.equal(seq, 0);
    assert.equal(created, 440);
    return external({ to: new Address(0, Buffer.alloc(32)) });
  });
  journal.db.close();
  const restarted = new Journal(path);
  assert.equal(await prepare(restarted, 'alice', 600, assert.fail), signed);
  await assert.rejects(prepare(restarted, 'bob', 600, assert.fail), /conflict/);
  await assert.rejects(prepare(restarted, 'alice', 90000, assert.fail), /Expired/);
  restarted.confirm('item', 'tx');
  await assert.rejects(prepare(restarted, 'alice', 700, assert.fail), /confirmed/);
  restarted.db.close();
});
