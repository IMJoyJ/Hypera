#!/usr/bin/env python3
"""Offline reproducible builder for Hypera OSK `.hime` CJK dictionaries.

Generates:
  - src/Hypera.Input/Resources/ime/zh_pinyin.hime  (languageId = 1, <= 1.0 MiB)
  - src/Hypera.Input/Resources/ime/ja_kana.hime    (languageId = 2, <= 1.5 MiB)

Permissive upstream sources ONLY (NO GPL/LGPL, NO IPAdic / Mozc dictionary*):
  1. Chinese Pinyin (zh-CN):
     AOSP platform/packages/inputmethods/PinyinIME
     `jni/data/rawdict_utf16_65105_freq.txt` (Apache-2.0)
  2. Japanese Kana -> Kanji (ja):
     WorksApplications SudachiDict `small_lex.csv` (Apache-2.0; includes UniDic
     under BSD-3-Clause) + Google Mozc `src/data/single_kanji/single_kanji.tsv`
     (BSD-3-Clause).

Frozen `.hime` binary specification (Little-Endian):
  Header (16 bytes):
    [0..3]   ASCII "HIME" (0x48 0x49 0x4D 0x45)
    [4..5]   uint16 version = 1
    [6..7]   uint16 languageId (1 = zh-CN, 2 = ja)
    [8..11]  uint32 entryCount
    [12..15] uint32 uncompressedBytes
  Payload [16..EOF]:
    Single standard Zstd frame decompressing to exactly `uncompressedBytes`.
  Uncompressed records (`entryCount` records, strictly ascending by unsigned
  `keyUtf8` bytes, zero duplicate keys):
    uint16 keyLen (> 0)
    byte[keyLen] keyUtf8
    uint16 candCount (1..24)
    `candCount` candidates (deduplicated per key, sorted best-first):
      uint16 textLen (> 0)
      byte[textLen] textUtf8
"""

from __future__ import annotations

import argparse
import collections
import csv
import hashlib
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import unicodedata
import urllib.request
import zipfile
from pathlib import Path

MAGIC = b"HIME"
FORMAT_VERSION = 1
HEADER_STRUCT = struct.Struct("<4sHHII")
U16_STRUCT = struct.Struct("<H")

LANG_ZH_CN = 1
LANG_JA = 2

MAX_CANDIDATES_PER_KEY = 24
MAX_ZH_BYTES = 1 * 1024 * 1024  # 1,048,576 B (1.0 MiB)
MAX_JA_BYTES = 1_572_864        # 1.5 MiB (1.5 * 1024 * 1024)

DEFAULT_ZSTD_LEVEL = 19

# Canonical upstream references (avoid raw.githubusercontent.com; honor system proxy).
AOSP_PINYIN_REPO = (
    "https://android.googlesource.com/platform/packages/inputmethods/PinyinIME"
)
AOSP_PINYIN_BRANCH = "main"

MOZC_REPO = "https://github.com/google/mozc.git"
MOZC_SINGLE_KANJI_REL = "src/data/single_kanji/single_kanji.tsv"

SUDACHI_DEFAULT_VERSION = "20261015"
SUDACHI_S3_URL_TEMPLATE = (
    "https://sudachi.s3.ap-northeast-1.amazonaws.com/"
    "sudachidict-raw/v1/{version}/small_lex.zip"
)
SUDACHI_CDN_URL_TEMPLATE = (
    "https://d2ej7fkh96fzlu.cloudfront.net/"
    "sudachidict-raw/v1/{version}/small_lex.zip"
)

# Tone-marked Pinyin vowels -> plain ASCII (`ü` variants -> `v`).
_PINYIN_CHAR_MAP = str.maketrans(
    {
        "ā": "a", "á": "a", "ǎ": "a", "à": "a",
        "ē": "e", "é": "e", "ě": "e", "è": "e",
        "ī": "i", "í": "i", "ǐ": "i", "ì": "i",
        "ō": "o", "ó": "o", "ǒ": "o", "ò": "o",
        "ū": "u", "ú": "u", "ǔ": "u", "ù": "u",
        "ǖ": "v", "ǘ": "v", "ǚ": "v", "ǜ": "v", "ü": "v",
        "ń": "n", "ň": "n", "ǹ": "n", "ḿ": "m",
    }
)
_ASCII_LOWER_RE = re.compile(r"^[a-z]+$")

# Default Japanese cost thresholds tuned to keep ja_kana.hime comfortably <= 1.5 MiB
# while retaining thorough everyday nouns, verbs, adjectives, proper names, and kanji.
DEFAULT_JA_MAX_COST_GENERAL = 9800
DEFAULT_JA_MAX_COST_PROPER = 10600
DEFAULT_JA_MAX_COST_INFLECTED = 8800
DEFAULT_JA_MAX_MOZC_PER_KEY = 16
DEFAULT_JA_MAX_READING_LEN = 16
DEFAULT_JA_MAX_SURFACE_LEN = 16

