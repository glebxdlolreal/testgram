#!/usr/bin/env python3
"""
Import Telegram Star Gifts (base sticker + upgrade models, patterns, backdrops,
and craft-only models when present) from https://cdn.changes.tg/gifts/ into
MyTelegram (MinIO + MongoDB).

Examples:
  # List all gifts available on cdn.changes.tg/gifts/
  python3 scripts/import_star_gift.py --list

  # Import Plush Pepe as a limited gift (500 stars, supply 500, upgrade 25 stars)
  python3 scripts/import_star_gift.py "Plush Pepe" \\
      --stars 500 --supply 500 --upgrade-stars 25 --alt "🐸"

  # Dry-run without modifying MinIO or MongoDB
  python3 scripts/import_star_gift.py "Durov's Cap" --stars 250 --unlimited --dry-run

Environment overrides (optional — auto-detected from docker/compose/.env and
running containers when omitted):
  MONGO_URL, MONGO_DB, MINIO_ENDPOINT, MINIO_ACCESS_KEY, MINIO_SECRET_KEY,
  MINIO_BUCKET, MEDIA_DC_ID
"""
from __future__ import annotations

import argparse
import concurrent.futures
import gzip
import hashlib
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

CDN_BASE = "https://cdn.changes.tg/gifts"
USER_AGENT = "curl/8.0"
MIME_TGS = "application/x-tgsticker"

# Deterministic positive Int64 prefixes for documents that have no upstream Telegram
# documentId in the CDN metadata (original gift sticker and rare unmapped patterns).
ORIGINAL_DOC_ID_PREFIX = 0x5B00_0000_0000_0000
PATTERN_DOC_ID_PREFIX = 0x5A00_0000_0000_0000
MODEL_DOC_ID_PREFIX = 0x5C00_0000_0000_0000
DOC_ID_MASK = 0x00FF_FFFF_FFFF_FFFF

DEFAULT_GIFT_EMOJI = {
    "Plush Pepe": "🐸",
    "Durov's Cap": "🧢",
    "Santa Hat": "🎅",
    "Signet Ring": "💍",
    "Precious Peach": "🍑",
    "Spiced Wine": "🍷",
    "Jelly Bunny": "🐰",
    "Perfume Bottle": "🧴",
    "Eternal Rose": "🌹",
    "Berry Box": "🍓",
    "Vintage Cigar": "🚬",
    "Magic Potion": "🧪",
    "Kissed Frog": "🐸",
    "Evil Eye": "🧿",
    "Skull Flower": "💀",
    "Scared Cat": "🐱",
    "Homemade Cake": "🎂",
    "Genie Lamp": "🪔",
    "Lunar Snake": "🐍",
    "Party Sparkler": "🎇",
    "Witch Hat": "🧙",
    "Cookie Heart": "🍪",
    "Desk Calendar": "📅",
    "Jingle Bells": "🔔",
    "Snow Mittens": "🧤",
    "Mad Pumpkin": "🎃",
    "B-Day Candle": "🕯",
    "Crystal Ball": "🔮",
    "Swiss Watch": "⌚",
    "Diamond Ring": "💎",
    "Sakura Flower": "🌸",
    "Top Hat": "🎩",
    "Snow Globe": "❄️",
    "Candy Cane": "🍬",
    "Easter Egg": "🥚",
    "Heart Locket": "❤️",
    "Hoarse Horse": "🐴",
    "Resistance Dog": "🐶",
    "Myth Mask": "🎭",
}


def repo_root() -> Path:
    return Path(__file__).resolve().parent.parent


def load_dotenv(path: Path) -> Dict[str, str]:
    values: Dict[str, str] = {}
    if not path.exists():
        return values
    for raw in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = raw.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        k, v = line.split("=", 1)
        k = k.strip()
        v = v.strip()
        if len(v) >= 2 and v[0] == v[-1] and v[0] in ("'", '"'):
            v = v[1:-1]
        values[k] = v
    return values


def docker_container_ip(container_name: str) -> Optional[str]:
    try:
        out = subprocess.check_output(
            [
                "docker",
                "inspect",
                "-f",
                "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}",
                container_name,
            ],
            stderr=subprocess.DEVNULL,
            timeout=5,
        ).decode().strip()
        return out or None
    except Exception:
        return None


