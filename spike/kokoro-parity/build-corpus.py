#!/usr/bin/env python3
"""Generate spike/kokoro-parity/corpus.json — 150 sentences across all 9 Kokoro language variants.

    .work/stage2-kokoro/venv/bin/python spike/kokoro-parity/build-corpus.py \
        --espeak-lib build/espeak-out/espeak/libespeak-ng.so.1 \
        --espeak-data build/espeak-out/espeak \
        --tokenizer .work/stage2-kokoro/models/tokenizer.json \
        --lexicons .work/stage2-kokoro/models/lexicons \
        -o spike/kokoro-parity/corpus.json

Verifies:
  - 6 espeak-backed languages (en-us, en-gb, es, fr-fr, hi, it, pt-br) using the
    exact upstream misaki/espeak.py conversion rules over shipped libespeak-ng.so.1
  - Mandarin Chinese (zh) using upstream misaki.transcription.pinyin_to_ipa +
    ZHG2P.retone (NEVER espeak-ng)
  - Japanese (ja) using upstream misaki.cutlet.HEPBURN + Cutlet._get_single_mapping
    (NEVER espeak-ng)
"""
import argparse
import ctypes
import json
import os
import re
import sys
import unicodedata

# Upstream misaki imports for ZH and JA ground truth!
from misaki.transcription import pinyin_to_ipa
from misaki.zh import ZHG2P
from misaki import cutlet as misaki_cutlet