_JA_EXCLUDED_POS1 = frozenset({"空白", "補助記号", "記号"})
_JA_INFLECTED_POS1 = frozenset({"動詞", "形容詞", "助動詞"})
_JA_ALLOWED_INFLECTION_PREFIXES = (
    "終止形-一般",
    "連用形-一般",
    "連体形-一般",
)

ZH_SPOT_CHECKS: tuple[tuple[str, str], ...] = (
    ("xiaoming", "小明"),
    ("yongzhe", "勇者"),
    ("ni", "你"),
    ("zhongguo", "中国"),
    ("lv", "绿"),
    ("nv", "女"),
    ("lve", "略"),
    ("nve", "虐"),
)

JA_SPOT_CHECKS: tuple[tuple[str, str], ...] = (
    ("ゆうしゃ", "勇者"),
    ("さくら", "桜"),
    ("たろう", "太郎"),
    ("にほん", "日本"),
    ("とうきょう", "東京"),
    ("まほう", "魔法"),
    ("あい", "愛"),
    ("せんし", "戦士"),
    ("わたし", "私"),
    ("こーひー", "コーヒー"),
)


def _zstd_compress(data: bytes, level: int = DEFAULT_ZSTD_LEVEL) -> bytes:
    """Compress `data` into a single standard Zstd frame with content size."""
    try:
        from compression import zstd as std_zstd  # Python 3.14+ stdlib

        options = {
            std_zstd.CompressionParameter.compression_level: level,
            std_zstd.CompressionParameter.content_size_flag: 1,
        }
        return std_zstd.compress(data, options=options)
    except ImportError:
        pass

    try:
        import zstandard  # type: ignore[import-not-found]

        compressor = zstandard.ZstdCompressor(
            level=level,
            write_content_size=True,
        )
        return compressor.compress(data)
    except ImportError:
        pass

    zstd_exe = shutil.which("zstd")
    if zstd_exe is not None:
        args = [zstd_exe, f"-{level}", f"--stream-size={len(data)}", "--stdout", "-q"]
        if level > 19:
            args.insert(1, "--ultra")
        proc = subprocess.run(
            args,
            input=data,
            capture_output=True,
            check=True,
        )
        return proc.stdout

    raise RuntimeError(
        "No Zstd compressor available. Use Python 3.14+ (compression.zstd), "
        "install the `zstandard` package, or put `zstd` CLI on PATH."
    )


def _zstd_decompress(payload: bytes) -> bytes:
    """Decompress a single standard Zstd frame and reject trailing bytes."""
    try:
        from compression import zstd as std_zstd

        dec = std_zstd.ZstdDecompressor()
        out = dec.decompress(payload)
        if not dec.eof:
            raise ValueError("Truncated Zstd frame (EOF not reached).")
        if dec.unused_data:
            raise ValueError(
                f"Expected a single Zstd frame, found {len(dec.unused_data)} trailing bytes."
            )
        return out
    except ImportError:
        pass

    try:
        import zstandard  # type: ignore[import-not-found]

        dec = zstandard.ZstdDecompressor()
        return dec.decompress(payload)
    except ImportError:
        pass

    zstd_exe = shutil.which("zstd")
    if zstd_exe is not None:
        proc = subprocess.run(
            [zstd_exe, "-d", "--stdout", "-q"],
            input=payload,
            capture_output=True,
            check=True,
        )
        return proc.stdout

    raise RuntimeError("No Zstd decompressor available.")


def encode_hime(
    language_id: int,
    entries: dict[str, list[str]],
    *,
    zstd_level: int = DEFAULT_ZSTD_LEVEL,
) -> tuple[bytes, int, int, int]:
    """Serialize `entries` into `.hime` format.

    Returns `(blob, entry_count, candidate_count, uncompressed_bytes)`.
    """
    sorted_items: list[tuple[bytes, list[str]]] = []
    for key, cands in entries.items():
        if not key or not cands:
            continue
        key_bytes = key.encode("utf-8")
        if len(key_bytes) > 0xFFFF:
            raise ValueError(f"Key exceeds uint16 UTF-8 length: {key!r}")
        deduped: list[str] = []
        seen: set[str] = set()
        for cand in cands:
            if not cand or cand in seen:
                continue
            seen.add(cand)
            deduped.append(cand)
            if len(deduped) >= MAX_CANDIDATES_PER_KEY:
                break
        if deduped:
            sorted_items.append((key_bytes, deduped))

    # Python `bytes` compares strictly lexicographically by unsigned byte value (0..255).
    sorted_items.sort(key=lambda item: item[0])

    raw = bytearray()
    total_candidates = 0
    prev_key: bytes | None = None
    for key_bytes, cands in sorted_items:
        if prev_key is not None and not (prev_key < key_bytes):
            raise ValueError(f"Duplicate or unsorted UTF-8 key: {key_bytes!r}")
        prev_key = key_bytes

        raw += U16_STRUCT.pack(len(key_bytes))
        raw += key_bytes
        raw += U16_STRUCT.pack(len(cands))
        for cand in cands:
            cand_bytes = cand.encode("utf-8")
            if not cand_bytes or len(cand_bytes) > 0xFFFF:
                raise ValueError(f"Invalid candidate UTF-8 length: {cand!r}")
            raw += U16_STRUCT.pack(len(cand_bytes))
            raw += cand_bytes
        total_candidates += len(cands)

    uncompressed_bytes = len(raw)
    if uncompressed_bytes > 0xFFFFFFFF:
        raise ValueError(f"Uncompressed payload exceeds uint32: {uncompressed_bytes}")

    payload = _zstd_compress(bytes(raw), level=zstd_level)
    header = HEADER_STRUCT.pack(
        MAGIC,
        FORMAT_VERSION,
        language_id,
        len(sorted_items),
        uncompressed_bytes,
    )
    return header + payload, len(sorted_items), total_candidates, uncompressed_bytes