def resolve_storage_config() -> Dict[str, Any]:
    env_file = load_dotenv(repo_root() / "docker" / "compose" / ".env")

    mongo_url = os.environ.get("MONGO_URL")
    if not mongo_url:
        mongo_ip = docker_container_ip("mytelegram-mongodb-1") or "127.0.0.1"
        mongo_url = f"mongodb://{mongo_ip}:27017"

    mongo_db = (
        os.environ.get("MONGO_DB")
        or env_file.get("App__DatabaseName")
        or "tg"
    )

    minio_endpoint = os.environ.get("MINIO_ENDPOINT")
    if not minio_endpoint:
        minio_ip = docker_container_ip("mytelegram-minio-1") or "127.0.0.1"
        minio_endpoint = f"{minio_ip}:9000"

    minio_access = (
        os.environ.get("MINIO_ACCESS_KEY")
        or env_file.get("Minio__AccessKey")
        or ""
    )
    minio_secret = (
        os.environ.get("MINIO_SECRET_KEY")
        or env_file.get("Minio__SecretKey")
        or ""
    )
    minio_bucket = (
        os.environ.get("MINIO_BUCKET")
        or env_file.get("Minio__BucketName")
        or "tg-files"
    )
    dc_id = int(
        os.environ.get("MEDIA_DC_ID")
        or env_file.get("App__MediaDcId")
        or "2"
    )

    return {
        "mongo_url": mongo_url,
        "mongo_db": mongo_db,
        "minio_endpoint": minio_endpoint,
        "minio_access": minio_access,
        "minio_secret": minio_secret,
        "minio_bucket": minio_bucket,
        "dc_id": dc_id,
    }


def http_get(url: str, accept: Optional[str] = None, retries: int = 4) -> bytes:
    headers = {"User-Agent": USER_AGENT}
    if accept:
        headers["Accept"] = accept
    last_err: Optional[Exception] = None
    for attempt in range(retries):
        try:
            req = urllib.request.Request(url, headers=headers)
            with urllib.request.urlopen(req, timeout=30) as resp:
                return resp.read()
        except urllib.error.HTTPError as e:
            if e.code in (404, 403):
                raise
            last_err = e
        except Exception as e:
            last_err = e
        time.sleep(0.5 * (2 ** attempt))
    raise RuntimeError(f"Failed to fetch {url}: {last_err}")


def fetch_json(url: str) -> Any:
    return json.loads(http_get(url, accept="application/json").decode("utf-8"))


def normalize_filename_key(name: str) -> str:
    s = name.strip()
    if s.lower().endswith(".tgs"):
        s = s[:-4]
    # Normalize curly quotes/apostrophes and dashes found in some CDN JSON entries
    # (e.g., "Cupid’s Arrow" in patterns.json vs "Cupid's Arrow.tgs" on disk).
    s = (
        s.replace("\u2019", "'")
        .replace("\u2018", "'")
        .replace("\u02bc", "'")
        .replace("`", "'")
        .replace("\u201c", '"')
        .replace("\u201d", '"')
        .replace("\u2013", "-")
        .replace("\u2014", "-")
    )
    s = re.sub(r"\s+", " ", s)
    return s.casefold()


def build_dir_tgs_lookup(dir_entries: List[Dict[str, Any]]) -> Tuple[Dict[str, str], Dict[str, str]]:
    exact: Dict[str, str] = {}
    normalized: Dict[str, str] = {}
    for entry in dir_entries:
        if entry.get("is_dir"):
            continue
        fname = entry.get("name") or ""
        if not fname.endswith(".tgs"):
            continue
        rel_url = entry.get("url") or urllib.parse.quote(fname)
        exact[fname] = rel_url
        normalized[normalize_filename_key(fname)] = rel_url
    return exact, normalized


def resolve_tgs_rel_url(
    item: Dict[str, Any],
    exact: Dict[str, str],
    normalized: Dict[str, str],
) -> Optional[str]:
    candidates = [item.get("name") or ""]
    if item.get("telegramName") and item["telegramName"] != candidates[0]:
        candidates.append(item["telegramName"])
    for cand in candidates:
        if not cand:
            continue
        fname = f"{cand}.tgs"
        if fname in exact:
            return exact[fname]
        key = normalize_filename_key(cand)
        if key in normalized:
            return normalized[key]
    return None


def validate_tgs(data: bytes, label: str) -> None:
    if not data:
        raise ValueError(f"Empty TGS payload for {label}")
    try:
        raw = gzip.decompress(data)
        obj = json.loads(raw)
    except Exception as e:
        raise ValueError(f"Invalid TGS payload for {label}: {e}") from e
    if not isinstance(obj, dict) or "layers" not in obj:
        raise ValueError(f"TGS JSON for {label} is missing Lottie 'layers'")


def deterministic_doc_id(prefix: int, seed_bytes: bytes) -> int:
    digest = hashlib.sha256(seed_bytes).digest()
    low = int.from_bytes(digest[:8], "big") & DOC_ID_MASK
    return (prefix | low) & 0x7FFF_FFFF_FFFF_FFFF


def deterministic_access_hash(doc_id: int, salt: str) -> int:
    digest = hashlib.sha256(f"{salt}:{doc_id}".encode("utf-8")).digest()
    return int.from_bytes(digest[:8], "little", signed=True)


def download_cached(url: str, cache_path: Path, label: str) -> bytes:
    if cache_path.exists():
        data = cache_path.read_bytes()
        try:
            validate_tgs(data, label)
            return data
        except ValueError:
            cache_path.unlink(missing_ok=True)
    data = http_get(url)
    validate_tgs(data, label)
    cache_path.parent.mkdir(parents=True, exist_ok=True)
    cache_path.write_bytes(data)
    return data