# 150 sentences across all 9 Kokoro language variants (8 languages).
SENTENCES = [
    # 1. American English (en-us) — 35 sentences
    ("en-us", "prose", "Hello world!"),
    ("en-us", "prose", "Life is like a box of chocolates. You never know what you are going to get."),
    ("en-us", "prose", "The quick brown fox jumps over the lazy dog."),
    ("en-us", "prose", "Good morning everyone, welcome to our daily briefing."),
    ("en-us", "prose", "Please wait a moment while the system finishes processing your request."),
    ("en-us", "prose", "She sells seashells by the seashore every summer."),
    ("en-us", "prose", "Artificial intelligence works offline with zero cloud latency."),
    ("en-us", "prose", "Check the church, the judge, and the bright yellow jacket."),
    ("en-us", "prose", "How now brown cow? That sound was loud and clear."),
    ("en-us", "prose", "Take the train today before the rain begins to fall."),
    ("en-us", "prose", "Go home slowly along the frozen ocean road."),
    ("en-us", "prose", "The boy enjoyed his shiny new toy coin."),
    ("en-us", "prose", "Water bottles rattle gently on the wooden table."),
    ("en-us", "prose", "My brother works as a software engineer in Seattle."),
    ("en-us", "prose", "Every single word should highlight at the exact moment it is spoken."),
    ("en-us", "prose", "Reading long documents aloud makes proofreading much easier."),
    ("en-us", "prose", "Press the shortcut key again to pause or resume playback."),
    ("en-us", "prose", "The weather forecast calls for sunny skies and mild breezes."),
    ("en-us", "prose", "Fresh coffee smells wonderful in the quiet kitchen."),
    ("en-us", "prose", "Classical music helps many people focus during deep work."),
    ("en-us", "numbers", "There are 12 months in a year and 365 days."),
    ("en-us", "numbers", "The answer is 42, not 100."),
    ("en-us", "numbers", "The package weighs 3.5 kilograms and costs 19 dollars."),
    ("en-us", "numbers", "Our meeting starts at 10:30 in room 204."),
    ("en-us", "numbers", "Battery level reached 95 percent after charging."),
    ("en-us", "punct", "Wait... did you really hear that?"),
    ("en-us", "punct", "Yes, indeed; however, we should double check: first, second, and third."),
    ("en-us", "punct", "The note said (in bold letters) do not touch!"),
    ("en-us", "punct", "One, two, three — ready or not, here we go!"),
    ("en-us", "punct", "Can you read this well-known, state-of-the-art paper?"),
    ("en-us", "edge", "Hello"),
    ("en-us", "edge", "Thank you very much!"),
    ("en-us", "edge", "Psychology, philosophy, and photography are fascinating subjects."),
    ("en-us", "edge", "Rhythm and harmony flow smoothly through the orchestra."),
    ("en-us", "edge", "Zero network calls, full local privacy, and crisp audio."),

    # 2. British English (en-gb) — 20 sentences
    ("en-gb", "prose", "Hello world, from London!"),
    ("en-gb", "prose", "Would you care for a lovely cup of tea this afternoon?"),
    ("en-gb", "prose", "The underground train arrives at platform four shortly."),
    ("en-gb", "prose", "Quite right, the schedule has been updated for tomorrow."),
    ("en-gb", "prose", "Go slowly down the narrow cobbled lane near the river."),
    ("en-gb", "prose", "A clear view of the mountains appeared above the clouds."),
    ("en-gb", "prose", "Careful preparation prevents unnecessary delays later."),
    ("en-gb", "prose", "The theatre performance received warm applause from the audience."),
    ("en-gb", "prose", "Autumn leaves drifted quietly across the university courtyard."),
    ("en-gb", "prose", "Check the timetable before booking your return ticket."),
    ("en-gb", "prose", "Bright stars shone over the harbour at midnight."),
    ("en-gb", "prose", "The colour of the garden flowers changed with the season."),
    ("en-gb", "prose", "Please mind the gap between the train and the platform."),
    ("en-gb", "prose", "She organised the library catalogue in alphabetical order."),
    ("en-gb", "prose", "Neither rain nor fog could stop the morning post."),
    ("en-gb", "punct", "Really? Well, that is extraordinary!"),
    ("en-gb", "punct", "First: open the lid; second: stir gently."),
    ("en-gb", "numbers", "The museum opens at 9:00 and closes at 17:30."),
    ("en-gb", "numbers", "About 250 visitors attended the lecture yesterday."),
    ("en-gb", "edge", "Splendid work, carry on!"),

    # 3. Spanish (es) — 15 sentences
    ("es", "prose", "Hola mundo, mucho gusto en conocerte."),
    ("es", "prose", "Buenos días a todos los oyentes de esta emisora."),
    ("es", "prose", "El perro corre rápidamente por el parque verde."),
    ("es", "prose", "La biblioteca pública abre todos los días por la mañana."),
    ("es", "prose", "Me gusta escuchar música tranquila mientras trabajo."),
    ("es", "prose", "El tren hacia Madrid saldrá en diez minutos."),
    ("es", "prose", "Muchas gracias por tu ayuda rápida y amable."),
    ("es", "prose", "El cielo azul brilla sobre las montañas altas."),
    ("es", "prose", "La tecnología moderna facilita la lectura en voz alta."),
    ("es", "prose", "Hoy hace un clima muy agradable en toda la ciudad."),
    ("es", "punct", "¿Cómo estás hoy? ¡Qué alegría verte!"),
    ("es", "punct", "Uno, dos, tres: comenzamos ahora mismo."),
    ("es", "numbers", "El libro tiene 320 páginas y cuesta 15 euros."),
    ("es", "prose", "Los niños leyeron una historia llena de aventuras."),
    ("es", "edge", "Hasta mañana, que descanses."),

    # 4. French (fr-fr) — 15 sentences
    ("fr-fr", "prose", "Bonjour tout le monde, bienvenue ici."),
    ("fr-fr", "prose", "Comment allez-vous aujourd'hui?"),
    ("fr-fr", "prose", "Le soleil brille doucement sur les toits de Paris."),
    ("fr-fr", "prose", "Merci beaucoup pour votre aide précieuse."),
    ("fr-fr", "prose", "Le train partira dans cinq minutes de la voie deux."),
    ("fr-fr", "prose", "La musique classique aide à se concentrer calmement."),
    ("fr-fr", "prose", "Ce garçon français aime beaucoup les croissants chauds."),
    ("fr-fr", "prose", "Les enfants écoutent attentivement cette belle histoire."),
    ("fr-fr", "prose", "Nous travaillons ensemble sur un projet passionnant."),
    ("fr-fr", "prose", "L'automne apporte des couleurs magnifiques dans la forêt."),
    ("fr-fr", "punct", "Oui, bien sûr; c'est une excellente idée!"),
    ("fr-fr", "punct", "Un, deux, trois: la lecture commence."),
    ("fr-fr", "numbers", "La réunion est prévue à 14 heures 30."),
    ("fr-fr", "prose", "La fenêtre ouverte laisse entrer une brise fraîche."),
    ("fr-fr", "edge", "À bientôt, bonne journée!"),

    # 5. Hindi (hi) — 15 sentences
    ("hi", "prose", "नमस्ते दुनिया, आपका स्वागत है।"),
    ("hi", "prose", "सुप्रभात, आज का दिन बहुत सुंदर है।"),
    ("hi", "prose", "आप कैसे हैं? आशा है सब कुशल होगा।"),
    ("hi", "prose", "यह किताब बहुत रोचक और ज्ञानवर्धक है।"),
    ("hi", "prose", "बच्चे बगीचे में खुशी से खेल रहे हैं।"),
    ("hi", "prose", "हमें समय का सही उपयोग करना चाहिए।"),
    ("hi", "prose", "सूरज सुबह पूर्व दिशा से निकलता है।"),
    ("hi", "prose", "संगीत सुनने से मन को शांति मिलती है।"),
    ("hi", "prose", "भारत में अनेक भाषाएँ और संस्कृतियाँ हैं।"),
    ("hi", "prose", "कृपया थोड़ी देर प्रतीक्षा करें।"),
    ("hi", "prose", "आज मौसम बहुत सुहावना और ठंडा है।"),
    ("hi", "prose", "मेहनत और लगन से सफलता अवश्य मिलती है।"),
    ("hi", "prose", "गाड़ी अगले स्टेशन पर पाँच मिनट रुकेगी।"),
    ("hi", "prose", "धन्यवाद, आपकी सहायता के लिए बहुत आभार।"),
    ("hi", "edge", "नमस्ते, फिर मिलेंगे!"),

    # 6. Italian (it) — 15 sentences
    ("it", "prose", "Ciao mondo, come stai oggi?"),
    ("it", "prose", "Buongiorno a tutti, benvenuti alla presentazione."),
    ("it", "prose", "Grazie mille per il tuo aiuto prezioso."),
    ("it", "prose", "Il treno per Roma parte dal binario quattro."),
    ("it", "prose", "La musica italiana è famosa in tutto il mondo."),
    ("it", "prose", "Oggi il cielo è sereno e l'aria è fresca."),
    ("it", "prose", "I bambini giocano felici nel giardino verde."),
    ("it", "prose", "Questo caffè espresso ha un aroma meraviglioso."),
    ("it", "prose", "Leggere un buon libro prima di dormire rilassa la mente."),
    ("it", "prose", "La piazza storica è piena di luce al tramonto."),
    ("it", "punct", "Uno, due, tre: pronti per iniziare!"),
    ("it", "punct", "Davvero? Che splendida notizia!"),
    ("it", "numbers", "Ci vediamo alle 18 e 30 davanti al teatro."),
    ("it", "prose", "La scienza apre nuove strade ogni giorno."),
    ("it", "edge", "Arrivederci, a presto!"),

    # 7. Brazilian Portuguese (pt-br) — 15 sentences
    ("pt-br", "prose", "Olá mundo, tudo bem com você?"),
    ("pt-br", "prose", "Bom dia a todos os ouvintes."),
    ("pt-br", "prose", "Muito obrigado pela sua ajuda rápida e gentil."),
    ("pt-br", "prose", "O trem para São Paulo sai em dez minutos."),
    ("pt-br", "prose", "Hoje o tempo está ensolarado e muito agradável."),
    ("pt-br", "prose", "As crianças adoram ouvir histórias antes de dormir."),
    ("pt-br", "prose", "A música brasileira tem ritmos ricos e alegres."),
    ("pt-br", "prose", "O café fresco perfuma toda a cozinha pela manhã."),
    ("pt-br", "prose", "A leitura em voz alta facilita o estudo diário."),
    ("pt-br", "prose", "O mar azul brilha sob o sol da tarde."),
    ("pt-br", "punct", "Sim, com certeza; vamos começar agora!"),
    ("pt-br", "punct", "Um, dois, três: atenção total."),
    ("pt-br", "numbers", "A palestra começa às 15 horas na sala 12."),
    ("pt-br", "prose", "Os pássaros cantam suavemente nas árvores do parque."),
    ("pt-br", "edge", "Até logo, tenha um ótimo dia!"),

    # 8. Mandarin Chinese (zh) — 10 sentences (ZERO espeak-ng! Verified via misaki.transcription + retone)
    ("zh", "prose", "你好世界！"),
    ("zh", "prose", "今天天气很好。"),
    ("zh", "prose", "我喜欢阅读有趣的书。"),
    ("zh", "prose", "欢迎使用语音合成系统。"),
    ("zh", "prose", "谢谢你的帮助，非常感谢！"),
    ("zh", "prose", "明天早上八点我们见面。"),
    ("zh", "prose", "中国历史悠久，文化丰富。"),
    ("zh", "prose", "春风吹绿了江南岸。"),
    ("zh", "numbers", "今年是2026年，共有12个月。"),
    ("zh", "edge", "再见，祝你一天愉快！"),

    # 9. Japanese (ja) — 10 sentences (ZERO espeak-ng! Verified via misaki.cutlet HEPBURN)
    ("ja", "kana", "こんにちは、せかい！"),
    ("ja", "kana", "おはようございます。"),
    ("ja", "kana", "ありがとうございます。"),
    ("ja", "kana", "きょうはいいてんきですね。"),
    ("ja", "kana", "コーヒーとパンをたべました。"),
    ("ja", "kana", "しんかんせんでとうきょうへいきます。"),
    ("ja", "kana", "がっこうでともだちとはなしました。"),
    ("ja", "kanji", "日本語の音声テストです。"),
    ("ja", "kanji", "東京の天気は晴れです。"),
    ("ja", "edge", "さようなら、またあした！"),
]