def normalize_pinyin_syllable(token: str) -> str:
    """Normalize a single pinyin token to lowercase ASCII `[a-z]+`."""
    s = unicodedata.normalize("NFC", token.strip().lower())
    s = s.replace("u:", "v").translate(_PINYIN_CHAR_MAP)
    s = re.sub(r"[\s'’0-9\-]+", "", s)
    return s


def build_zh_pinyin_entries(
    rawdict_path: Path,
    *,
    max_words: int | None = None,
) -> tuple[dict[str, list[str]], dict[str, int]]:
    """Parse AOSP PinyinIME `rawdict_utf16_65105_freq.txt` into key -> candidates."""
    single_records: list[tuple[str, float, int, list[str]]] = []
    word_records: list[tuple[str, float, int, list[str]]] = []

    with rawdict_path.open("r", encoding="utf-16") as fh:
        for line_no, raw_line in enumerate(fh, 1):
            line = raw_line.strip()
            if not line:
                continue
            parts = line.split()
            if len(parts) < 4:
                raise ValueError(
                    f"{rawdict_path}:{line_no}: expected >= 4 columns, got {len(parts)}"
                )
            word = unicodedata.normalize("NFC", parts[0])
            freq = float(parts[1])
            # AOSP flag: 0 = GB2312 common simplified set, 1 = GBK extended set.
            gb_flag = int(parts[2])
            syllables = [normalize_pinyin_syllable(tok) for tok in parts[3:]]
            if not word or not syllables or any(not _ASCII_LOWER_RE.match(s) for s in syllables):
                continue
            rec = (word, freq, gb_flag, syllables)
            if len(word) == 1:
                single_records.append(rec)
            else:
                word_records.append(rec)

    if max_words is not None and len(word_records) > max_words:
        word_records.sort(key=lambda r: (r[2], -r[1], r[0]))
        word_records = word_records[:max_words]

    # key -> word -> (gb_flag, -freq, word)
    # Sorting by (gb_flag, -freq) keeps common GB2312 simplified candidates
    # ahead of traditional/radical GBK-only entries within the top-24 cap,
    # while ordering strictly by descending frequency inside each set.
    buckets: dict[str, dict[str, tuple[int, float, str]]] = collections.defaultdict(dict)

    def _insert(key: str, word: str, freq: float, gb_flag: int) -> None:
        score = (gb_flag, -freq, word)
        prev = buckets[key].get(word)
        if prev is None or score < prev:
            buckets[key][word] = score

    alias_count = 0
    for word, freq, gb_flag, syllables in single_records + word_records:
        key = "".join(syllables)
        _insert(key, word, freq, gb_flag)

        # AOSP encodes `lüe`/`nüe` as `lue`/`nue`; also emit `lve`/`nve` aliases
        # so users typing `v` for `ü` can look up `略`/`虐` and derived words.
        if any(s in ("lue", "nue") for s in syllables):
            alt_key = "".join(
                "lve" if s == "lue" else ("nve" if s == "nue" else s)
                for s in syllables
            )
            if alt_key != key:
                _insert(alt_key, word, freq, gb_flag)
                alias_count += 1

    entries: dict[str, list[str]] = {}
    for key, cand_map in buckets.items():
        ranked = sorted(cand_map.values())[:MAX_CANDIDATES_PER_KEY]
        entries[key] = [word for _, _, word in ranked]

    stats = {
        "source_single_chars": len(single_records),
        "source_words": len(word_records),
        "ue_to_ve_aliases": alias_count,
    }
    return entries, stats


def katakana_to_hiragana(text: str) -> str:
    """Convert fullwidth katakana (U+30A1..U+30F6) to NFC hiragana."""
    chars: list[str] = []
    for ch in text:
        cp = ord(ch)
        if 0x30A1 <= cp <= 0x30F6:
            chars.append(chr(cp - 0x60))
        else:
            chars.append(ch)
    return unicodedata.normalize("NFC", "".join(chars))


def is_valid_hiragana_key(text: str) -> bool:
    """Return True if `text` is non-empty NFC hiragana plus optional `ー`."""
    if not text:
        return False
    for ch in text:
        cp = ord(ch)
        if not (0x3041 <= cp <= 0x3096 or ch == "ー"):
            return False
    return True


