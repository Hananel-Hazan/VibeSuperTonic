#!/usr/bin/env python3
"""
Generate spike/bluetts-parity/corpus.json from unmodified upstream:
  - maxmelichov/polyg2p CLI (g2p) at pinned commit cbb613499a
  - notmax123/RenikudPlus (renikud_onnx.G2P) with model_int8.onnx
  - notmax123/BlueTTS (blue_onnx.ipa_text + vocab.json)

Corpus size: 100 EN + 100 HE + 30 mixed HE/EN + 12 extra non-EN (es/es-419/it/de/ru).
"""
from __future__ import annotations

import json
import os
import pathlib
import re
import subprocess
import sys

ROOT = pathlib.Path(__file__).resolve().parents[2]
SPIKE_DIR = pathlib.Path(__file__).resolve().parent
MODELS_DIR = ROOT / ".work/stage4/models/bluetts"
POLYG2P_BIN = ROOT / ".work/stage4/polyg2p-cli-target/release/g2p"
RENIKUD_SRC = ROOT / ".work/stage4/upstream/RenikudPlus/src"
BLUETTS_SRC = ROOT / ".work/stage4/upstream/BlueTTS/src"

import importlib.util

sys.path.insert(0, str(RENIKUD_SRC))

_ipa_spec = importlib.util.spec_from_file_location("blue_ipa_text", BLUETTS_SRC / "blue_onnx" / "ipa_text.py")
assert _ipa_spec and _ipa_spec.loader
_ipa_mod = importlib.util.module_from_spec(_ipa_spec)
_ipa_spec.loader.exec_module(_ipa_mod)
encode_tagged = _ipa_mod.encode_tagged
normalize_ipa = _ipa_mod.normalize_ipa
tag_latin_runs = _ipa_mod.tag_latin_runs

from renikud_onnx import G2P as RenikudG2P  # noqa: E402