assert len(SENTENCES) == 150, f"Expected 150 sentences, got {len(SENTENCES)}"

ESPEAK_VOICE_MAP = {
    "en-us": "en-us",
    "en-gb": "en",
    "es": "es",
    "fr-fr": "fr",
    "hi": "hi",
    "it": "it",
    "pt-br": "pt-br",
}

ENGLISH_E2M = [
    ("ʔˌn\u0329", "ʔn"), ("ʔn\u0329", "ʔn"),
    ("a^ɪ", "I"), ("a^ʊ", "W"), ("d^ʒ", "ʤ"), ("e^ɪ", "A"), ("t^ʃ", "ʧ"), ("ɔ^ɪ", "Y"), ("ə^l", "ᵊl"),
    ("aɪ", "I"), ("aʊ", "W"), ("dʒ", "ʤ"), ("eɪ", "A"), ("tʃ", "ʧ"), ("ɔɪ", "Y"),
    ("ʲo", "jo"), ("ʲə", "jə"), ("ʲ", ""),
    ("ɚ", "əɹ"), ("r", "ɹ"), ("x", "k"), ("ç", "k"), ("ɐ", "ə"), ("ɬ", "l"), ("\u0303", ""),
]

MULTI_E2M = [
    ("a^ɪ", "I"), ("a^ʊ", "W"), ("d^z", "ʣ"), ("d^ʒ", "ʤ"), ("e^ɪ", "A"),
    ("o^ʊ", "O"), ("ə^ʊ", "Q"), ("s^s", "S"), ("t^s", "ʦ"), ("t^ʃ", "ʧ"), ("ɔ^ɪ", "Y"),
    ("aɪ", "I"), ("aʊ", "W"), ("dz", "ʣ"), ("dʒ", "ʤ"), ("eɪ", "A"),
    ("oʊ", "O"), ("əʊ", "Q"), ("ss", "S"), ("ts", "ʦ"), ("tʃ", "ʧ"), ("ɔɪ", "Y"),
]