def _is_kanji_char(ch: str) -> bool:
    cp = ord(ch)
    return (
        0x4E00 <= cp <= 0x9FFF
        or 0x3400 <= cp <= 0x4DBF
        or 0xF900 <= cp <= 0xFAFF
        or 0x20000 <= cp <= 0x2A6DF
        or ch == "々"
    )


def _has_kanji(text: str) -> bool:
    return any(_is_kanji_char(ch) for ch in text)


def _has_katakana(text: str) -> bool:
    return any(0x30A1 <= ord(ch) <= 0x30F6 for ch in text)


def _is_pure_katakana(text: str) -> bool:
    return bool(text) and all(
        0x30A1 <= ord(ch) <= 0x30F6 or ch in "ー・ヽヾ" for ch in text
    )


def _is_pure_hiragana(text: str) -> bool:
    return bool(text) and all(
        0x3041 <= ord(ch) <= 0x3096 or ch in "ーゝゞ" for ch in text
    )


def _is_valid_ja_surface(text: str) -> bool:
    if not text or "\\u" in text or "\\U" in text:
        return False
    has_japanese_script = False
    for ch in text:
        cp = ord(ch)
        if cp < 0x20 or ch.isspace():
            return False
        if (
            0x3041 <= cp <= 0x3096
            or 0x30A1 <= cp <= 0x30F6
            or _is_kanji_char(ch)
            or ch == "ー"
        ):
            has_japanese_script = True
    return has_japanese_script


