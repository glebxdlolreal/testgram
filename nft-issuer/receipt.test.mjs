import test from 'node:test';
import assert from 'node:assert/strict';
import { Address } from '@ton/core';
import { transferBody } from './contracts.mjs';
import { matchesDeposit } from './ton.mjs';

test('settle only a finalized, successful transfer from the expected wallet for this request', () => {
  const item = new Address(0, Buffer.alloc(32, 1));
  const sender = new Address(0, Buffer.alloc(32, 2));
  const custody = new Address(0, Buffer.alloc(32, 3));
  const body = transferBody(42n, sender, custody, 1000000n);
  const tx = {
    finality: 'finalized', emulated: false, account: item.toRawString(),
    description: { aborted: false, compute_ph: { success: true } },
    in_msg: { source: sender.toRawString(), destination: item.toRawString(),
      message_content: { hash: body.hash().toString('base64') } }
  };
  assert(matchesDeposit(tx, item, sender, body));
  assert(!matchesDeposit(tx, item, sender, transferBody(43n, sender, custody, 1000000n)));
  assert(!matchesDeposit(tx, item, custody, body));
  assert(!matchesDeposit({ ...tx, emulated: true }, item, sender, body));
  assert(!matchesDeposit({ ...tx, finality: 'pending' }, item, sender, body));
  assert(!matchesDeposit({ ...tx, description: { aborted: true } }, item, sender, body));
});