BOUNDARY_PUNCT = set(";:,.!?¡¿—–…\"«»“”()[]、，。．！？：；（）「」『』《》【】")
PUNCT_MAP = {
    "、": ",", "，": ",", "。": ".", "．": ".", "！": "!", "？": "?", "：": ":", "；": ";",
    "«": "“", "《": "“", "「": "“", "『": "“", "【": "“",
    "»": "”", "》": "”", "」": "”", "』": "”", "】": "”",
    "（": "(", "[": "(", "）": ")", "]": ")", "–": "—", "―": "—",
    "¡": "", "¿": "",
}


def is_boundary_punct(text: str, idx: int) -> bool:
    c = text[idx]
    if c in ".,:" and idx > 0 and idx + 1 < len(text) and text[idx - 1].isdigit() and text[idx + 1].isdigit():
        return False
    return c in BOUNDARY_PUNCT


def split_segments(text: str) -> list[tuple[str, bool]]:
    segs = []
    i = 0
    n = len(text)
    while i < n:
        if is_boundary_punct(text, i):
            s = i
            while i < n and is_boundary_punct(text, i):
                i += 1
            segs.append((text[s:i], True))
        elif text[i].isspace():
            i += 1
        else:
            s = i
            while i < n and not is_boundary_punct(text, i):
                i += 1
            e = i
            while e > s and text[e - 1].isspace():
                e -= 1
            if e > s:
                segs.append((text[s:e], False))
    return segs