def resolve_gift(id_to_name: Dict[str, str], query: str) -> Tuple[int, str]:
    q = query.strip()
    if q in id_to_name:
        return int(q), id_to_name[q]
    q_fold = q.casefold()
    for gid_str, title in id_to_name.items():
        if title.casefold() == q_fold:
            return int(gid_str), title
    # Substring fallback if unambiguous
    matches = [(int(gid_str), title) for gid_str, title in id_to_name.items() if q_fold in title.casefold()]
    if len(matches) == 1:
        return matches[0]
    if matches:
        names = ", ".join(f"{t} ({g})" for g, t in matches[:10])
        raise SystemExit(f"Ambiguous gift '{query}'. Matches: {names}")
    raise SystemExit(f"Gift '{query}' not found in {CDN_BASE}/id-to-name.json. Run --list to see all gifts.")


def build_document_row(
    doc_id: int,
    access_hash: int,
    data_len: int,
    filename: str,
    alt: str,
    dc_id: int,
    now_ts: int,
    is_pattern: bool,
    local_ref: str,
) -> Dict[str, Any]:
    from bson.int64 import Int64

    if is_pattern:
        primary_attr = {
            "_t": "TDocumentAttributeCustomEmoji",
            "Free": True,
            "TextColor": True,
            "Alt": alt,
            "Stickerset": {"_t": "TInputStickerSetEmpty"},
        }
    else:
        primary_attr = {
            "_t": "TDocumentAttributeSticker",
            "Alt": alt,
            "Stickerset": {"_t": "TInputStickerSetEmpty"},
            "Mask": False,
        }

    attributes2 = [
        primary_attr,
        {"_t": "TDocumentAttributeImageSize", "W": 512, "H": 512},
        {"_t": "TDocumentAttributeFilename", "FileName": filename},
    ]

    return {
        "_id": f"documentreadmodel-{doc_id}",
        "Id": f"documentreadmodel-{doc_id}",
        "DocumentId": Int64(doc_id),
        "LocalFile": local_ref,
        "AccessHash": Int64(access_hash),
        # No FileReference stored: FileReferenceStamper mints fresh references on send.
        "Date": int(now_ts),
        "DcId": int(dc_id),
        "MimeType": MIME_TGS,
        "Size": Int64(data_len),
        "Name": filename,
        "Thumbs": None,
        "VideoThumbs": None,
        "Attributes": None,
        "Attributes2": attributes2,
        "CreatorId": None,
        "Fingerprint": None,
        "Md5CheckSum": None,
        "ThumbId": None,
        "VideoThumbId": None,
        "Version": Int64(1),
    }


def upload_minio_if_needed(minio_client, bucket: str, doc_id: int, data: bytes) -> bool:
    key = str(doc_id)
    try:
        st = minio_client.stat_object(bucket, key)
        if st.size == len(data):
            return False
    except Exception:
        pass
    minio_client.put_object(
        bucket,
        key,
        io.BytesIO(data),
        length=len(data),
        content_type=MIME_TGS,
    )
    return True


def upsert_document_row(doc_col, row: Dict[str, Any], allow_overwrite: bool = False) -> str:
    doc_id = row["DocumentId"]
    existing = doc_col.find_one({"DocumentId": doc_id}, {"_id": 1, "Size": 1, "MimeType": 1, "LocalFile": 1})
    if existing is not None:
        same_size = int(existing.get("Size") or 0) == int(row["Size"])
        same_mime = existing.get("MimeType") == row["MimeType"]
        if same_size and same_mime:
            return "reused"
        if not allow_overwrite and not str(existing.get("LocalFile") or "").startswith("gifts/"):
            raise RuntimeError(
                f"DocumentId collision on {doc_id}: existing _id={existing['_id']} "
                f"(size={existing.get('Size')}, mime={existing.get('MimeType')}, local={existing.get('LocalFile')}) "
                f"vs new (size={row['Size']}, local={row['LocalFile']})"
            )
        doc_col.replace_one({"_id": existing["_id"]}, {**row, "_id": existing["_id"], "Id": existing["_id"]})
        return "updated"
    doc_col.insert_one(row)
    return "inserted"