EN_SENTENCES = [
    # Everyday prose & punctuation (1-20)
    "Hello world, this is a simple English test.",
    "The quick brown fox jumps over the lazy dog.",
    "She sells seashells by the seashore on sunny Sundays.",
    "Good morning! How are you doing today?",
    "Wait a second; did you remember to lock the front door?",
    "Yes, I think so — though let me double-check just in case.",
    "Reading aloud helps catch awkward phrasing quickly.",
    "Please send the report before five o'clock this afternoon.",
    "We walked along the quiet river path until sunset.",
    "Coffee, tea, or sparkling water: which would you prefer?",
    "Nobody expected rain in the middle of July.",
    "That was an extraordinary performance by the entire orchestra!",
    "Keep calm, take a deep breath, and carry on.",
    "A stitch in time saves nine, as the old proverb goes.",
    "Could you pass the salt and freshly cracked black pepper?",
    "The library closes early on Fridays and reopens Monday morning.",
    "Every cloud has a silver lining, even on gloomy days.",
    "Honestly, I couldn't believe how smoothly the migration went.",
    "Let's meet outside the north entrance near the fountain.",
    "Silence fell over the auditorium as the lights dimmed.",
    # Contractions, possessives & affricates (21-40)
    "I've never seen anything quite like that before!",
    "You shouldn't worry; it won't take more than ten minutes.",
    "They're planning to visit their grandparents' cottage next week.",
    "It's hard to believe we've already reached the final stage.",
    "Watch out for the wet paint on the wooden bench.",
    "The judge asked the witness to describe the exact chain of events.",
    "Cheese sandwiches and chocolate chips were packed for the trip.",
    "Large orange bridges stretched across the foggy bay.",
    "The children cheered loudly during the championship match.",
    "Cats and dogs chased each other around the garden.",
    "Freshly baked pizza smells wonderful straight out of the oven.",
    "That question deserves a thorough and thoughtful answer.",
    "She adjusted the pitch and checked the edge of each frame.",
    "He didn't realize the package had already arrived.",
    "We'll finish the checklist once everybody's feedback is in.",
    "Who's responsible for updating the release notes tonight?",
    "There's nothing better than crisp autumn air after rain.",
    "Wouldn't it be nicer if the train arrived on schedule?",
    "James's notebook was sitting right beside the keyboard.",
    "Touch the switch gently; the latch sticks sometimes.",
    # Technical, acronyms & compounds (41-60)
    "Open the JSON configuration file and verify every SHA hash.",
    "The ONNX Runtime session runs smoothly on CPU threads.",
    "Connect the USB cable before restarting the audio daemon.",
    "HTTP requests time out cleanly when the remote host is unreachable.",
    "Our open-source synthesis engine avoids GPL dependencies here.",
    "Check the README and build script for offline packaging steps.",
    "A well-designed API stays backward-compatible across minor releases.",
    "Memory usage remains well below the configured RAM budget.",
    "The cross-platform library compiles with zero warnings and zero errors.",
    "Low-latency streaming reduces perceived wait time dramatically.",
    "Press Control plus Shift to pause or resume playback.",
    "Unicode normalization prevents subtle mismatches on accented text.",
    "Voice cloning extracts speaker style tokens from a short clip.",
    "The background worker drains active calls before shutting down.",
    "Install the command-line client to trigger speech from shortcuts.",
    "Self-contained binaries eliminate missing system runtime headaches.",
    "Automated regression tests caught three edge cases before shipping.",
    "Read-only sandboxes store user data under the home directory.",
    "Parallel execution scales poorly once thread contention kicks in.",
    "Determinism makes parity debugging ten times faster.",
    # Numbers, dates, times, currency & abbreviations (61-80)
    "The meeting starts at 9:30 AM in room 402.",
    "Total cost came to $42.50 including local tax.",
    "Version 2.4.1 was released on March 15, 2026.",
    "Roughly 75% of respondents preferred the clearer voice.",
    "The train leaves platform 7 at 18:45 sharp.",
    "Sample rate is 44100 Hz with 16-bit mono PCM output.",
    "She finished 1st in the 10-kilometer race, ahead of 2nd and 3rd.",
    "Between 1998 and 2024, storage density multiplied rapidly.",
    "Temperature dropped to -5 degrees Celsius overnight.",
    "Dr. Smith and Prof. Patel co-authored the landmark paper.",
    "Call 555-0192 if the delivery arrives after 6 PM.",
    "Approximately 1,250,000 samples make up twenty-eight seconds.",
    "He paid 30 euros for two tickets and a program booklet.",
    "The ratio stayed close to 3:2 throughout the experiment.",
    "Chapter 12 covers signal processing and Kaiser windows.",
    "Page 88 explains how duration scales linearly with speed.",
    "Only 0.05 seconds of silence separate adjacent sentences.",
    "Mr. and Mrs. Thompson celebrated their 25th anniversary.",
    "Flight BA 284 departs from Terminal 5 at noon.",
    "Add 2 cups of flour, 1 teaspoon of salt, and 3 eggs.",
    # Homographs, loanwords, quotes & complex sentences (81-100)
    "I read the book yesterday, and now I will read the sequel.",
    "The wind began to wind through the narrow mountain pass.",
    "Please lead the team while we test the lead shielding.",
    "A single tear rolled down her cheek as she saw the tear in the coat.",
    "They live near the stadium where the band plays live.",
    "We met at a cozy café to review her résumé.",
    "It would be naïve to ignore edge cases in production.",
    "The façade of the old theater glowed in the evening light.",
    "\"Never guess when you can measure,\" the engineer remarked.",
    "First, gather evidence; second, isolate the cause; third, verify the fix.",
    "Although the forecast promised sunshine, dark clouds gathered quickly over the harbor.",
    "When a long paragraph wraps across multiple clauses, natural pacing makes all the difference.",
    "Neither the driver nor the passengers noticed the detour sign until the bridge.",
    "Whatever happens tomorrow, we have built a solid foundation today.",
    "Running the exact same corpus twice must yield identical tokens every single time.",
    "Short pause... then continue speaking clearly without clipping the final consonant.",
    "Brackets (like these) and quotes \"like these\" should sound completely natural.",
    "Supertonic, Piper, Kokoro, Phonon, and BlueTTS each serve a distinct role.",
    "Thank you for listening carefully to every word of this evaluation.",
    "End of the one-hundred-sentence English parity corpus.",
]