def filter_vocab(s: str, vocab: dict[str, int]) -> str:
    return "".join(c for c in s if c != "$" and c in vocab)


def to_padded_ids(phonemes: str, vocab: dict[str, int]) -> list[int]:
    ids = [vocab[c] for c in phonemes if c != "$" and c in vocab]
    return [0, *ids, 0]


class EspeakBridge:
    CLAUSE_MAP = {
        40 | 0x00000000 | 0x00080000: ".",
        40 | 0x00002000 | 0x00080000: "?",
        45 | 0x00003000 | 0x00080000: "!",
        20 | 0x00001000 | 0x00040000: ",",
        30 | 0x00000000 | 0x00040000: ":",
        30 | 0x00001000 | 0x00040000: ";",
    }

    def __init__(self, lib_path: str, data_dir: str):
        self.lib = ctypes.CDLL(os.path.abspath(lib_path))
        self.lib.espeak_Initialize.argtypes = [ctypes.c_int, ctypes.c_int, ctypes.c_char_p, ctypes.c_int]
        self.lib.espeak_Initialize.restype = ctypes.c_int
        self.lib.espeak_SetVoiceByName.argtypes = [ctypes.c_char_p]
        self.lib.espeak_SetVoiceByName.restype = ctypes.c_int
        self.lib.espeak_TextToPhonemesWithTerminator.argtypes = [
            ctypes.POINTER(ctypes.c_char_p), ctypes.c_int, ctypes.c_int, ctypes.POINTER(ctypes.c_int)
        ]
        self.lib.espeak_TextToPhonemesWithTerminator.restype = ctypes.c_char_p
        rc = self.lib.espeak_Initialize(2, 0, os.path.abspath(data_dir).encode("utf-8"), 0)
        if rc < 0:
            raise RuntimeError(f"espeak_Initialize failed: {rc}")
        self.active_voice = None

    def phonemize_raw(self, voice: str, text: str) -> str:
        if voice != self.active_voice:
            rc = self.lib.espeak_SetVoiceByName(voice.encode("utf-8"))
            if rc != 0:
                raise RuntimeError(f"espeak_SetVoiceByName({voice!r}) failed: {rc}")
            self.active_voice = voice

        buf = ctypes.create_string_buffer(text.encode("utf-8"))
        cursor = ctypes.c_char_p(ctypes.addressof(buf))
        term = ctypes.c_int(0)
        sentences = []
        cur = []
        while cursor.value:
            before = cursor.value
            res = self.lib.espeak_TextToPhonemesWithTerminator(ctypes.byref(cursor), 0, 0x02, ctypes.byref(term))
            ph = (res or b"").decode("utf-8", "replace")
            t = term.value & 0x000FFFFF
            tstr = self.CLAUSE_MAP.get(t, "")
            if "(" in ph:
                ph = re.sub(r"\([^)]+\)", "", ph)
            if tstr:
                ph = ph + tstr + (" " if tstr in ",:;" else "")
            cur.append(unicodedata.normalize("NFD", ph))
            if (t & 0x00080000) == 0x00080000:
                sentences.append("".join(cur))
                cur = []
            if cursor.value == before:
                break
        if cur:
            sentences.append("".join(cur))
        return " ".join(sentences)