def parse_args() -> argparse.Namespace:
    p = argparse.ArgumentParser(description="Import a Star Gift + upgrades from https://cdn.changes.tg/gifts/")
    p.add_argument("gift", nargs="?", help="Gift title (e.g. 'Plush Pepe') or Telegram gift ID")
    p.add_argument("--list", action="store_true", help="List all available gifts on cdn.changes.tg/gifts/ and exit")
    p.add_argument("--stars", type=int, default=500, help="Purchase price in Stars (default: 500)")
    p.add_argument("--convert-stars", type=int, default=None, help="Convert-to-Stars payout (default: 85%% of --stars)")
    p.add_argument("--upgrade-stars", type=int, default=25, help="Upgrade price in Stars; 0 = non-upgradable (default: 25)")
    p.add_argument("--supply", type=int, default=None, help="Total limited supply (enables limited=true)")
    p.add_argument("--auction", action="store_true", help="Create/keep a Star Gift auction for this gift")
    p.add_argument("--auction-slug", default=None, help="Auction slug (default: gift title without spaces)")
    p.add_argument("--auction-start-delay", type=int, default=900, help="Seconds from import until auction starts (default: 900)")
    p.add_argument("--auction-min-bid", type=int, default=500, help="Minimum bid in Stars (default: 500)")
    p.add_argument("--auction-supply", type=int, default=100, help="Total auction gifts (default: 100)")
    p.add_argument("--auction-gifts-per-round", type=int, default=10, help="Gifts awarded per round (default: 10)")
    p.add_argument("--auction-rounds", type=int, default=10, help="Number of auction rounds (default: 10)")
    p.add_argument("--auction-round-minutes", type=int, default=15, help="Duration of each round in minutes (default: 15)")
    p.add_argument("--unlimited", action="store_true", help="Force unlimited gift even if --supply was set")
    p.add_argument("--per-user", type=int, default=None, help="Max purchases per user (enables limited_per_user=true)")
    p.add_argument("--premium", action="store_true", help="Require Telegram Premium to buy")
    p.add_argument("--birthday", action="store_true", help="Mark as birthday gift")
    p.add_argument("--theme", dest="theme", action="store_true", default=True, help="Enable collectible chat theme (default: on)")
    p.add_argument("--no-theme", dest="theme", action="store_false", help="Disable collectible chat theme")
    p.add_argument("--peer-color", dest="peer_color", action="store_true", default=True, help="Enable collectible peer color (default: on)")
    p.add_argument("--no-peer-color", dest="peer_color", action="store_false", help="Disable collectible peer color")
    p.add_argument("--alt", type=str, default=None, help="Emoji alt for the gift sticker (auto-selected if known, else 🎁)")
    p.add_argument("--sort-order", type=int, default=0, help="Catalogue sort order (lower appears first; default: 0)")
    p.add_argument("--dc-id", type=int, default=None, help="Media DC ID (default: App__MediaDcId or 2)")
    p.add_argument("--workers", type=int, default=12, help="Concurrent CDN download workers (default: 12)")
    p.add_argument("--cache-dir", type=Path, default=None, help="Cache directory for downloaded TGS files (default: $TMPDIR/star-gift-cache)")
    p.add_argument("--dry-run", action="store_true", help="Download and validate everything without writing to MinIO or MongoDB")
    return p.parse_args()


