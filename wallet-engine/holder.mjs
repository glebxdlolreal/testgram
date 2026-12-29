import sodium from 'libsodium-wrappers';
import { readFileSync, writeFileSync, rmSync, existsSync } from 'node:fs';
import { wrap, unwrap } from './backup.mjs';
import { listen, fail } from './socket.mjs';

await sodium.ready;
const vault = process.env.VAULT_DIR || '/vault';
const keyPath = vault + '/holder';
if (!existsSync(keyPath)) writeFileSync(keyPath, sodium.randombytes_buf(32), { flag: 'wx', mode: 0o600 });
const keys = sodium.crypto_sign_seed_keypair(readFileSync(keyPath));
function file(id) {
  if (!/^[a-f0-9]{64}$/.test(id)) fail();
  return vault + '/' + id;
}
listen('dc' + process.env.DC, {
  key: () => Buffer.from(keys.publicKey).toString('base64'),
  store({ backup, envelope }) {
    const blob = Buffer.from(envelope, 'base64');
    unwrap(blob, keys.privateKey).fill(0);
    writeFileSync(file(backup), blob, { flag: 'wx', mode: 0o600 });
    return true;
  },
  export({ backup, publicKey }) {
    const share = unwrap(readFileSync(file(backup)), keys.privateKey);
    try { return wrap(share, Buffer.from(publicKey, 'base64')).toString('base64'); }
    finally { share.fill(0); }
  },
  erase({ backup }) {
    rmSync(file(backup), { force: true });
    return true;
  }
});
