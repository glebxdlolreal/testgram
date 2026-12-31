import { existsSync, mkdirSync, readFileSync, writeFileSync, linkSync, unlinkSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { gzipSync } from 'node:zlib';
import { testAddress } from './contracts.mjs';
import { renderGift } from './art.mjs';

function publish(path, data) {
  const tmp = path + '.' + randomUUID();
  writeFileSync(tmp, data, { mode: 0o644, flag: 'wx' });
  try {
    linkSync(tmp, path);
  } catch (e) {
    if (e.code !== 'EEXIST' || !readFileSync(path).equals(data)) throw Error('Metadata conflict');
  } finally {
    unlinkSync(tmp);
  }
}

export function validateMetadata(json, v2, image) {
  let document;
  try { document = JSON.parse(json.toString('utf8')); }
  catch { throw Error('Metadata conflict'); }
  try {
    if (typeof document.image !== 'string' || new URL(document.image).protocol !== 'https:' ||
        (v2 && document.image !== image) ||
        (document.image_small !== undefined && (typeof document.image_small !== 'string' || new URL(document.image_small).protocol !== 'https:')) ||
        (document.lottie !== undefined && (typeof document.lottie !== 'string' || new URL(document.lottie).protocol !== 'https:')) ||
        (document.lottie_tgs !== undefined && (typeof document.lottie_tgs !== 'string' || new URL(document.lottie_tgs).protocol !== 'https:')) ||
        (document.content_url !== undefined && (typeof document.content_url !== 'string' || new URL(document.content_url).protocol !== 'https:')))
      throw Error('Metadata conflict: invalid URI');
  } catch (error) {
    if (error.message.startsWith('Metadata conflict')) throw error;
    throw Error('Metadata conflict: invalid URI');
  }
  return document;
}

function attributesFor(values) {
  const names = new Map(values.map(a => [a.type, a.name]));
  return [['model', 'Model'], ['backdrop', 'Backdrop'], ['pattern', 'Symbol']]
    .filter(([type]) => names.get(type)?.trim())
    .map(([type, trait_type]) => ({ trait_type, value: names.get(type) }));
}

function originalDetails(p) {
  if (!p || p.originalDetailsDropped) return undefined;
  const details = {};
  if (!p.nameHidden) {
    if (p.senderName) details.sender_name = p.senderName;
    if (p.senderTelegramId > 0) details.sender_telegram_id = p.senderTelegramId;
  }
  if (p.recipientName) details.recipient_name = p.recipientName;
  if (p.recipientTelegramId > 0) details.recipient_telegram_id = p.recipientTelegramId;
  if (p.date > 0) details.date = new Date(p.date * 1000).toISOString().slice(0, 10);
  if (p.messageText?.trim()) details.message = p.messageText;
  return details;
}

export async function publishMetadata(config, series, giftId, num, catalogTitle, provenance, giftAttributes = []) {
  const title = config.titles[giftId] || catalogTitle?.trim() || ('Testgram Gift ' + giftId);
  const target = num ? series.item(num) : series;
  const folder = num ? '' : '/collection';
  const dir = (config.root || '/data') + '/gifts' + folder;
  const path = dir + '/' + target.name;
  const url = config.giftBase + folder + '/' + target.name;
  if (target.uri !== url + '.json') throw Error('Metadata conflict: unexpected target');
  const image = url + '.webp';
  const address = testAddress(target.address, config.network);
  mkdirSync(dir, { recursive: true });
  const { webp, animation } = await renderGift(giftId, num || 'collection');
  const tgs = gzipSync(animation);
  const json = existsSync(path + '.json') ? readFileSync(path + '.json') : Buffer.from(JSON.stringify({
    name: num ? title + ' #' + num : title,
    description: num ? `An exclusive ${title} collectible from Testgram.` : `${title} collectible gift collection from Testgram.`,
    image, image_size: webp.length, external_link: config.externalLink,
    ...(num ? {
      gift_address: address, image_small: image, image_small_size: webp.length,
      content_url: target.uri, lottie: url + '.lottie.json', lottie_tgs: url + '.tgs', lottie_tgs_size: tgs.length,
      attributes: attributesFor(giftAttributes), original_details: originalDetails(provenance)
    } : { collection_address: address })
  }, null, 2));
  // A retry must reuse the first published snapshot even if a user has changed their display name.
  const doc = validateMetadata(json, true, image);
  if (num ? doc.gift_address !== address || doc.content_url !== target.uri || doc.image_small !== image ||
      doc.lottie !== url + '.lottie.json' || doc.lottie_tgs !== url + '.tgs' : doc.collection_address !== address)
    throw Error('Metadata conflict: identity mismatch');

  async function put(ext, data, mime) {
    publish(path + ext, data);
    const response = await (config.fetch || fetch)(url + ext, { redirect: 'error', signal: AbortSignal.timeout(10000) });
    if (response.status !== 200 || response.headers.get('content-type')?.split(';')[0] !== mime ||
        !Buffer.from(await response.arrayBuffer()).equals(data)) throw Error('Publication failed: ' + url + ext);
  }
  await Promise.all([put('.webp', webp, 'image/webp'), ...(num ? [
    put('.lottie.json', animation, 'application/json'), put('.tgs', tgs, 'application/x-tgsticker')
  ] : [])]);
  await put('.json', json, 'application/json');
}