def build_ja_kana_entries(
    sudachi_small_csv: Path,
    mozc_single_kanji_tsv: Path,
    *,
    max_cost_general: int = DEFAULT_JA_MAX_COST_GENERAL,
    max_cost_proper: int = DEFAULT_JA_MAX_COST_PROPER,
    max_cost_inflected: int = DEFAULT_JA_MAX_COST_INFLECTED,
    max_mozc_per_key: int = DEFAULT_JA_MAX_MOZC_PER_KEY,
    max_reading_len: int = DEFAULT_JA_MAX_READING_LEN,
    max_surface_len: int = DEFAULT_JA_MAX_SURFACE_LEN,
) -> tuple[dict[str, list[str]], dict[str, int]]:
    """Build Japanese hiragana -> candidate entries from SudachiDict + Mozc single_kanji."""
    # key -> surface -> (tier, cost_or_rank, len(surface), surface)
    # Tiers preserve strong kanji-first ranking in a Kana->Kanji IME, because
    # morphological tokenizers assign artificially lower costs to katakana forms.
    #   0: canonical kanji word without katakana (SudachiDict)
    #   1: non-canonical kanji word without katakana (e.g. inflected stem / alt kanji)
    #   2: mixed kanji + katakana word (e.g. ハナ子, ゴミ箱)
    #   3: canonical mixed katakana + hiragana lemma (e.g. サボる, メモる)
    #   4: single kanji fallback from Mozc single_kanji.tsv (ordered by Mozc rank)
    #   5: pure katakana word / loanword (e.g. ゲーム, コーヒー, サクラ)
    #   6: non-trivial pure hiragana surface (surface != reading)
    buckets: dict[str, dict[str, tuple[int, int, int, str]]] = collections.defaultdict(
        dict
    )

    def _insert(key: str, surface: str, tier: int, cost_or_rank: int) -> None:
        score = (tier, cost_or_rank, len(surface), surface)
        prev = buckets[key].get(surface)
        if prev is None or score < prev:
            buckets[key][surface] = score

    sudachi_total = 0
    sudachi_accepted = 0
    with sudachi_small_csv.open("r", encoding="utf-8", newline="") as fh:
        reader = csv.reader(fh)
        header = next(reader, None)
        if not header:
            raise ValueError(f"Empty SudachiDict CSV: {sudachi_small_csv}")

        # Support both V1 (with header row `IndexForm,LeftId,...`) and V0 headerless CSV.
        has_v1_header = header[0] == "IndexForm" and "ReadingForm" in header
        if has_v1_header:
            idx_index = header.index("IndexForm")
            idx_left = header.index("LeftId")
            idx_right = header.index("RightId")
            idx_cost = header.index("Cost")
            idx_head = header.index("Headword")
            idx_pos1 = header.index("POS1")
            idx_pos2 = header.index("POS2")
            idx_pos5 = header.index("POS5")
            idx_pos6 = header.index("POS6")
            idx_read = header.index("ReadingForm")
            idx_norm = header.index("NormalizedForm")
            row_iter = reader
        else:
            idx_index, idx_left, idx_right, idx_cost, idx_head = 0, 1, 2, 3, 4
            idx_pos1, idx_pos2, idx_pos5, idx_pos6 = 5, 6, 9, 10
            idx_read, idx_norm = 11, 12

            def _with_first():
                yield header
                yield from reader

            row_iter = _with_first()

        for row in row_iter:
            sudachi_total += 1
            left_id = int(row[idx_left])
            right_id = int(row[idx_right])
            # Skip Sudachi non-lookup / split-only entries (LeftId == -1, Cost == 0).
            if left_id < 0 or right_id < 0:
                continue

            pos1 = row[idx_pos1]
            if pos1 in _JA_EXCLUDED_POS1:
                continue

            pos5 = row[idx_pos5]
            if pos5.startswith("文語"):
                continue

            pos2 = row[idx_pos2]
            pos6 = row[idx_pos6]
            if pos1 in _JA_INFLECTED_POS1:
                if pos6 != "*" and not pos6.startswith(_JA_ALLOWED_INFLECTION_PREFIXES):
                    continue

            cost = int(row[idx_cost])
            if pos2 == "固有名詞":
                if cost > max_cost_proper:
                    continue
            elif pos1 in _JA_INFLECTED_POS1:
                if cost > max_cost_inflected:
                    continue
            else:
                if cost > max_cost_general:
                    continue

            raw_surface = row[idx_head] if row[idx_head] else row[idx_index]
            surface = unicodedata.normalize("NFC", raw_surface)
            if len(surface) > max_surface_len or not _is_valid_ja_surface(surface):
                continue

            reading = katakana_to_hiragana(row[idx_read])
            if len(reading) > max_reading_len or not is_valid_hiragana_key(reading):
                continue

            norm = row[idx_norm]
            is_canonical = norm == "" or norm.split(",", 1)[0] == surface

            if _has_kanji(surface):
                if _has_katakana(surface):
                    tier = 2
                elif is_canonical:
                    tier = 0
                else:
                    # Drop half-hiragana non-canonical common noun spellings like `世かい`.
                    if (
                        pos1 == "名詞"
                        and pos2 != "固有名詞"
                        and any(0x3041 <= ord(ch) <= 0x3096 for ch in surface)
                    ):
                        continue
                    tier = 1
            elif _is_pure_katakana(surface):
                tier = 5
            elif _is_pure_hiragana(surface):
                if surface == reading:
                    continue
                tier = 6
            else:
                # Keep canonical mixed kata+hira verbs/nouns (`サボる`, `メモる`),
                # reject non-canonical tokenizer variants (`カワイい`, `アリガタう`).
                if is_canonical and all(
                    0x3041 <= ord(ch) <= 0x3096
                    or 0x30A1 <= ord(ch) <= 0x30F6
                    or ch == "ー"
                    for ch in surface
                ):
                    tier = 3
                else:
                    continue

            _insert(reading, surface, tier, cost)
            sudachi_accepted += 1

    mozc_keys = 0
    mozc_added = 0
    with mozc_single_kanji_tsv.open("r", encoding="utf-8") as fh:
        for raw_line in fh:
            line = raw_line.rstrip("\r\n")
            if not line or line.startswith("#"):
                continue
            cols = line.split("\t")
            if len(cols) < 2:
                continue
            reading = unicodedata.normalize("NFC", cols[0])
            if len(reading) > max_reading_len or not is_valid_hiragana_key(reading):
                continue
            mozc_keys += 1
            bucket = buckets[reading]
            added_for_key = 0
            for rank, ch in enumerate(unicodedata.normalize("NFC", cols[1])):
                if added_for_key >= max_mozc_per_key:
                    break
                if ch.isspace() or unicodedata.category(ch)[0] in ("C", "M", "Z"):
                    continue
                if ch not in bucket:
                    bucket[ch] = (4, rank, 1, ch)
                    added_for_key += 1
                    mozc_added += 1

    entries: dict[str, list[str]] = {}
    for key, cand_map in buckets.items():
        ranked = sorted(cand_map.values())[:MAX_CANDIDATES_PER_KEY]
        if ranked:
            entries[key] = [surface for _, _, _, surface in ranked]

    stats = {
        "sudachi_total_rows": sudachi_total,
        "sudachi_accepted_rows": sudachi_accepted,
        "mozc_valid_keys": mozc_keys,
        "mozc_added_kanji": mozc_added,
    }
    return entries, stats