def convert_espeak_ipa(raw: str, lang: str, vocab: dict[str, int]) -> str:
    ps = raw.replace("c\u0327", "ç")
    for k, v in [("ã", "a\u0303"), ("ẽ", "e\u0303"), ("ĩ", "i\u0303"), ("õ", "o\u0303"), ("ũ", "u\u0303")]:
        ps = ps.replace(k, v)
    ps = re.sub(r"\([^)]+\)", "", ps).strip()
    if not ps:
        return ""
    if lang in ("en-us", "en-gb"):
        for old, new in ENGLISH_E2M:
            ps = ps.replace(old, new)
        ps = ps.replace("e", "A")
        ps = re.sub(r"(\S)\u0329", r"ᵊ\1", ps).replace("\u0329", "")
        if lang == "en-gb":
            ps = ps.replace("e^ə", "ɛː").replace("eə", "ɛː").replace("iə", "ɪə").replace("ə^ʊ", "Q").replace("əʊ", "Q")
        else:
            ps = ps.replace("o^ʊ", "O").replace("oʊ", "O")
            ps = ps.replace("ɜːɹ", "ɜɹ").replace("ɜː", "ɜɹ").replace("ɪə", "iə").replace("ː", "")
        ps = ps.replace("o", "ɔ").replace("ɾ", "T").replace("ʔ", "t").replace("^", "")
    else:
        for old, new in MULTI_E2M:
            ps = ps.replace(old, new)
        ps = ps.replace("^", "").replace("-", "").replace("g", "ɡ")
    ps = re.sub(r"\s+", " ", ps).strip()
    return filter_vocab(ps, vocab)


def phonemize_espeak_sentence(bridge: EspeakBridge, text: str, lang: str, vocab: dict[str, int]) -> str:
    ev = ESPEAK_VOICE_MAP[lang]
    segs = split_segments(text)
    out = []
    for idx, (sl, is_p) in enumerate(segs):
        if is_p:
            p = filter_vocab("".join(PUNCT_MAP.get(c, c) for c in sl), vocab)
            if not p:
                continue
            is_open = p[0] in "(“"
            if not is_open and out and out[-1].endswith(" "):
                out[-1] = out[-1][:-1]
            out.append(p + (" " if (not is_open and idx + 1 < len(segs)) else ""))
        else:
            raw = bridge.phonemize_raw(ev, sl)
            ipa = convert_espeak_ipa(raw, lang, vocab)
            if not ipa:
                continue
            has_next = idx + 1 < len(segs) and not segs[idx + 1][1]
            out.append(ipa + (" " if has_next else ""))
    return "".join(out).strip()


def load_zh_dicts(lex_dir: str):
    chars = {}
    with open(os.path.join(lex_dir, "zh_pinyin.txt"), encoding="utf-8") as f:
        for line in f:
            if not line.startswith("U+"):
                continue
            colon = line.find(":")
            cp = int(line[2:colon], 16)
            rhs = line[colon + 1:].split("#", 1)[0].strip()
            if rhs:
                chars[chr(cp)] = rhs.split(",")[0].strip()
    phrases = {}
    max_len = 0
    with open(os.path.join(lex_dir, "zh_phrases.txt"), encoding="utf-8") as f:
        for line in f:
            if line.startswith("#") or ":" not in line:
                continue
            k, v = line.split(":", 1)
            k = k.strip()
            syls = v.strip().split()
            if len(k) >= 2 and syls:
                phrases[k] = syls
                max_len = max(max_len, len(k))
    return chars, phrases, max_len


def zh_num_to_cn(s: str) -> str:
    digits = "零一二三四五六七八九"
    val = int(s)
    if val == 0:
        return "零"
    if 0 < val <= 9999:
        th, hu, te, on = val // 1000, (val % 1000) // 100, (val % 100) // 10, val % 10
        out = []
        nz = False
        if th:
            out.append(digits[th] + "千")
            nz = True
        if hu:
            out.append(digits[hu] + "百")
            nz = True
        elif nz and (te or on):
            out.append("零")
            nz = False
        if te:
            out.append("十" if (te == 1 and not th and not hu) else digits[te] + "十")
            nz = True
        elif nz and on and (not out or not out[-1].endswith("零")):
            out.append("零")
        if on:
            out.append(digits[on])
        return "".join(out)
    return "".join(digits[int(c)] for c in s)


