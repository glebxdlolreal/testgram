import sodium from 'libsodium-wrappers';
import { createCipheriv, createDecipheriv, createHmac, randomBytes, timingSafeEqual } from 'node:crypto';

await sodium.ready;
const mac = (key, data, hash = 'sha512') => createHmac(hash, key).update(data).digest();
const header = Buffer.from('08dd908bd7', 'hex'); // mnemonic.decryptedKeyPart, bytes[215]

function shared(secret, peer) {
  const point = sodium.crypto_scalarmult(
    sodium.crypto_sign_ed25519_sk_to_curve25519(secret),
    sodium.crypto_sign_ed25519_pk_to_curve25519(peer));
  const key = mac('tde2e_shared_secret', point);
  sodium.memzero(point);
  try { return mac(key.subarray(0, 32), 'tde2e_encrypt_data'); }
  finally { key.fill(0); }
}

function messageId(keys, clear) {
  return createHmac('sha256', keys.subarray(32)).update(clear).update(Buffer.alloc(4)).digest().subarray(0, 16);
}

function crypt(keys, id, data, encrypt) {
  const k = mac(keys.subarray(0, 32), id);
  try {
    const cipher = (encrypt ? createCipheriv : createDecipheriv)('aes-256-cbc', k.subarray(0, 32), k.subarray(32, 48));
    cipher.setAutoPadding(false);
    return Buffer.concat([cipher.update(data), cipher.final()]);
  } finally { k.fill(0); }
}

export function wrap(part, peer) {
  if (part.length !== 215) throw Error();
  const ephemeral = sodium.crypto_sign_keypair();
  const keys = shared(ephemeral.privateKey, peer);
  sodium.memzero(ephemeral.privateKey);
  const clear = Buffer.concat([randomBytes(20), header, part]);
  clear[0] = 20;
  try {
    const id = messageId(keys, clear);
    return Buffer.concat([ephemeral.publicKey, id, crypt(keys, id, clear, true)]);
  } finally { clear.fill(0); keys.fill(0); }
}

export function unwrap(envelope, secret) {
  if (envelope.length !== 288) throw Error();
  const keys = shared(secret, envelope.subarray(0, 32));
  const id = envelope.subarray(32, 48);
  const clear = crypt(keys, id, envelope.subarray(48), false);
  try {
    if (!timingSafeEqual(messageId(keys, clear), id) || clear[0] !== 20 ||
        !clear.subarray(20, 25).equals(header)) throw Error();
    return Buffer.from(clear.subarray(25));
  } finally { keys.fill(0); clear.fill(0); }
}