HE_SENTENCES = [
    # Everyday modern Hebrew (1-25)
    "שלום עולם, זוהי בדיקה פשוטה בעברית.",
    "בוקר טוב, מה שלומך היום?",
    "תודה רבה על העזרה המהירה והמקצועית.",
    "המזג אוויר היום נעים מאוד עם רוח קלה מהים.",
    "נפגש מחר בבוקר ליד התחנה המרכזית.",
    "הספר הזה מרתק ואי אפשר להניח אותו מהיד.",
    "אפשר לקבל כוס מים קרים בבקשה?",
    "הילדים משחקים בגינה הציבורית עד שעות הערב.",
    "אני אוהב לשתות קפה שחור חזק בבוקר.",
    "המוזיקה באולם הייתה מרגשת ומלאת עוצמה.",
    "אל תשכח לקחת מטרייה כי צפוי גשם אחר הצהריים.",
    "הרכבת לתל אביב יוצאת מרציף מספר שלוש.",
    "שבת שלום ומבורך לכל המשפחה והחברים.",
    "האוכל במסעדה החדשה היה טעים להפליא.",
    "לפעמים שקט קצר שווה יותר מאלף מילים.",
    "כדאי לבדוק את ההגדרות לפני שמתחילים לעבוד.",
    "הכלב הקטן רץ בשמחה לאורך החוף החולי.",
    "היום סיימנו את כל המשימות מוקדם מהצפוי.",
    "השמש שוקעת לאט מעל הרי ירושלים.",
    "איזו הפתעה נהדרת לפגוש אתכם כאן במקרה!",
    "האם קיבלת את ההודעה ששלחתי לך אתמול בערב?",
    "אנא המתן רגע קצר עד שהמערכת תסיים להיטען.",
    "כל הכבוד על ההתמדה ועל התוצאה המרשימה.",
    "הקריאה בקול רם עוזרת לזהות שגיאות ניסוח במהירות.",
    "הלילה צפוי להיות בהיר וקר יחסית לעונה.",
    # Prepositions, prefixes & morphophonology (26-50)
    "בבית הספר החדש לומדים מדעים ואמנות.",
    "מחר בערב נלך לסרט עם חברים מהעבודה.",
    "כשמגיעים לצומת הגדול פונים ימינה לכיוון הפארק.",
    "מהחלון הגבוה רואים את כל העיר והנמל.",
    "ושוב חזרנו לנקודת ההתחלה עם תובנות חדשות.",
    "לדעתי הפתרון הפשוט ביותר הוא גם האמין ביותר.",
    "בדרך חזרה הביתה עצרנו במאפייה השכונתית.",
    "המכתב שנשלח מהמשרד הראשי הגיע רק היום.",
    "כפי שסיכמנו בישיבה הקודמת, נמשיך בשלב הבא.",
    "בזכות שיתוף הפעולה הצלחנו לעמוד בלוח הזמנים.",
    "מאז שהתקנו את העדכון האחרון הכל עובד חלק.",
    "למרות העומס הכבד הכבישים נפתחו לתנועה במהרה.",
    "בתוך התיק הכחול נמצאים המפתחות והארנק.",
    "על השולחן מונחים מחברת פתוחה ועט כחול.",
    "מתחת לעץ הזית העתיק יש צל נעים בקיץ.",
    "לפני שיוצאים לדרך חשוב לבדוק את לחץ האוויר.",
    "אחרי ההרצאה הארוכה התקיים דיון פתוח עם הקהל.",
    "בין שתי ההצעות בחרנו בזו שחסכה הכי הרבה זיכרון.",
    "כדי להבין את הבעיה צריך לקרוא את יומן הרישום.",
    "בלי בדיקות אוטומטיות קשה לשמור על איכות יציבה.",
    "השינוי הקטן בקוד שיפר את המהירות באופן ניכר.",
    "הקול נשמע טבעי, ברור ונעים להאזנה ממושכת.",
    "המשתמש יכול לבחור בין מספר קולות שונים.",
    "בכל פעם שלוחצים על המקש הקריאה נעצרת מיד.",
    "המטרה שלנו היא להנגיש טקסט לכל אחד ואחת.",
    # r/g/ts/affricates/geresh/loanwords in Hebrew script (51-75)
    "רוח רעננה נושבת ברחובות הגליל העליון.",
    "רגע גדול של שמחה וגאווה לכל הצוות.",
    "ציפור קטנה צייצה על עץ גבוה בגן.",
    "המצב הכלכלי דורש תכנון אחראי וזהיר.",
    "צריך לעצור לרגע ולחשוב על הצעד הבא.",
    "במועדון ניגנו ג׳אז איכותי עד חצות הלילה.",
    "הזמנו המבורגר וצ׳יפס חם עם סלט ירקות.",
    "ז׳אנר המדע הבדיוני אהוב על קוראים רבים.",
    "הטכנולוגיה המודרנית משנה את הדרך שבה אנו לומדים.",
    "פיצה טרייה עם בזיליקום וגבינה מותכת.",
    "הג׳ירפה הגבוהה אכלה עלים מצמרת העץ.",
    "הצ׳ק הופקד בחשבון הבנק כבר אתמול בבוקר.",
    "דוגמה מצוינת לשילוב בין דיוק למהירות.",
    "רגישות גבוהה לרעשי רקע משפיעה על איכות ההקלטה.",
    "הגשר החדש מחבר בין שני חלקי העיר.",
    "צילום איכותי דורש תאורה מאוזנת וסבלנות.",
    "העבודה על המערכת דרשה תשומת לב לכל פרט.",
    "גרסה חדשה הושקה לאחר סדרת בדיקות מקיפות.",
    "הצליל נקי לחלוטין ללא עיוותים או חיתוכים.",
    "הספרייה העירונית מציעה גישה חופשית לספרי שמע.",
    "אפשר להגביר או להנמיך את קצב הדיבור בקלות.",
    "הדגמה קצרה ממחישה את ההבדל בין המנועים השונים.",
    "העץ בחצר פורח בכל אביב מחדש.",
    "הרוח שורקת בין הענפים בלילה הסוער.",
    "הגשם הראשון של החורף שטף את האבק מהרחובות.",
    # Spelled numbers, formal, tech & pointed Hebrew (76-100)
    "בשעה שמונה וחצי בבוקר נפתחת ההרשמה לכנס.",
    "שלושה עשר תלמידים השתתפו בתחרות המתמטיקה.",
    "המחיר הכולל הוא מאה עשרים וחמישה שקלים.",
    "עברו כמעט עשרים שנה מאז הפגישה הראשונה שלנו.",
    "מערכת הפעלה חופשית מאפשרת שליטה מלאה בפרטיות.",
    "כל העיבוד מתבצע מקומית על המחשב ללא ענן.",
    "שום מידע אישי אינו נשלח לשרת חיצוני.",
    "קובץ השמע נשמר באיכות גבוהה של ארבעים וארבעה קילוהרץ.",
    "המנוע טוען את המודל רק בשימוש הראשון כדי לחסוך זיכרון.",
    "כאשר אין פעילות במשך חמש דקות המודל מתפנה מהזיכרון.",
    "הקורא המסך מדבר בצורה רציפה ומדויקת.",
    "המשפט הזה ארוך יותר כדי לבדוק פיסוק, קצב, ונשימה טבעית בין פסוקיות.",
    "ראשון, שני, שלישי, רביעי, חמישי, שישי ושבת.",
    "ינואר, פברואר, מרץ, אפריל, מאי ויוני הם חודשי החצי הראשון של השנה.",
    "המדענים הציגו תוצאות מבטיחות בכנס הבינלאומי.",
    "התזמורת הפילהרמונית ניגנה סימפוניה קלאסית מרגשת.",
    "קריאה יומית מעשירה את אוצר המילים ואת הדמיון.",
    "השקט של שעות הבוקר המוקדמות מתאים במיוחד לכתיבה.",
    "שאלה חשובה: כיצד נוודא שאין רגרסיה בביצועים?",
    "תשובה ברורה: מודדים בצורה מבודדת ומשווים לגרסה הקודמת!",
    "הדיוק הפונטי מבטיח הגייה נכונה של מילים נדירות.",
    "שָׁלוֹם לְכֻלָּם, הַיּוֹם יוֹם יָפֶה.",
    "בְּרֵאשִׁית בָּרָא אֱלֹהִים אֵת הַשָּׁמַיִם וְאֵת הָאָרֶץ.",
    "תודה שהאזנתם לכל המשפטים בבדיקת ההתאמה.",
    "סוף מאה המשפטים בעברית לבדיקת ההתאמה המלאה.",
]