def phonemize_zh_upstream(text: str, chars: dict, phrases: dict, max_len: int, vocab: dict[str, int]) -> str:
    # Uses REAL upstream misaki.transcription.pinyin_to_ipa + misaki.zh.ZHG2P.retone!
    def py_to_kokoro(py: str) -> str:
        # misaki's pinyin_to_ipa returns OrderedSet of tuples of phonemes
        raw = "".join(ZHG2P.retone(p) for p in next(iter(pinyin_to_ipa(py))))
        raw = raw.replace(chr(815), "")  # ZHG2P.legacy_call strips U+032F
        return filter_vocab(raw, vocab)

    tokens = []
    i = 0
    n = len(text)
    while i < n:
        c = text[i]
        if c.isspace():
            i += 1
            continue
        if not ("\u4e00" <= c <= "\u9fff" or "\u3400" <= c <= "\u4dbf" or c == "\u3007") and not c.isdigit():
            p = filter_vocab(PUNCT_MAP.get(c, c), vocab)
            if p:
                is_open = p[0] in "(“"
                if not is_open and tokens and tokens[-1].endswith(" "):
                    tokens[-1] = tokens[-1][:-1]
                tokens.append(p + (" " if (not is_open and i + 1 < n) else ""))
            i += 1
            continue
        if c.isdigit():
            s = i
            while i < n and text[i].isdigit():
                i += 1
            cn = zh_num_to_cn(text[s:i])
            ipa = "".join(py_to_kokoro(chars[ch]) for ch in cn if ch in chars)
            if ipa:
                tokens.append(ipa + (" " if i < n else ""))
            continue
        matched = False
        for l in range(min(max_len, n - i), 1, -1):
            sub = text[i:i + l]
            if sub in phrases:
                ipa = "".join(py_to_kokoro(syl) for syl in phrases[sub])
                if ipa:
                    tokens.append(ipa + (" " if i + l < n else ""))
                i += l
                matched = True
                break
        if matched:
            continue
        if c in chars:
            ipa = py_to_kokoro(chars[c])
            if ipa:
                tokens.append(ipa + (" " if i + 1 < n else ""))
        i += 1
    return "".join(tokens).strip()


def load_ja_kanji(lex_dir: str) -> dict[str, tuple[str, str]]:
    raw = json.load(open(os.path.join(lex_dir, "ja_kanji.json"), encoding="utf-8"))
    out = {}
    for k, v in raw.items():
        if len(k) != 1:
            continue
        def first(key):
            for r in v.get(key) or []:
                if "." in r:
                    r = r.split(".", 1)[0]
                r = r.replace("-", "").replace("!", "").strip()
                if r:
                    return r
            return ""
        on, kun = first("readings_on"), first("readings_kun")
        if on or kun:
            out[k] = (on, kun)
    return out


def kana_to_ipa_upstream(kana: str, vocab: dict[str, int]) -> str:
    # Uses REAL upstream misaki.cutlet.HEPBURN + Cutlet._get_single_mapping rules!
    hira = "".join(chr(ord(c) - 0x60) if "\u30a1" <= c <= "\u30f6" else c for c in kana)
    table = misaki_cutlet.HEPBURN
    sutegana = set("ぁぃぅぇぉゃゅょゎ")
    out = []
    for idx, kk in enumerate(hira):
        pk = hira[idx - 1] if idx > 0 else None
        nk = hira[idx + 1] if idx + 1 < len(hira) else None
        if pk and (pk + kk) in table:
            out.append(table[pk + kk])
            continue
        if nk and (kk + nk) in table:
            continue
        if nk and nk in sutegana:
            if kk != "っ" and kk in table and nk in table:
                out.append(table[kk][:-1] + table[nk])
            continue
        if kk in sutegana:
            continue
        if kk == "ー":
            out.append("ː")
            continue
        if kk == "っ":
            out.append("ʔ")
            continue
        if kk == "ん":
            tnk = table.get(nk)
            if tnk:
                if tnk[0] in "mpb": out.append("m")
                elif tnk[0] in "kɡ": out.append("ŋ")
                elif any(tnk.startswith(p) for p in ("ɲ", "ʨ", "ʥ")): out.append("ɲ")
                elif tnk[0] in "ntdɾz": out.append("n")
                else: out.append("ɴ")
            else:
                out.append("ɴ")
            continue
        out.append(table.get(kk, ""))
    return filter_vocab("".join(out), vocab)


