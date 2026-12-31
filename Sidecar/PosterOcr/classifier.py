"""Classify the main title using OCR boxes. Scores are heuristics, not probabilities."""

import math
import unicodedata
from dataclasses import dataclass
from importlib.resources import files


def dictionary_keys(name):
    path = files("opencc").joinpath("dictionary", name + ".txt")
    return {line.split("	", 1)[0] for line in path.read_text(encoding="utf-8-sig").splitlines()
            if "	" in line}


_st = dictionary_keys("STCharacters")
_ts = dictionary_keys("TSCharacters")
HANS = _st - _ts
HANT = _ts - _st
UNKNOWN = ("unknown", 0.0)


def language_hint(hint):
    value = hint.lower().replace("_", "-").split("-")[0]
    if value in {"zh", "yue", "zho", "chi", "cn", "zhcn", "zhtw", "zhhk"}:
        return "zh"
    return {"jpn": "ja", "kor": "ko", "eng": "en"}.get(value, value)


def char_type(char):
    cp = ord(char)
    if 0x3040 <= cp <= 0x30FF or 0x31F0 <= cp <= 0x31FF:
        return "ja"
    if 0x1100 <= cp <= 0x11FF or 0x3130 <= cp <= 0x318F or 0xAC00 <= cp <= 0xD7AF:
        return "ko"
    if 0x3400 <= cp <= 0x9FFF or 0x20000 <= cp <= 0x323AF or 0xF900 <= cp <= 0xFAFF:
        return "han"
    if not char.isalpha():
        return ""
    name = unicodedata.name(char, "")
    return next((script for script in ("latin", "cyrillic", "arabic", "devanagari", "thai", "hebrew", "greek")
                 if name.startswith(script.upper() + " ")), "other")


def classify_text(text, score, hint, *, cloud=False):
    # NFC preserves the printed Han glyph, while NFKC can merge some compatibility characters.
    text = unicodedata.normalize("NFC", text)
    letters = [char for char in text if char_type(char)]
    kinds = {char_type(char) for char in letters}
    if not letters or (len(letters) < 2 and hint != "zh"):
        return UNKNOWN

    ideographic = kinds & {"han", "ja", "ko"}
    if ideographic:
        if ideographic == {"han", "ja"} or ideographic == {"ja"}:
            return ("ja", score) if not kinds - {"han", "ja", "latin"} else UNKNOWN
        if ideographic in ({"ko", "han"}, {"ko"}):
            return ("ko", score) if not kinds - {"han", "ko", "latin"} else UNKNOWN
        if ideographic != {"han"} or kinds - {"han", "latin"} or hint in {"ja", "ko"}:
            return UNKNOWN
        # Bilingual titles (e.g. a large English title with a smaller Chinese title) are common.
        # If the Chinese line has at least two Han glyphs and distinguishing simplified/traditional
        # characters, prefer the Han script when deciding the poster language; a single Han glyph
        # in an otherwise Latin line is too weak and stays unknown.
        han = [char for char in letters if char_type(char) == "han"]
        if len(han) < 2:
            return UNKNOWN
        simp = set(han) & HANS
        trad = set(han) & HANT
        if bool(simp) == bool(trad):
            return UNKNOWN
        evidence = len(simp or trad)
        # An unlabelled Han-only line can also be a Japanese title. Don't promote it on a single glyph.
        if hint != "zh" and evidence < 2:
            return UNKNOWN
        strength = 0.91 if evidence == 1 else 0.98
        return ("zh-Hans" if simp else "zh-Hant", score * strength)

    if len(kinds) != 1:
        return UNKNOWN
    kind = kinds.pop()
    if kind == "other":
        return UNKNOWN
    # Local OCR identifies scripts. Exact Latin-script languages come from verified provider tags or Gemini.
    return kind, score if not cloud else min(score, 0.99)


@dataclass(frozen=True)
class Line:
    text: str
    score: float
    short_side: float
    long_side: float
    x: float
    y: float