def main() -> int:
    args = parse_args()

    print(f"Fetching catalogue from {CDN_BASE}/id-to-name.json ...")
    id_to_name: Dict[str, str] = fetch_json(f"{CDN_BASE}/id-to-name.json")

    if args.list:
        for gid, name in sorted(id_to_name.items(), key=lambda kv: kv[1].casefold()):
            print(f"  {gid}  {name}")
        print(f"\nTotal: {len(id_to_name)} gifts")
        return 0

    if not args.gift:
        raise SystemExit("Provide a gift name/ID or pass --list")

    gift_id, title = resolve_gift(id_to_name, args.gift)
    enc_title = urllib.parse.quote(title)
    alt = args.alt or DEFAULT_GIFT_EMOJI.get(title, "🎁")

    limited = (args.supply is not None) and (not args.unlimited)
    if limited and args.supply <= 0:
        raise SystemExit("--supply must be positive")
    convert_stars = args.convert_stars if args.convert_stars is not None else max(1, round(args.stars * 0.85))
    upgrade_stars: Optional[int] = args.upgrade_stars if args.upgrade_stars > 0 else None

    if args.auction:
        if args.unlimited:
            raise SystemExit("--auction cannot be combined with --unlimited")
        if args.auction_start_delay < 0 or args.auction_min_bid <= 0 or args.auction_supply <= 0 or args.auction_gifts_per_round <= 0 or args.auction_rounds <= 0 or args.auction_round_minutes <= 0:
            raise SystemExit("Auction delay must be nonnegative; bid, supply, gifts/round, rounds and minutes must be positive")
        if args.auction_gifts_per_round * args.auction_rounds < args.auction_supply:
            raise SystemExit("--auction-supply cannot exceed gifts-per-round × rounds")
        if args.supply is not None and args.supply != args.auction_supply:
            raise SystemExit("When using --auction, --supply must match --auction-supply")
        args.supply = args.auction_supply
        limited = True
    auction_slug = args.auction_slug or "".join(ch for ch in title if ch.isalnum())
    if args.auction and not auction_slug:
        raise SystemExit("Could not derive auction slug; set --auction-slug")

    cache_root = args.cache_dir or (Path(tempfile.gettempdir()) / "star-gift-cache")
    print(f"Selected gift: {title} (GiftId={gift_id}, alt={alt})")

    # 1. Fetch global CDN metadata
    global_backdrops_list: List[Dict[str, Any]] = fetch_json(f"{CDN_BASE}/backdrops.json")
    global_backdrop_ids: Dict[str, int] = {
        b["name"]: int(b["backdropId"]) for b in global_backdrops_list if "backdropId" in b
    }
    patterns_md5_map: Dict[str, str] = fetch_json(f"{CDN_BASE}/patterns.json")
    patterns_ce_list: List[Dict[str, Any]] = fetch_json(f"{CDN_BASE}/patterns-custom-emoji.json")
    patterns_ce_map: Dict[str, int] = {
        item["pattern"]: int(item["customEmojiId"]) for item in patterns_ce_list
    }

    # 2. Fetch gift-specific metadata & directory listings
    models_base = f"{CDN_BASE}/models/{enc_title}/"
    patterns_base = f"{CDN_BASE}/patterns/{enc_title}/"
    backdrops_base = f"{CDN_BASE}/backdrops/{enc_title}/"

    models_json: List[Dict[str, Any]] = fetch_json(f"{models_base}models.json")
    models_dir_exact, models_dir_norm = build_dir_tgs_lookup(fetch_json(models_base))

    patterns_json: List[Dict[str, Any]] = fetch_json(f"{patterns_base}patterns.json")
    patterns_dir_exact, patterns_dir_norm = build_dir_tgs_lookup(fetch_json(patterns_base))

    backdrops_json: List[Dict[str, Any]] = fetch_json(f"{backdrops_base}backdrops.json")

    regular_models = [m for m in models_json if not m.get("crafted")]
    crafted_models = [m for m in models_json if m.get("crafted")]
    print(
        f"CDN manifest: models={len(regular_models)} regular + {len(crafted_models)} crafted, "
        f"patterns={len(patterns_json)}, backdrops={len(backdrops_json)}"
    )

    # 3. Resolve download URLs for original + every model + every pattern
    original_url = f"{CDN_BASE}/originals/{gift_id}/Original.tgs"
    original_cache = cache_root / "originals" / str(gift_id) / "Original.tgs"

    download_jobs: List[Tuple[str, str, Path]] = [("original", original_url, original_cache)]

    model_rel_urls: Dict[str, str] = {}
    missing_models: List[str] = []
    for m in models_json:
        rel = resolve_tgs_rel_url(m, models_dir_exact, models_dir_norm)
        if not rel:
            missing_models.append(m["name"])
            continue
        model_rel_urls[m["name"]] = rel
        url = urllib.parse.urljoin(models_base, rel)
        local_name = urllib.parse.unquote(rel.lstrip("./"))
        download_jobs.append((f"model:{m['name']}", url, cache_root / "models" / title / local_name))

    pattern_rel_urls: Dict[str, str] = {}
    missing_patterns: List[str] = []
    for pat in patterns_json:
        rel = resolve_tgs_rel_url(pat, patterns_dir_exact, patterns_dir_norm)
        if not rel:
            missing_patterns.append(pat["name"])
            continue
        pattern_rel_urls[pat["name"]] = rel
        url = urllib.parse.urljoin(patterns_base, rel)
        local_name = urllib.parse.unquote(rel.lstrip("./"))
        download_jobs.append((f"pattern:{pat['name']}", url, cache_root / "patterns" / title / local_name))

    if missing_models or missing_patterns:
        raise RuntimeError(
            f"Unresolved CDN TGS files — missing models={missing_models}, missing patterns={missing_patterns}"
        )

    # 4. Download & validate all TGS files concurrently
    print(f"Downloading & validating {len(download_jobs)} TGS files (workers={args.workers}) ...")
    payloads: Dict[str, bytes] = {}

    def fetch_one(job: Tuple[str, str, Path]) -> Tuple[str, bytes]:
        key, url, cpath = job
        try:
            return key, download_cached(url, cpath, key)
        except urllib.error.HTTPError as e:
            if key == "original" and e.code == 404:
                fallback_url = f"{models_base}Original.tgs"
                return key, download_cached(fallback_url, cpath, key)
            raise

    with concurrent.futures.ThreadPoolExecutor(max_workers=max(1, args.workers)) as pool:
        futures = [pool.submit(fetch_one, job) for job in download_jobs]
        done = 0
        for fut in concurrent.futures.as_completed(futures):
            k, data = fut.result()
            payloads[k] = data
            done += 1
            if done % 50 == 0 or done == len(download_jobs):
                print(f"  validated {done}/{len(download_jobs)} TGS files")

    # 5. Assign deterministic positive Int64 DocumentIds and prepare DB records
    cfg = resolve_storage_config()
    dc_id = args.dc_id if args.dc_id is not None else cfg["dc_id"]
    now_ts = int(time.time())

    orig_bytes = payloads["original"]
    orig_doc_id = deterministic_doc_id(
        ORIGINAL_DOC_ID_PREFIX,
        f"gift-original:{gift_id}:".encode("utf-8") + hashlib.sha256(orig_bytes).digest(),
    )
    orig_access_hash = deterministic_access_hash(orig_doc_id, "gift-original")

    model_records: List[Dict[str, Any]] = []
    craft_records: List[Dict[str, Any]] = []
    files_to_publish: Dict[int, Dict[str, Any]] = {
        orig_doc_id: {
            "data": orig_bytes,
            "access_hash": orig_access_hash,
            "filename": f"{title}.tgs",
            "alt": alt,
            "is_pattern": False,
            "local_ref": f"gifts/originals/{gift_id}/Original.tgs",
        }
    }

    for m in models_json:
        m_name = m["name"]
        m_bytes = payloads[f"model:{m_name}"]
        if m.get("documentId"):
            m_doc_id = int(m["documentId"]) & 0x7FFF_FFFF_FFFF_FFFF
        else:
            m_doc_id = deterministic_doc_id(
                MODEL_DOC_ID_PREFIX,
                f"gift-model:{gift_id}:{m_name}:".encode("utf-8") + hashlib.sha256(m_bytes).digest(),
            )
        m_access_hash = deterministic_access_hash(m_doc_id, "gift-model")
        files_to_publish[m_doc_id] = {
            "data": m_bytes,
            "access_hash": m_access_hash,
            "filename": f"{m_name}.tgs",
            "alt": alt,
            "is_pattern": False,
            "local_ref": f"gifts/models/{title}/{m_name}.tgs",
        }
        rec = {
            "name": m_name,
            "rarity_permille": int(m.get("rarityPermille") or 0),
            "crafted": bool(m.get("crafted")),
            "doc_id": m_doc_id,
            "access_hash": m_access_hash,
            "size": len(m_bytes),
        }
        if rec["crafted"]:
            craft_records.append(rec)
        else:
            model_records.append(rec)

    pattern_records: List[Dict[str, Any]] = []
    matched_ce_patterns = 0
    for pat in patterns_json:
        p_name = pat["name"]
        p_bytes = payloads[f"pattern:{p_name}"]
        p_raw = gzip.decompress(p_bytes)
        p_md5 = hashlib.md5(p_raw).hexdigest()
        canon_rel = patterns_md5_map.get(p_md5)
        ce_key = canon_rel[:-4] if canon_rel and canon_rel.endswith(".tgs") else None
        if ce_key and ce_key in patterns_ce_map:
            p_doc_id = patterns_ce_map[ce_key] & 0x7FFF_FFFF_FFFF_FFFF
            matched_ce_patterns += 1
        else:
            p_doc_id = deterministic_doc_id(
                PATTERN_DOC_ID_PREFIX,
                b"gift-pattern:" + hashlib.sha256(p_raw).digest(),
            )
        p_access_hash = deterministic_access_hash(p_doc_id, "gift-pattern")
        files_to_publish[p_doc_id] = {
            "data": p_bytes,
            "access_hash": p_access_hash,
            "filename": f"{p_name}.tgs",
            "alt": "✨",
            "is_pattern": True,
            "local_ref": f"gifts/patterns/{canon_rel or (title + '/' + p_name + '.tgs')}",
        }
        pattern_records.append({
            "name": p_name,
            "rarity_permille": max(1, int(pat.get("rarityPermille") or 1)),
            "doc_id": p_doc_id,
            "access_hash": p_access_hash,
            "size": len(p_bytes),
        })

    backdrop_records: List[Dict[str, Any]] = []
    next_fallback_bd_id = max(global_backdrop_ids.values(), default=0) + 1
    for bd in backdrops_json:
        b_name = bd["name"]
        bd_id = global_backdrop_ids.get(b_name)
        if bd_id is None:
            bd_id = next_fallback_bd_id
            next_fallback_bd_id += 1
        backdrop_records.append({
            "name": b_name,
            "backdrop_id": bd_id,
            "center_color": int(bd["centerColor"]),
            "edge_color": int(bd["edgeColor"]),
            "pattern_color": int(bd["patternColor"]),
            "text_color": int(bd["textColor"]),
            "rarity_permille": max(1, int(bd.get("rarityPermille") or 1)),
        })

    print(
        f"Prepared: unique_docs={len(files_to_publish)} "
        f"(patterns matched to Telegram customEmojiId: {matched_ce_patterns}/{len(pattern_records)}), "
        f"regular_models={len(model_records)}, craft_models={len(craft_records)}, "
        f"patterns={len(pattern_records)}, backdrops={len(backdrop_records)}"
    )
    print(
        f"Gift config: GiftId={gift_id}, Title='{title}', Stars={args.stars}, "
        f"ConvertStars={convert_stars}, UpgradeStars={upgrade_stars}, "
        f"Limited={limited}, Supply={args.supply if limited else 'unlimited'}, "
        f"PerUser={args.per_user}, Premium={args.premium}, Birthday={args.birthday}, "
        f"ThemeAvailable={args.theme}, PeerColorAvailable={args.peer_color}, DcId={dc_id}"
    )

    if args.dry_run:
        print("DRY RUN — nothing written to MinIO or MongoDB.")
        return 0

    if not cfg["minio_access"] or not cfg["minio_secret"]:
        raise SystemExit("MinIO credentials not found; set MINIO_ACCESS_KEY and MINIO_SECRET_KEY")

    from bson.int64 import Int64
    from minio import Minio
    import pymongo

    minio_client = Minio(
        cfg["minio_endpoint"],
        access_key=cfg["minio_access"],
        secret_key=cfg["minio_secret"],
        secure=False,
    )
    bucket = cfg["minio_bucket"]
    if not minio_client.bucket_exists(bucket):
        minio_client.make_bucket(bucket)

    mongo_client = pymongo.MongoClient(cfg["mongo_url"])
    db = mongo_client[cfg["mongo_db"]]
    doc_col = db["eventflow-documentreadmodel"]
    gifts_col = db["star-gifts"]
    upgrade_col = db["star-gift-upgrade-config"]
    craft_col = db["star-gift-craft-config"]

    # 6. Upload TGS bodies to MinIO + register in eventflow-documentreadmodel
    uploaded_minio = 0
    skipped_minio = 0
    doc_stats = {"inserted": 0, "updated": 0, "reused": 0}

    for doc_id, info in files_to_publish.items():
        if upload_minio_if_needed(minio_client, bucket, doc_id, info["data"]):
            uploaded_minio += 1
        else:
            skipped_minio += 1
        row = build_document_row(
            doc_id=doc_id,
            access_hash=info["access_hash"],
            data_len=len(info["data"]),
            filename=info["filename"],
            alt=info["alt"],
            dc_id=dc_id,
            now_ts=now_ts,
            is_pattern=info["is_pattern"],
            local_ref=info["local_ref"],
        )
        status = upsert_document_row(doc_col, row)
        doc_stats[status] += 1

    print(
        f"Storage: MinIO uploaded={uploaded_minio} skipped={skipped_minio}; "
        f"eventflow-documentreadmodel inserted={doc_stats['inserted']} "
        f"updated={doc_stats['updated']} reused={doc_stats['reused']}"
    )

    # 7. Upsert star-gifts catalogue document
    # NOTE: FileReference MUST be a BSON array of int32 ([]), NOT Binary,
    # to match StarGiftDocument.FileReferenceBson deserialization.
    gift_doc: Dict[str, Any] = {
        "GiftId": Int64(gift_id),
        "Stars": Int64(args.stars),
        "ConvertStars": Int64(convert_stars),
        "UpgradeStars": Int64(upgrade_stars) if upgrade_stars is not None else None,
        "Limited": bool(limited),
        "SoldOut": False,
        "Birthday": bool(args.birthday),
        "RequirePremium": bool(args.premium),
        "LimitedPerUser": args.per_user is not None and args.per_user > 0,
        "AvailabilityTotal": int(args.supply) if limited else None,
        "AvailabilityRemains": int(args.supply) if limited else None,
        "AvailabilityResale": None,
        "FirstSaleDate": now_ts if limited else None,
        "LastSaleDate": None,
        "ResellMinStars": None,
        "Title": title,
        "PerUserTotal": int(args.per_user) if (args.per_user is not None and args.per_user > 0) else None,
        "PerUserRemains": int(args.per_user) if (args.per_user is not None and args.per_user > 0) else None,
        "LockedUntilDate": None,
        "ReleasedByPeerType": None,
        "ReleasedByPeerId": None,
        "RandomId": Int64(gift_id),
        "DocumentId": Int64(orig_doc_id),
        "DocumentAccessHash": Int64(orig_access_hash),
        "FileReference": [],
        "DocumentDate": now_ts,
        "MimeType": MIME_TGS,
        "DocumentSize": Int64(len(orig_bytes)),
        "DcId": int(dc_id),
        "PeerColorAvailable": bool(args.peer_color),
        "BackgroundCenterColor": None,
        "BackgroundEdgeColor": None,
        "BackgroundTextColor": None,
        "StickerAlt": alt,
        "SortOrder": int(args.sort_order),
        "Hidden": False,
        "DropOriginalDetailsStars": None,
        "IsAuction": bool(args.auction),
        "AuctionSlug": auction_slug if args.auction else None,
        "GiftsPerRound": int(args.auction_gifts_per_round) if args.auction else None,
        "AuctionStartDate": int(now_ts + args.auction_start_delay) if args.auction else None,
        # ThemeAvailable=true with ThemeSettings=null makes StarGiftThemeHelper
        # derive each collectible's light+dark chat theme from its own backdrop.
        "ThemeAvailable": bool(args.theme),
        "ThemeSettings": None,
    }
    gifts_col.update_one({"GiftId": Int64(gift_id)}, {"$set": gift_doc}, upsert=True)

    if args.auction:
        from bson import ObjectId
        auctions_col = db["star-gift-auctions"]
        start_date = int(now_ts + args.auction_start_delay)
        round_duration = int(args.auction_round_minutes * 60)
        auction_doc = {
            "GiftId": Int64(gift_id), "Slug": auction_slug, "Version": 1,
            "StartDate": start_date,
            "EndDate": start_date + round_duration * args.auction_rounds,
            "MinBidAmount": Int64(args.auction_min_bid),
            "GiftsPerRound": int(args.auction_gifts_per_round),
            "TotalRounds": int(args.auction_rounds), "CurrentRound": 1,
            "GiftsLeft": int(args.auction_supply), "AvailabilityTotal": int(args.auction_supply),
            "NextRoundAt": 0, "RoundDurationSeconds": round_duration,
            "RoundExtendWindowSeconds": 300, "RoundExtendTopCount": 3,
            "Finished": False, "AveragePrice": Int64(0), "AveragePriceCount": 0,
            "Bids": [],
            "RoundConfigs": [{"RoundNumber": n, "DurationSeconds": round_duration,
                              "ExtendWindowSeconds": 300, "ExtendTopCount": 3}
                             for n in range(1, args.auction_rounds + 1)],
        }
        # Idempotent: never reset bids, progress or version of an existing auction.
        auctions_col.update_one({"GiftId": Int64(gift_id)}, {"$setOnInsert": {"_id": ObjectId(), **auction_doc}}, upsert=True)
        print(f"Auction: slug={auction_slug}, starts={start_date}, supply={args.auction_supply}, min_bid={args.auction_min_bid}, rounds={args.auction_rounds}×{args.auction_round_minutes}m")

    # 8. Replace gift-specific entries in star-gift-upgrade-config
    upgrade_entries: List[Dict[str, Any]] = []
    for m in model_records:
        upgrade_entries.append({
            "Type": "model",
            "GiftId": Int64(gift_id),
            "Name": m["name"],
            "RarityPermille": max(1, int(m["rarity_permille"])),
            "RarityTier": None,
            "Crafted": False,
            "StickerAlt": alt,
            "DocumentId": Int64(m["doc_id"]),
            "DocumentAccessHash": Int64(m["access_hash"]),
            "FileReference": [],
            "DocumentDate": now_ts,
            "MimeType": MIME_TGS,
            "DocumentSize": Int64(m["size"]),
            "DcId": int(dc_id),
        })
    for pat in pattern_records:
        upgrade_entries.append({
            "Type": "pattern",
            "GiftId": Int64(gift_id),
            "Name": pat["name"],
            "RarityPermille": int(pat["rarity_permille"]),
            "RarityTier": None,
            "Crafted": False,
            "StickerAlt": "✨",
            "DocumentId": Int64(pat["doc_id"]),
            "DocumentAccessHash": Int64(pat["access_hash"]),
            "FileReference": [],
            "DocumentDate": now_ts,
            "MimeType": MIME_TGS,
            "DocumentSize": Int64(pat["size"]),
            "DcId": int(dc_id),
        })
    for bd in backdrop_records:
        upgrade_entries.append({
            "Type": "backdrop",
            "GiftId": Int64(gift_id),
            "Name": bd["name"],
            "RarityPermille": int(bd["rarity_permille"]),
            "RarityTier": None,
            "Crafted": False,
            "BackdropId": int(bd["backdrop_id"]),
            "CenterColor": int(bd["center_color"]),
            "EdgeColor": int(bd["edge_color"]),
            "PatternColor": int(bd["pattern_color"]),
            "TextColor": int(bd["text_color"]),
        })

    upgrade_col.delete_many({"GiftId": Int64(gift_id)})
    if upgrade_entries:
        upgrade_col.insert_many(upgrade_entries)

    # 9. Replace gift-specific craft-only models in star-gift-craft-config (if any)
    craft_col.delete_many({"gift_id": Int64(gift_id)})
    if craft_records:
        craft_entries = [
            {
                "type": "model",
                "gift_id": Int64(gift_id),
                "name": cm["name"],
                "rarity_tier": "rare",
                "rarity_permille": max(1, int(cm["rarity_permille"]) or 10),
                "document_id": Int64(cm["doc_id"]),
                "document_access_hash": Int64(cm["access_hash"]),
                "file_reference": [],
                "document_date": now_ts,
                "mime_type": MIME_TGS,
                "document_size": Int64(cm["size"]),
                "dc_id": int(dc_id),
            }
            for cm in craft_records
        ]
        craft_col.insert_many(craft_entries)

    # 10. Ensure helpful indexes exist
    gifts_col.create_index([("GiftId", 1)], unique=True)
    upgrade_col.create_index([("GiftId", 1), ("Type", 1)])
    craft_col.create_index([("gift_id", 1), ("type", 1)])

    print(
        f"Done! Imported '{title}' (GiftId={gift_id}): "
        f"{len(model_records)} models, {len(craft_records)} craft models, "
        f"{len(pattern_records)} patterns, {len(backdrop_records)} backdrops."
    )
    return 0


if __name__ == "__main__":
    sys.exit(main())