def verify_hime(
    path: Path,
    *,
    expected_lang: int,
    max_bytes: int,
    spot_checks: tuple[tuple[str, str], ...],
) -> dict[str, object]:
    """Validate `.hime` binary integrity, sorting, UTF-8 validity, and spot-checks."""
    blob = path.read_bytes()
    size = len(blob)
    if size < HEADER_STRUCT.size:
        raise AssertionError(f"{path}: file too small ({size} B)")
    if size > max_bytes:
        raise AssertionError(f"{path}: {size:,} B exceeds limit {max_bytes:,} B")

    magic, version, lang_id, entry_count, uncompressed_bytes = HEADER_STRUCT.unpack_from(
        blob, 0
    )
    if magic != MAGIC:
        raise AssertionError(f"{path}: bad magic {magic!r}")
    if version != FORMAT_VERSION:
        raise AssertionError(f"{path}: bad version {version}")
    if lang_id != expected_lang:
        raise AssertionError(
            f"{path}: languageId {lang_id} != expected {expected_lang}"
        )

    raw = _zstd_decompress(blob[HEADER_STRUCT.size :])
    if len(raw) != uncompressed_bytes:
        raise AssertionError(
            f"{path}: decompressed length {len(raw):,} != header {uncompressed_bytes:,}"
        )

    offset = 0
    prev_key: bytes | None = None
    total_cands = 0
    max_cand_seen = 0
    lookup: dict[str, list[str]] = {}
    spot_keys = {k for k, _ in spot_checks}

    for i in range(entry_count):
        if offset + 2 > len(raw):
            raise AssertionError(f"{path}: truncated keyLen at record {i}")
        (key_len,) = U16_STRUCT.unpack_from(raw, offset)
        offset += 2
        if key_len == 0 or offset + key_len > len(raw):
            raise AssertionError(f"{path}: invalid keyLen={key_len} at record {i}")
        key_bytes = raw[offset : offset + key_len]
        offset += key_len

        if prev_key is not None and not (prev_key < key_bytes):
            raise AssertionError(
                f"{path}: keys not strictly ascending unsigned UTF-8 at record {i}: "
                f"{prev_key!r} >= {key_bytes!r}"
            )
        prev_key = key_bytes

        key_str = key_bytes.decode("utf-8", errors="strict")
        if expected_lang == LANG_ZH_CN:
            if not _ASCII_LOWER_RE.match(key_str):
                raise AssertionError(f"{path}: invalid zh key {key_str!r}")
        elif expected_lang == LANG_JA:
            if unicodedata.normalize("NFC", key_str) != key_str or not is_valid_hiragana_key(
                key_str
            ):
                raise AssertionError(f"{path}: invalid ja key {key_str!r}")

        if offset + 2 > len(raw):
            raise AssertionError(f"{path}: truncated candCount at record {i}")
        (cand_count,) = U16_STRUCT.unpack_from(raw, offset)
        offset += 2
        if not (1 <= cand_count <= MAX_CANDIDATES_PER_KEY):
            raise AssertionError(
                f"{path}: candCount={cand_count} out of 1..{MAX_CANDIDATES_PER_KEY} for {key_str!r}"
            )
        if cand_count > max_cand_seen:
            max_cand_seen = cand_count

        cands: list[str] = []
        seen_cands: set[str] = set()
        for j in range(cand_count):
            if offset + 2 > len(raw):
                raise AssertionError(f"{path}: truncated textLen at record {i} cand {j}")
            (text_len,) = U16_STRUCT.unpack_from(raw, offset)
            offset += 2
            if text_len == 0 or offset + text_len > len(raw):
                raise AssertionError(
                    f"{path}: invalid textLen={text_len} at record {i} cand {j}"
                )
            text_str = raw[offset : offset + text_len].decode("utf-8", errors="strict")
            offset += text_len
            if text_str in seen_cands:
                raise AssertionError(
                    f"{path}: duplicate candidate {text_str!r} under key {key_str!r}"
                )
            seen_cands.add(text_str)
            cands.append(text_str)
        total_cands += cand_count
        if key_str in spot_keys:
            lookup[key_str] = cands

    if offset != len(raw):
        raise AssertionError(
            f"{path}: {len(raw) - offset} trailing bytes after {entry_count} records"
        )

    spot_results: list[tuple[str, str, int, list[str]]] = []
    for key, expected_cand in spot_checks:
        cands = lookup.get(key)
        if not cands or expected_cand not in cands:
            raise AssertionError(
                f"{path}: spot-check failed: {key!r} -> {expected_cand!r} not in {cands!r}"
            )
        spot_results.append((key, expected_cand, cands.index(expected_cand) + 1, cands[:8]))

    sha256 = hashlib.sha256(blob).hexdigest()
    return {
        "path": str(path),
        "bytes": size,
        "max_bytes": max_bytes,
        "entry_count": entry_count,
        "candidate_count": total_cands,
        "max_cand_per_key": max_cand_seen,
        "uncompressed_bytes": uncompressed_bytes,
        "sha256": sha256,
        "spot_checks": spot_results,
    }