MIXED_HE_EN_SENTENCES = [
    "שלום עולם עם iPhone 15 חדש.",
    "אני משתמש במנוע BlueTTS לקריאת טקסט בעברית ובאנגלית.",
    "יש לי פגישה ב-Zoom עם הצוות מ-New York.",
    "התקנתי את Python 3.12 ואת ONNX Runtime על המחשב.",
    "האם ניסית כבר את ChatGPT או את OpenAI החדש?",
    "הקובץ נשמר בפורמט JSON בתוך תיקיית models.",
    "המחשב רץ על Linux עם כרטיס מסך NVIDIA RTX.",
    "שלחתי לך הודעה ב-WhatsApp וגם אימייל ל-Gmail.",
    "החיבור ל-Wi-Fi במשרד מהיר מאוד היום.",
    "נפגשנו ב-café נחמד במרכז תל אביב.",
    "הפרויקט זמין ב-GitHub תחת רישיון MIT פתוח.",
    "בדיקת קול עם Whisper, Kokoro, ו-Supertonic באותו משפט.",
    "הורדתי גרסת Beta חדשה של Firefox ו-Chrome.",
    "השרת מחזיר שגיאת HTTP 404 כשהקובץ חסר.",
    "עבדנו על Rust FFI כדי לשמור על גודל קטן.",
    "המוזיקה מתנגנת ב-MP3 וב-FLAC באיכות מעולה.",
    "צריך לעדכן את Cargo.lock לפני הבנייה ב-Flathub.",
    "הטלפון תומך ברשת 5G ובטעינת USB-C מהירה.",
    "קראתי מאמר מרתק ב-New York Times הבוקר.",
    "אל תשכח לעשות git status לפני שסוגרים את המשימה.",
    "מערכת macOS וגם Windows ו-Ubuntu נתמכות במלואן.",
    "בחרתי בקול Adam לשפה האנגלית ובקול Noa לעברית.",
    "האלגוריתם משתמש ב-API פשוט עם ארבע פונקציות בלבד.",
    "המדד RTF נשאר יציב מאוד לאורך כל הריצה.",
    "המסמך כולל קישור אל www.example.com להורדה.",
    "בדקנו את Speech Dispatcher יחד עם Orca על שולחן העבודה.",
    "הספרייה polyg2p ממירה טקסט אנגלי ל-IPA במהירות.",
    "שילוב של Hebrew text ושל English words במשפט אחד.",
    "התוצאה עברה בדיקת CI ירוקה ללא אף אזהרה.",
    "סוף שלושים המשפטים המעורבים של עברית ואנגלית.",
]