def lines_from_ocr(result, width, height):
    if result.boxes is None or result.txts is None or result.scores is None:
        return []
    scale = min(width, height)
    lines = []
    for box, text, score in zip(result.boxes, result.txts, result.scores):
        a = (math.dist(box[0], box[1]) + math.dist(box[2], box[3])) / (2 * scale)
        b = (math.dist(box[1], box[2]) + math.dist(box[3], box[0])) / (2 * scale)
        x = sum(point[0] for point in box) / (4 * width)
        y = sum(point[1] for point in box) / (4 * height)
        lines.append(Line(text.strip(), float(score), min(a, b), max(a, b), x, y))
    return lines


def prominence(line):
    # Typography dominates. Center and width help separate title text from equally sized badges.
    location = 0.72 if line.y < 0.10 or line.y > 0.94 or abs(line.x - 0.5) > 0.39 else 1.0
    return line.short_side * (min(0.95, line.long_side) ** 0.35) * location


TITLE_MIN_SHORT_SIDE = 0.026
TITLE_MIN_LONG_SIDE = 0.075
# A translated Chinese title may be noticeably smaller than a large foreign-language title.
# Keep a visible Han line near the primary title as a title candidate so the Han script wins.
SECONDARY_HAN_MIN_LONG_SIDE = 0.055
SECONDARY_HAN_HEIGHT_RATIO = 0.40
SECONDARY_HAN_PROMINENCE_RATIO = 0.32
SECONDARY_HAN_MAX_Y_DISTANCE = 0.20


def has_han(text):
    return any(char_type(char) == "han" for char in text)


def title_lines(lines):
    large = sorted((line for line in lines if line.short_side >= TITLE_MIN_SHORT_SIDE and
                    line.long_side >= TITLE_MIN_LONG_SIDE),
                   key=prominence, reverse=True)
    if not large:
        return []
    primary = large[0]
    best = prominence(primary)
    # Keep geometrically comparable lines. Smaller subtitles, credits and corner marks are ignored.
    selected = [line for line in large if prominence(line) >= best * 0.64 and
                line.short_side >= primary.short_side * 0.67]

    selected_ids = {id(line) for line in selected}
    for line in lines:
        if id(line) in selected_ids or not has_han(line.text):
            continue
        if line.short_side < max(TITLE_MIN_SHORT_SIDE, primary.short_side * SECONDARY_HAN_HEIGHT_RATIO):
            continue
        if line.long_side < SECONDARY_HAN_MIN_LONG_SIDE:
            continue
        if prominence(line) < best * SECONDARY_HAN_PROMINENCE_RATIO:
            continue
        if abs(line.y - primary.y) > SECONDARY_HAN_MAX_Y_DISTANCE:
            continue
        selected.append(line)
    return selected


def extract_title_text(lines, max_length=160):
    # 返回 OCR 读到的标题原文（即使置信度低于阈值），供插件与 NFO 简体片名比对。
    text = " ".join(line.text.strip() for line in title_lines(lines) if line.text.strip())
    return text[:max_length]


def classify_lines(lines, hint, text_confidence):
    hint = language_hint(hint)
    title = title_lines(lines)
    if not title:
        # No OCR result may also mean unreadable art lettering. Only a textless source tag lets
        # an empty detection become a weak, optional signal. An actual detection vetoes it.
        return ("textless", 0.83) if not lines and hint in {"", "und", "zxx", "xx", "null"} else UNKNOWN

    if any(line.score < text_confidence or len(line.text) > 96 for line in title):
        return UNKNOWN
    if any(not any(char_type(char) for char in line.text) for line in title):
        return UNKNOWN

    results = [classify_text(line.text, line.score, hint) for line in title]
    scripts = {kind for kind, _ in results} - {"unknown"}
    if len(scripts) > 1:
        han_scripts = scripts & {"zh-Hans", "zh-Hant"}
        # Large foreign title + smaller visible Simplified/Traditional Chinese title:
        # prefer the Han script when all Han lines agree, while conflicting Han scripts stay unknown.
        if len(han_scripts) == 1:
            han_lines = [line for line, (kind, _) in zip(title, results) if kind in han_scripts]
            return classify_text(" ".join(line.text for line in han_lines),
                                 min(line.score for line in han_lines), hint)
        return UNKNOWN
    # Individual short lines can contain only shared glyphs. Combine lines so any opposing
    # script or kana still vetoes a Chinese decision.
    return classify_text(" ".join(line.text for line in title), min(line.score for line in title), hint)