def fetch_sources(src_dir: Path, sudachi_version: str) -> None:
    """Download canonical permissive upstream sources into `src_dir`."""
    src_dir.mkdir(parents=True, exist_ok=True)

    aosp_dir = src_dir / "aosp_pinyinime"
    if not (aosp_dir / "jni" / "data" / "rawdict_utf16_65105_freq.txt").is_file():
        print(f"[fetch] Cloning AOSP PinyinIME ({AOSP_PINYIN_REPO})...")
        if aosp_dir.exists():
            shutil.rmtree(aosp_dir)
        subprocess.run(
            [
                "git",
                "-c",
                "http.version=HTTP/1.1",
                "clone",
                "--depth",
                "1",
                "--branch",
                AOSP_PINYIN_BRANCH,
                AOSP_PINYIN_REPO,
                str(aosp_dir),
            ],
            check=True,
        )

    mozc_dir = src_dir / "mozc"
    if not (mozc_dir / MOZC_SINGLE_KANJI_REL).is_file():
        print(f"[fetch] Sparse-cloning google/mozc ({MOZC_SINGLE_KANJI_REL})...")
        if mozc_dir.exists():
            shutil.rmtree(mozc_dir)
        subprocess.run(
            [
                "git",
                "clone",
                "--depth",
                "1",
                "--filter=blob:none",
                "--sparse",
                MOZC_REPO,
                str(mozc_dir),
            ],
            check=True,
        )
        subprocess.run(
            [
                "git",
                "-C",
                str(mozc_dir),
                "sparse-checkout",
                "set",
                "src/data/single_kanji",
            ],
            check=True,
        )

    sudachi_csv = src_dir / "sudachi_csv" / "small_lex.csv"
    if not sudachi_csv.is_file():
        zip_path = src_dir / f"small_lex_{sudachi_version}.zip"
        fallback_zip = src_dir / "small_lex.zip"
        if fallback_zip.is_file() and zipfile.is_zipfile(fallback_zip):
            zip_path = fallback_zip
        elif not (zip_path.is_file() and zipfile.is_zipfile(zip_path)):
            urls = [
                SUDACHI_CDN_URL_TEMPLATE.format(version=sudachi_version),
                SUDACHI_S3_URL_TEMPLATE.format(version=sudachi_version),
            ]
            last_err: Exception | None = None
            for url in urls:
                try:
                    print(f"[fetch] Downloading SudachiDict small_lex from {url}...")
                    urllib.request.urlretrieve(url, zip_path)
                    last_err = None
                    break
                except Exception as exc:  # noqa: BLE001
                    last_err = exc
                    print(f"[fetch] Warning: {url} failed: {exc}", file=sys.stderr)
            if last_err is not None:
                raise RuntimeError(
                    f"Failed to download SudachiDict small_lex ({sudachi_version})"
                ) from last_err

        out_csv_dir = src_dir / "sudachi_csv"
        out_csv_dir.mkdir(parents=True, exist_ok=True)
        with zipfile.ZipFile(zip_path, "r") as zf:
            zf.extractall(out_csv_dir)


def _print_report(label: str, report: dict[str, object], extra: dict[str, int] | None = None) -> None:
    size = int(report["bytes"])  # type: ignore[arg-type]
    limit = int(report["max_bytes"])  # type: ignore[arg-type]
    raw = int(report["uncompressed_bytes"])  # type: ignore[arg-type]
    pct = 100.0 * size / limit
    ratio = 100.0 * size / raw if raw else 0.0
    print(f"\n=== {label} ===")
    print(f"  path:         {report['path']}")
    print(f"  size:         {size:,} B / {limit:,} B ({pct:.1f}% of budget)")
    print(f"  uncompressed: {raw:,} B (Zstd ratio: {ratio:.1f}%)")
    print(
        f"  entries:      {int(report['entry_count']):,} keys, "  # type: ignore[arg-type]
        f"{int(report['candidate_count']):,} candidates "  # type: ignore[arg-type]
        f"(max/key={report['max_cand_per_key']})"
    )
    print(f"  sha256:       {report['sha256']}")
    if extra:
        print(f"  source stats: {extra}")
    print("  spot-checks:")
    for key, expected, rank, preview in report["spot_checks"]:  # type: ignore[misc]
        print(f"    {key} -> {expected} (#{rank})  top={preview}")