EXTRA_LANG_SENTENCES = [
    ("es", "Hola mundo, esta es una prueba en español."),
    ("es", "¿Cómo estás hoy? La reunión empieza a las nueve."),
    ("es-419", "Hola amigos, bienvenidos a esta prueba latinoamericana."),
    ("es-419", "El cielo está despejado y hace buen tiempo."),
    ("it", "Ciao mondo, questa è una prova in italiano."),
    ("it", "Buongiorno! Dove si trova la stazione centrale?"),
    ("de", "Hallo Welt, das ist ein Test auf Deutsch."),
    ("de", "Guten Morgen! Wie spät ist es heute?"),
    ("ru", "Привет мир, это тест на русском языке."),
    ("ru", "Доброе утро! Как ваши дела сегодня?"),
    ("en", "BlueTTS handles English acronyms like CPU and GPU cleanly."),
    ("en", "Check café and naïve pronunciation through polyg2p."),
]

assert len(EN_SENTENCES) == 100, len(EN_SENTENCES)
assert len(HE_SENTENCES) == 100, len(HE_SENTENCES)
assert len(MIXED_HE_EN_SENTENCES) == 30, len(MIXED_HE_EN_SENTENCES)


def run_g2p_batch(lang: str, lines: list[str], data_dir: pathlib.Path | None) -> list[str]:
    cmd = [str(POLYG2P_BIN), lang]
    if data_dir is not None:
        cmd.extend(["--data", str(data_dir)])
    env = os.environ.copy()
    env["POLYG2P_EN_MODEL"] = "large"
    env.pop("POLYG2P_DATA", None)
    payload = "\n".join(lines) + "\n"
    proc = subprocess.run(
        cmd,
        input=payload,
        text=True,
        encoding="utf-8",
        capture_output=True,
        env=env,
        check=True,
    )
    out = proc.stdout.splitlines()
    assert len(out) == len(lines), f"g2p {lang}: got {len(out)} lines for {len(lines)} inputs"
    return out


