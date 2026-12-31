import { existsSync, mkdirSync, readFileSync, writeFileSync, linkSync, unlinkSync } from 'node:fs';
import { randomUUID } from 'node:crypto';
import { cover } from './art.mjs';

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
        (document.lottie !== undefined && (typeof document.lottie !== 'string' || new URL(document.lottie).protocol !== 'https:')))
      throw Error('Metadata conflict: invalid URI');
  } catch (error) {
    if (error.message.startsWith('Metadata conflict')) throw error;
    throw Error('Metadata conflict: invalid URI');
  }
  return document;
}

async function check(url, data) {
  const response = await fetch(url, { redirect: 'error', signal: AbortSignal.timeout(10000) });
  if (!response.ok || !Buffer.from(await response.arrayBuffer()).equals(data)) throw Error('Publication failed: ' + url);
}

export async function publishMetadata(config, series, giftId, num, catalogTitle) {
  const title = config.titles[giftId] || catalogTitle?.trim() || ('Testgram Gift ' + giftId);
  const target = num ? series.item(num) : series;
  const art = giftId === '1' ? 'blue-star.png' : '/art/' + giftId + '.png';
  const v2 = series.name.includes('-v2-');
  const imageTarget = num && !v2 ? series : target;
  const imagePath = '/data/images/' + imageTarget.name + '.png';
  const jsonPath = '/data/metadata/' + target.name + '.json';
  const png = existsSync(imagePath) ? readFileSync(imagePath)
    : existsSync(art) ? readFileSync(art) : cover(giftId);
  const image = config.images + '/' + imageTarget.name + '.png';
  const json = existsSync(jsonPath) ? readFileSync(jsonPath) : Buffer.from(JSON.stringify({
    name: num ? title + ' #' + num : title,
    description: `${title} collectible gift from Testgram.`,
    image,
    ...(config.lottie ? { lottie: config.lottie(giftId, num) } : {}),
    attributes: num ? [{ trait_type: 'Number', value: num }] : [],
    external_link: config.externalLink
  }, null, 2));
  validateMetadata(json, v2, image);
  mkdirSync('/data/images', { recursive: true });
  mkdirSync('/data/metadata', { recursive: true });
  publish(imagePath, png);
  publish(jsonPath, json);
  await Promise.all([check(image, png), check(target.uri, json)]);
}