def main(argv: list[str] | None = None) -> int:
    repo_root = Path(__file__).resolve().parent.parent
    default_src = Path(tempfile.gettempdir()) / "ime_src"
    default_out = repo_root / "src" / "Hypera.Input" / "Resources" / "ime"

    parser = argparse.ArgumentParser(
        description="Build and verify Hypera `.hime` offline CJK OSK dictionaries."
    )
    parser.add_argument(
        "--src-dir",
        type=Path,
        default=default_src,
        help=f"Directory containing upstream source checkouts/CSVs (default: {default_src})",
    )
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=default_out,
        help=f"Output directory for `.hime` binaries (default: {default_out})",
    )
    parser.add_argument(
        "--fetch",
        action="store_true",
        help="Download missing upstream sources into --src-dir before building.",
    )
    parser.add_argument(
        "--sudachi-version",
        default=SUDACHI_DEFAULT_VERSION,
        help=f"SudachiDict V1 raw release date tag (default: {SUDACHI_DEFAULT_VERSION})",
    )
    parser.add_argument(
        "--zstd-level",
        type=int,
        default=DEFAULT_ZSTD_LEVEL,
        help=f"Zstd compression level (default: {DEFAULT_ZSTD_LEVEL})",
    )
    parser.add_argument(
        "--zh-rawdict",
        type=Path,
        default=None,
        help="Override path to AOSP rawdict_utf16_65105_freq.txt",
    )
    parser.add_argument(
        "--zh-max-words",
        type=int,
        default=None,
        help="Optional cap on multi-character Chinese words (default: keep all 48,068).",
    )
    parser.add_argument(
        "--ja-sudachi-csv",
        type=Path,
        default=None,
        help="Override path to SudachiDict small_lex.csv",
    )
    parser.add_argument(
        "--ja-mozc-tsv",
        type=Path,
        default=None,
        help="Override path to Mozc single_kanji.tsv",
    )
    parser.add_argument(
        "--ja-max-cost-general",
        type=int,
        default=DEFAULT_JA_MAX_COST_GENERAL,
        help=f"Max SudachiDict cost for general words (default: {DEFAULT_JA_MAX_COST_GENERAL})",
    )
    parser.add_argument(
        "--ja-max-cost-proper",
        type=int,
        default=DEFAULT_JA_MAX_COST_PROPER,
        help=f"Max SudachiDict cost for proper nouns (default: {DEFAULT_JA_MAX_COST_PROPER})",
    )
    parser.add_argument(
        "--ja-max-cost-inflected",
        type=int,
        default=DEFAULT_JA_MAX_COST_INFLECTED,
        help=f"Max SudachiDict cost for verbs/adjectives/auxiliaries (default: {DEFAULT_JA_MAX_COST_INFLECTED})",
    )
    parser.add_argument(
        "--ja-max-mozc-per-key",
        type=int,
        default=DEFAULT_JA_MAX_MOZC_PER_KEY,
        help=f"Max supplemental Mozc single kanji added per key (default: {DEFAULT_JA_MAX_MOZC_PER_KEY})",
    )
    parser.add_argument(
        "--verify-only",
        action="store_true",
        help="Skip building; only validate existing `.hime` files in --out-dir.",
    )
    parser.add_argument(
        "--no-verify",
        action="store_true",
        help="Skip post-build verification.",
    )
    args = parser.parse_args(argv)

    zh_out = args.out_dir / "zh_pinyin.hime"
    ja_out = args.out_dir / "ja_kana.hime"

    zh_stats: dict[str, int] | None = None
    ja_stats: dict[str, int] | None = None

    if not args.verify_only:
        if args.fetch:
            fetch_sources(args.src_dir, args.sudachi_version)

        zh_rawdict = args.zh_rawdict or (
            args.src_dir / "aosp_pinyinime" / "jni" / "data" / "rawdict_utf16_65105_freq.txt"
        )
        ja_sudachi = args.ja_sudachi_csv or (
            args.src_dir / "sudachi_csv" / "small_lex.csv"
        )
        ja_mozc = args.ja_mozc_tsv or (args.src_dir / "mozc" / MOZC_SINGLE_KANJI_REL)

        for req_path in (zh_rawdict, ja_sudachi, ja_mozc):
            if not req_path.is_file():
                print(
                    f"ERROR: Missing required source file: {req_path}\n"
                    f"Pass --fetch to download canonical sources into {args.src_dir}.",
                    file=sys.stderr,
                )
                return 2

        args.out_dir.mkdir(parents=True, exist_ok=True)

        print(f"[build] Parsing Chinese Pinyin source: {zh_rawdict}")
        zh_entries, zh_stats = build_zh_pinyin_entries(
            zh_rawdict, max_words=args.zh_max_words
        )
        zh_blob, zh_n, zh_c, zh_raw = encode_hime(
            LANG_ZH_CN, zh_entries, zstd_level=args.zstd_level
        )
        zh_out.write_bytes(zh_blob)
        print(
            f"[build] Wrote {zh_out.name}: {len(zh_blob):,} B "
            f"(raw {zh_raw:,} B, {zh_n:,} keys, {zh_c:,} cands)"
        )

        print(
            f"[build] Parsing Japanese sources: {ja_sudachi} + {ja_mozc}"
        )
        ja_entries, ja_stats = build_ja_kana_entries(
            ja_sudachi,
            ja_mozc,
            max_cost_general=args.ja_max_cost_general,
            max_cost_proper=args.ja_max_cost_proper,
            max_cost_inflected=args.ja_max_cost_inflected,
            max_mozc_per_key=args.ja_max_mozc_per_key,
        )
        ja_blob, ja_n, ja_c, ja_raw = encode_hime(
            LANG_JA, ja_entries, zstd_level=args.zstd_level
        )
        ja_out.write_bytes(ja_blob)
        print(
            f"[build] Wrote {ja_out.name}: {len(ja_blob):,} B "
            f"(raw {ja_raw:,} B, {ja_n:,} keys, {ja_c:,} cands)"
        )

    if not args.no_verify:
        zh_report = verify_hime(
            zh_out,
            expected_lang=LANG_ZH_CN,
            max_bytes=MAX_ZH_BYTES,
            spot_checks=ZH_SPOT_CHECKS,
        )
        _print_report("zh_pinyin.hime (zh-CN)", zh_report, zh_stats)

        ja_report = verify_hime(
            ja_out,
            expected_lang=LANG_JA,
            max_bytes=MAX_JA_BYTES,
            spot_checks=JA_SPOT_CHECKS,
        )
        _print_report("ja_kana.hime (ja)", ja_report, ja_stats)

    print("\nALL CHECKS PASSED.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