_INLINE_LANG_PAIR = re.compile(r"<(\w+)>(.*?)</\1>", re.DOTALL)
_LANG_TAG_RE = re.compile(r"</?\w+>")


def phonemize_mixed_release(tagged: str, primary_lang: str, renikud: RenikudG2P, poly_fn) -> str:
    """Exact mirror of blue_onnx.TextProcessor._phonemize_mixed_release."""
    segs, last_end = [], 0
    for m in _INLINE_LANG_PAIR.finditer(tagged):
        segs.append((primary_lang, tagged[last_end:m.start()]))
        segs.append((m.group(1), m.group(2)))
        last_end = m.end()
    segs.append((primary_lang, tagged[last_end:]))
    segs = [(lg, t.strip()) for lg, t in segs if t.strip()]

    parts = []
    for k, (lg, src) in enumerate(segs):
        if not any(c.isalnum() for c in src):
            parts.append(re.sub(r'["“”„]', "", src))
            continue
        has_hebrew = any("\u0590" <= c <= "\u05ff" for c in src)
        if lg == "he" or has_hebrew:
            raw = renikud.phonemize(src, speaker=0, target_speaker=0) if has_hebrew else src
        else:
            cleaned = re.sub(r"\s*\[[^\]]*\]\s*", " ", src).strip()
            raw = poly_fn(cleaned, lg) if any(ch.isalnum() for ch in cleaned) else cleaned
        ipa = normalize_ipa(_LANG_TAG_RE.sub("", raw), lang=lg, final_period=False)
        if k < len(segs) - 1 and ipa.endswith(".") and not ipa.endswith("..") and re.search(r"\w$", src):
            ipa = ipa[:-1].rstrip()
        parts.append(ipa)
    return " ".join(p for p in parts if p.strip())