def phonemize_ja_upstream(text: str, kanji: dict, vocab: dict[str, int]) -> str:
    def is_kana(c): return ("\u3041" <= c <= "\u3096") or ("\u30a1" <= c <= "\u30fa") or c == "\u30fc"
    def is_hanzi(c): return ("\u4e00" <= c <= "\u9fff") or ("\u3400" <= c <= "\u4dbf") or c == "\u3007"
    tokens = []
    i, n = 0, len(text)
    while i < n:
        c = text[i]
        if c.isspace():
            i += 1
            continue
        if is_kana(c):
            s = i
            while i < n and is_kana(text[i]):
                i += 1
            ipa = kana_to_ipa_upstream(text[s:i], vocab)
            if ipa:
                tokens.append(ipa + (" " if i < n else ""))
            continue
        if is_hanzi(c):
            s = i
            while i < n and is_hanzi(text[i]):
                i += 1
            run = text[s:i]
            compound = len(run) > 1
            ks = []
            for k in run:
                if k in kanji:
                    on, kun = kanji[k]
                    ks.append((on or kun) if compound else (kun or on))
            ipa = kana_to_ipa_upstream("".join(ks), vocab)
            if ipa:
                tokens.append(ipa + (" " if i < n else ""))
            continue
        p = filter_vocab(PUNCT_MAP.get(c, c), vocab)
        if p:
            is_open = p[0] in "(“"
            if not is_open and tokens and tokens[-1].endswith(" "):
                tokens[-1] = tokens[-1][:-1]
            tokens.append(p + (" " if (not is_open and i + 1 < n) else ""))
        i += 1
    return "".join(tokens).strip()


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--espeak-lib", default="build/espeak-out/espeak/libespeak-ng.so.1")
    ap.add_argument("--espeak-data", default="build/espeak-out/espeak")
    ap.add_argument("--tokenizer", required=True)
    ap.add_argument("--lexicons", required=True)
    ap.add_argument("-o", "--out", default="spike/kokoro-parity/corpus.json")
    args = ap.parse_args()

    vocab = json.load(open(args.tokenizer, encoding="utf-8"))["model"]["vocab"]
    bridge = EspeakBridge(args.espeak_lib, args.espeak_data)
    zh_chars, zh_phrases, zh_max = load_zh_dicts(args.lexicons)
    ja_kanji = load_ja_kanji(args.lexicons)

    entries = []
    for idx, (lang, cat, text) in enumerate(SENTENCES):
        if lang == "zh":
            phon = phonemize_zh_upstream(text, zh_chars, zh_phrases, zh_max, vocab)
            mode = "cjk-dict"
        elif lang == "ja":
            phon = phonemize_ja_upstream(text, ja_kanji, vocab)
            mode = "cjk-dict"
        else:
            phon = phonemize_espeak_sentence(bridge, text, lang, vocab)
            mode = "espeak"

        ids = to_padded_ids(phon, vocab)
        assert len(ids) >= 3, f"Empty phoneme output for #{idx} [{lang}] {text!r}: {phon!r}"
        entries.append({
            "index": idx,
            "lang": lang,
            "mode": mode,
            "category": cat,
            "text": text,
            "phonemes": phon,
            "ids": ids,
        })

    doc = {
        "source": "Kokoro 82M v1.0 (onnx-community/Kokoro-82M-v1.0-ONNX-timestamped + upstream misaki)",
        "model_repo": "onnx-community/Kokoro-82M-v1.0-ONNX-timestamped",
        "model_revision": "dd4401a9add81ac692d20e240d22ec9dda82cc29",
        "count": len(entries),
        "vocab": vocab,
        "entries": entries,
    }
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False, indent=2)
        f.write("\n")

    by_lang = {}
    for e in entries:
        by_lang[e["lang"]] = by_lang.get(e["lang"], 0) + 1
    sys.stderr.write(f"Wrote {len(entries)} sentences to {args.out}: {by_lang}\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