def main() -> None:
    vocab_raw = json.loads((MODELS_DIR / "vocab.json").read_text(encoding="utf-8"))
    char_to_id = {k: int(v) for k, v in vocab_raw["char_to_id"].items()}
    pad_id = int(vocab_raw.get("pad_id", 0))
    lt = vocab_raw["lang_tag"]
    tag = (lt["open"], lt["close"], lt["slash"])

    poly_data = MODELS_DIR / "polyg2p_data"
    renikud_model = MODELS_DIR / "renikud" / "model_int8.onnx"
    assert POLYG2P_BIN.exists(), f"Build upstream g2p CLI first: {POLYG2P_BIN}"
    assert poly_data.is_dir(), f"Missing polyg2p_data: {poly_data}"
    assert renikud_model.exists(), f"Missing RenikudPlus model: {renikud_model}"

    print("Running upstream polyg2p on 100 EN sentences (built-in & with polyg2p_data)...")
    en_builtin = run_g2p_batch("en", EN_SENTENCES, None)
    en_with_data = run_g2p_batch("en", EN_SENTENCES, poly_data)

    en_entries = []
    for idx, text in enumerate(EN_SENTENCES):
        ipa_b = en_builtin[idx]
        ipa_d = en_with_data[idx]
        en_entries.append({
            "index": idx,
            "text": text,
            "ipa_builtin": ipa_b,
            "norm_builtin": normalize_ipa(ipa_b, lang="en"),
            "ids_builtin": encode_tagged(ipa_b, "en", char_to_id, pad_id, tag),
            "ipa_with_data": ipa_d,
            "norm_with_data": normalize_ipa(ipa_d, lang="en"),
            "ids_with_data": encode_tagged(ipa_d, "en", char_to_id, pad_id, tag),
        })

    print("Loading upstream RenikudPlus ONNX (ORT_ENABLE_BASIC)...")
    import onnxruntime as ort
    renikud_opts = ort.SessionOptions()
    renikud_opts.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
    renikud = RenikudG2P(str(renikud_model), session_options=renikud_opts)

    print("Running upstream RenikudPlus on 100 HE sentences...")
    he_entries = []
    for idx, text in enumerate(HE_SENTENCES):
        ipa = renikud.phonemize(text, speaker=0, target_speaker=0)
        he_entries.append({
            "index": idx,
            "text": text,
            "ipa": ipa,
            "norm": normalize_ipa(ipa, lang="he"),
            "ids": encode_tagged(ipa, "he", char_to_id, pad_id, tag),
        })

    print("Running upstream mixed HE/EN code-switching on 30 sentences...")
    # Collect all English spans across mixed sentences so we batch polyg2p cleanly.
    mixed_tagged = [tag_latin_runs(s, "he") for s in MIXED_HE_EN_SENTENCES]
    en_spans: list[str] = []
    for t in mixed_tagged:
        for m in _INLINE_LANG_PAIR.finditer(t):
            if m.group(1) != "he":
                cleaned = re.sub(r"\s*\[[^\]]*\]\s*", " ", m.group(2).strip()).strip()
                if any(ch.isalnum() for ch in cleaned):
                    en_spans.append(cleaned)
    en_spans_unique = sorted(set(en_spans))
    span_builtin = dict(zip(en_spans_unique, run_g2p_batch("en", en_spans_unique, None)))
    span_data = dict(zip(en_spans_unique, run_g2p_batch("en", en_spans_unique, poly_data)))

    mixed_entries = []
    for idx, text in enumerate(MIXED_HE_EN_SENTENCES):
        tagged = mixed_tagged[idx]
        joined_b = phonemize_mixed_release(tagged, "he", renikud, lambda s, lg: span_builtin[s])
        joined_d = phonemize_mixed_release(tagged, "he", renikud, lambda s, lg: span_data[s])
        mixed_entries.append({
            "index": idx,
            "text": text,
            "tagged": tagged,
            "ipa_builtin": joined_b,
            "ids_builtin": encode_tagged(joined_b, "he", char_to_id, pad_id, tag),
            "ipa_with_data": joined_d,
            "ids_with_data": encode_tagged(joined_d, "he", char_to_id, pad_id, tag),
        })

    print("Running upstream polyg2p on 12 extra-language sentences (es, es-419, it, de, ru, en)...")
    extra_entries = []
    by_lang: dict[str, list[tuple[int, str]]] = {}
    for idx, (lg, text) in enumerate(EXTRA_LANG_SENTENCES):
        by_lang.setdefault(lg, []).append((idx, text))
    extra_b: dict[int, str] = {}
    extra_d: dict[int, str] = {}
    for lg, items in by_lang.items():
        texts = [t for _, t in items]
        for (idx, _), out in zip(items, run_g2p_batch(lg, texts, None)):
            extra_b[idx] = out
        for (idx, _), out in zip(items, run_g2p_batch(lg, texts, poly_data)):
            extra_d[idx] = out
    for idx, (lg, text) in enumerate(EXTRA_LANG_SENTENCES):
        model_lg = "es" if lg == "es-419" else lg
        extra_entries.append({
            "index": idx,
            "lang": lg,
            "model_lang": model_lg,
            "text": text,
            "ipa_builtin": extra_b[idx],
            "ids_builtin": encode_tagged(extra_b[idx], model_lg, char_to_id, pad_id, tag),
            "ipa_with_data": extra_d[idx],
            "ids_with_data": encode_tagged(extra_d[idx], model_lg, char_to_id, pad_id, tag),
        })

    corpus = {
        "schema": 1,
        "polyg2p_pin": "cbb613499adcda2d3039861c7d347c902e60fbd0",
        "bluetts_revision": "e9fbcd90b01e0f265c176ce00533bb14fc329944",
        "renikud_revision": "679c56ca449d41873fb8ff7711ddf7563d28198f",
        "vocab": {
            "pad_id": pad_id,
            "lang_tag": lt,
            "char_to_id": char_to_id,
        },
        "en_entries": en_entries,
        "he_entries": he_entries,
        "mixed_entries": mixed_entries,
        "extra_entries": extra_entries,
    }
    out_path = SPIKE_DIR / "corpus.json"
    out_path.write_text(json.dumps(corpus, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"Wrote {out_path} ({out_path.stat().st_size / 1024:.1f} KB): "
          f"{len(en_entries)} EN + {len(he_entries)} HE + {len(mixed_entries)} mixed + {len(extra_entries)} extra.")


if __name__ == "__main__":
    main()
