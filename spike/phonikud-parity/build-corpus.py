#!/usr/bin/env python3
"""Generate spike/phonikud-parity/corpus.json from real Python phonikud + phonikud-onnx.

    PYTHONPATH="<phonikud-src>:<phonikud-src>/phonikud_onnx/src" \
      python3 spike/phonikud-parity/build-corpus.py \
        --model <path/to/phonikud-1.0.int8.onnx> \
        --config <path/to/he_IL-shaul-phonikud.onnx.json> \
        -o spike/phonikud-parity/corpus.json

Generates 200 diverse unpointed Hebrew sentences across everyday prose,
context-sensitive homographs, shin/sin & dagesh distinctions, vav/yud/alef/guttural
rules, acronyms & geresh/gershayim, numbers/decimals/currency/percentages,
dates & times, special dictionary entries, punctuation, and already-pointed text.
"""
import argparse
import json
import sys
import onnxruntime as ort
from phonikud_onnx import Phonikud
from phonikud import phonemize


SENTENCES = [
    # 1. Everyday modern Hebrew & prose (50)
    ("prose", "שלום עולם!"),
    ("prose", "בוקר טוב לכל המאזינים."),
    ("prose", "הילדים אהבו במיוחד את הסיפורים הללו שהמורה הקריאה."),
    ("prose", "דג סקרן שט בים מאוכזב ולפתע מצא חברה."),
    ("prose", "היום מזג האוויר נעים מאוד בתל אביב."),
    ("prose", "אני אוהב לקרוא ספרים מעניינים בערב."),
    ("prose", "הרכבת לירושלים תצא בעוד עשר דקות מהרציף השני."),
    ("prose", "הסטודנטים לומדים מדעי המחשב באוניברסיטה העברית."),
    ("prose", "אנא המתן רגע עד שהמערכת תסיים לעבד את הבקשה."),
    ("prose", "תודה רבה על העזרה המהירה והמקצועית שלך."),
    ("prose", "השמש שוקעת לאט מעל הים התיכון."),
    ("prose", "כדאי לשמור גיבוי של כל הקבצים החשובים."),
    ("prose", "המשפחה התכנסה לארוחת ערב חגיגית ביום שישי."),
    ("prose", "הכלב הקטן רץ במהירות אחרי הכדור בפארק."),
    ("prose", "המוזיקה הקלאסית עוזרת לי להתרכז בזמן העבודה."),
    ("prose", "העיר העתיקה מלאה בהיסטוריה מרתקת ובסמטאות צרות."),
    ("prose", "המדענים גילו תופעה חדשה בחלל החיצון."),
    ("prose", "הספר הזה תורגם ליותר מעשרים שפות שונות."),
    ("prose", "החקלאים קטפו תפוזים טריים מהפרדס בגליל."),
    ("prose", "הספרייה הציבורית פתוחה כל יום עד הערב."),
    ("prose", "המחשב הנייד שלי פועל בשקט ובמהירות."),
    ("prose", "הגשם הראשון ירד הלילה והשאיר ריח נפלא באוויר."),
    ("prose", "השחקנים התאמנו קשה לקראת המשחק המכריע."),
    ("prose", "הרופאה הסבירה למטופל איך לקחת את התרופה."),
    ("prose", "האדריכלית תכננה בניין ירוק וחסכוני באנרגיה."),
    ("prose", "הקפה הטרי מעורר אותי בכל בוקר מחדש."),
    ("prose", "הטכנולוגיה מתפתחת בקצב מהיר מאוד בשנים האחרונות."),
    ("prose", "התלמידים שאלו שאלות חכמות במהלך השיעור."),
    ("prose", "המטוס נחת בשלום בנמל התעופה בן גוריון."),
    ("prose", "הגן הבוטני מציג צמחים נדירים מכל העולם."),
    ("prose", "הציירת השתמשה בצבעים חמים כדי להביע שמחה."),
    ("prose", "העיתונאי פרסם כתבה מעמיקה על הכלכלה המקומית."),
    ("prose", "המנהלת הודתה לכל הצוות על ההשקעה הרבה."),
    ("prose", "השוק הצבעוני שוקק חיים בכל בוקר."),
    ("prose", "החברים יצאו לטיול ארוך במדבר יהודה."),
    ("prose", "הספינה הפליגה מהנמל עם שחר."),
    ("prose", "הנגנית הפליאה לנגן בכינור מול אולם מלא."),
    ("prose", "המתכנת בדק את הקוד לפני ששלח את העדכון."),
    ("prose", "המרצה הציג נתונים מעניינים במצגת שלו."),
    ("prose", "החלון הפתוח הכניס רוח קרירה לחדר."),
    ("prose", "השכנים שלנו אדיבים ותמיד שמחים לעזור."),
    ("prose", "הסרט החדש זכה לשבחים רבים מהמבקרים."),
    ("prose", "העוגה שאפית יצאה טעימה להפליא."),
    ("prose", "הסדנה הקהילתית מציעה שיעורי נגרות וקרמיקה."),
    ("prose", "האופניים החשמליים מקצרים את הדרך לעבודה."),
    ("prose", "התיירים צילמו תמונות יפות מראש ההר."),
    ("prose", "המדריכה הובילה את הקבוצה לאורך הנחל."),
    ("prose", "התוכנה החינמית עובדת גם ללא חיבור לאינטרנט."),
    ("prose", "השקט של הבוקר מאפשר לחשוב בבהירות."),
    ("prose", "כל התחלה חדשה מביאה איתה הזדמנויות מרגשות."),

    # 2. Homographs & context-dependent diacritization (25)
    ("homograph", "הוא צפה בסרט וראה חיה שצפה במים."),
    ("homograph", "הספר סיפר לי סיפור מרתק על ספר ישן."),
    ("homograph", "הבוקר פגשתי בוקר שרכב על סוס חום."),
    ("homograph", "דבר אחד בטוח, אסור לוותר על הדבר החשוב."),
    ("homograph", "המנהל ביקש לסגור את הדלת לפני שהישיבה מתחילה."),
    ("homograph", "הילדה שמרה על השמלה החדשה שלה."),
    ("homograph", "יש לו שמן זית איכותי וגם חתול שמן."),
    ("homograph", "היא כתבה מכתב ארוך והניחה אותו על השולחן."),
    ("homograph", "השומר שמר על השער במשך כל הלילה."),
    ("homograph", "המורה לימד את הכיתה כיצד לפתור את התרגיל."),
    ("homograph", "העובדים קיבלו שכר הוגן בסוף החודש."),
    ("homograph", "היא עברה את הבחינה בהצלחה רבה."),
    ("homograph", "הם יושבים יחד בגינה ושותים תה חם."),
    ("homograph", "הציפור עפה גבוה מעל העצים הירוקים."),
    ("homograph", "הרוח נשבה בחוזקה ופיזרה את העלים."),
    ("homograph", "קניתי חלב טרי ולחם חם מהמאפייה."),
    ("homograph", "המים בנהר זורמים בשקט אל הים."),
    ("homograph", "האור בחדר היה רך ונעים לעיניים."),
    ("homograph", "היא פתחה את הספר וקראה את הפרק הראשון."),
    ("homograph", "הנהג עצר מיד כשהרמזור הפך לאדום."),
    ("homograph", "הדובר דיבר בביטחון מול הקהל הרחב."),
    ("homograph", "השיר הזה מזכיר לי ימים יפים מן העבר."),
    ("homograph", "הם קבעו פגישה חשובה לשבוע הבא."),
    ("homograph", "הטבח בישל מרק ירקות ריחני."),
    ("homograph", "הוא הביט במראה וחייך לעצמו."),

    # 3. Shin/Sin & Beged-Kefet dagesh distinctions (20)
    ("shin_dagesh", "שמחתי מאוד לשמוע בשורות טובות משמאל ומימין."),
    ("shin_dagesh", "השמש מאירה את השדה הירוק שמאחורי הבית."),
    ("shin_dagesh", "בבית הספר לומדים כתיבה, קריאה וחשבון."),
    ("shin_dagesh", "פשוט מאוד לפתוח את הדלת ולצאת החוצה."),
    ("shin_dagesh", "כדאי לכתוב בצורה ברורה ומסודרת."),
    ("shin_dagesh", "הבגד החדש יושב עליו בצורה מושלמת."),
    ("shin_dagesh", "השכר השנתי עלה בעשרה אחוזים."),
    ("shin_dagesh", "שימו לב לשלטים בדרך לפארק."),
    ("shin_dagesh", "השמחה בלב גדולה כשפוגשים חברים ותיקים."),
    ("shin_dagesh", "בבקשה סגור את הקופסה והנח אותה בפינה."),
    ("shin_dagesh", "הכוכבים נוצצים בשמיים הבהירים בלילה."),
    ("shin_dagesh", "הספורטאי שבר את השיא הארצי בריצה."),
    ("shin_dagesh", "הפרח הלבן פורח באביב בגינה."),
    ("shin_dagesh", "בסוף השבוע נבקר את סבא וסבתא בחיפה."),
    ("shin_dagesh", "השפה העברית עשירה בביטויים ציוריים."),
    ("shin_dagesh", "הציפור שרה שיר שמח על הענף."),
    ("shin_dagesh", "הכדורגלן בעט ברגל שמאל והבקיע שער."),
    ("shin_dagesh", "המשפחה שוכרת דירה מרווחת במרכז העיר."),
    ("shin_dagesh", "בפעם הבאה נביא גם כוסות נוספות."),
    ("shin_dagesh", "השלום והשלווה חשובים לכל אדם."),

    # 4. Vav, double-vav, yud, alef, patah gnuva, kamatz katan (20)
    ("vowels_fst", "הרוח נושבת גבוה מעל הלוח הלבן."),
    ("vowels_fst", "בצהריים אכלנו ארוחה טעימה במסעדה."),
    ("vowels_fst", "הטלוויזיה דולקת בסלון בזמן שאנחנו משוחחים."),
    ("vowels_fst", "האוויר בהרים צלול ונקי במיוחד."),
    ("vowels_fst", "יש לנו כוונה טובה להשלים את התוכנית בזמן."),
    ("vowels_fst", "חכמה אמיתית מתבטאת בסבלנות ובהקשבה."),
    ("vowels_fst", "שבוע טוב וחודש מבורך לכולם."),
    ("vowels_fst", "הירח זורח בשמיים ומאיר את השביל."),
    ("vowels_fst", "היא מנסה לשמוע את הקול מרחוק."),
    ("vowels_fst", "המפתח נמצא בתוך התיק הכחול."),
    ("vowels_fst", "הניסוי הצליח מעל ומעבר למצופה."),
    ("vowels_fst", "האירוע יתקיים באולם הגדול ביום רביעי."),
    ("vowels_fst", "הצוות עובד בשיתוף פעולה מלא."),
    ("vowels_fst", "לוויתן ענק שוחה באוקיינוס הפתוח."),
    ("vowels_fst", "העבודה הזו דורשת ריכוז ודיוק רב."),
    ("vowels_fst", "המוזיאון מציג אוסף נדיר של מטבעות עתיקים."),
    ("vowels_fst", "קראתי ראיון מרתק עם הסופר."),
    ("vowels_fst", "החוקר הוכיח את הטענה שלו בבירור."),
    ("vowels_fst", "האוהל עמד יציב למרות הרוח החזקה."),
    ("vowels_fst", "יופי אמיתי נמצא בפרטים הקטנים."),

    # 5. Acronyms, geresh & gershayim (15)
    ("acronyms_geresh", "צה״ל פרסם הודעה רשמית הבוקר."),
    ("acronyms_geresh", "הלהקה ניגנה מוזיקת ג׳אז נהדרת במועדון."),
    ("acronyms_geresh", "הזמנו צ׳יפס חם וסלט ירקות טרי."),
    ("acronyms_geresh", "אני אוהב לקרוא ספרים מז׳אנר המדע הבדיוני."),
    ("acronyms_geresh", "מנכ״ל החברה הציג את הדוח השנתי."),
    ("acronyms_geresh", "המשלחת חזרה מביקור עבודה בארה״ב."),
    ("acronyms_geresh", "ד״ר כהן הרצה על רפואה מונעת."),
    ("acronyms_geresh", "הוא לבש ג׳קט כחול וג׳ינס חדש."),
    ("acronyms_geresh", "הילדים צחקו מהבדיחה של צ׳ארלי."),
    ("acronyms_geresh", "פגשתי את החבר שלי בתחנת הרכבת בת״א."),
    ("acronyms_geresh", "השף הכין קינוח עם ג׳ינג׳ר ודבש."),
    ("acronyms_geresh", "צה״ל ומשרד הביטחון משתפים פעולה."),
    ("acronyms_geresh", "השיר הוקלט באולפן של ג׳ורג׳."),
    ("acronyms_geresh", "קראנו פרק מעניין מתוך התנ״ך."),
    ("acronyms_geresh", "הפרויקט נתמך על ידי או״ם ושותפים נוספים."),

    # 6. Numbers, negatives, decimals, currency, percentages (20)
    ("numbers", "יש לי 0 תקלות במערכת היום."),
    ("numbers", "קניתי 1 ספר ו 2 מחברות."),
    ("numbers", "בכיתה יש 12 תלמידים ו 3 מורים."),
    ("numbers", "התשובה היא 42."),
    ("numbers", "המחיר של הכרטיס הוא 100 שקלים."),
    ("numbers", "המרחק בין הערים הוא 200 קילומטר."),
    ("numbers", "השנה הנוכחית היא 2026."),
    ("numbers", "במרוץ השתתפו 12345 רצים."),
    ("numbers", "האוכלוסייה עברה את 1000000 תושבים."),
    ("numbers", "הטמפרטורה בהר החרמון ירדה ל -5 מעלות."),
    ("numbers", "ערך הפאי הוא בקירוב 3.14."),
    ("numbers", "הוספתי 0.5 כוס מים לבלילה."),
    ("numbers", "החולצה עולה 50 ₪ בחנות."),
    ("numbers", "קיבלתי הנחה של 25 % על הקנייה."),
    ("numbers", "הספר עולה 15 $ באתר."),
    ("numbers", "יש 1000 מטרים בקילומטר אחד."),
    ("numbers", "הפרויקט יושלם תוך 2000 שעות עבודה."),
    ("numbers", "בשעה האחרונה נוספו 3000 הודעות."),
    ("numbers", "מספר הטלפון מתחיל ב 972."),
    ("numbers", "הסכום הכולל הוא 567 שקלים."),

    # 7. Dates & times (15)
    ("dates_times", "התאריך היום הוא 2026-12-25."),
    ("dates_times", "האירוע יתקיים בתאריך 2026-12-25 בחיפה."),
    ("dates_times", "הטיסה מתוכננת ליום 15/03/2025 בבוקר."),
    ("dates_times", "הלימודים מתחילים בתאריך 01.09.2024 בשמונה."),
    ("dates_times", "הפגישה נקבעה לשעה 14:30 במשרד."),
    ("dates_times", "האוטובוס יוצא בשעה 09:05 מהתחנה."),
    ("dates_times", "התעוררתי מוקדם בשעה 7:00 בבוקר."),
    ("dates_times", "ההרצאה תתחיל בשעה 18:45 בדיוק."),
    ("dates_times", "השיעור מסתיים בשעה 12:15 בצהריים."),
    ("dates_times", "הרכבת האחרונה יוצאת בשעה 23:02 בלילה."),
    ("dates_times", "קבענו להיפגש בשעה 8am בקפה."),
    ("dates_times", "החנות פתוחה עד 5pm כל יום."),
    ("dates_times", "המועד האחרון להגשה הוא 31-01-2026 בשעה 16:00."),
    ("dates_times", "הטיול יצא ביום 2025.06.10 בשעה 06:30."),
    ("dates_times", "השידור הישיר יתחיל בשעה 20:10 הערב."),

    # 8. Special lexicon words & loanwords (10)
    ("lexicon", "הפינגוין שחה מהר במים הקרים."),
    ("lexicon", "שלחתי לך הודעה בוואטסאפ לפני דקה."),
    ("lexicon", "שלחתי לו תמונה בוואצאפ הבוקר."),
    ("lexicon", "יאללה בואו נצא כבר לדרך!"),
    ("lexicon", "וולטר כתב מכתב ארוך לחברים שלו."),
    ("lexicon", "הוא אמר וואלה איזה רעיון מצוין."),
    ("lexicon", "אכלנו סושי טרי עם מעט וסאבי חריף."),
    ("lexicon", "פינגוין קטן עמד על הקרחון."),
    ("lexicon", "יאללה חברים, מתחילים את המשחק!"),
    ("lexicon", "הודעת וואטסאפ חדשה הגיעה לטלפון."),

    # 9. Punctuation, hyphens, maqaf, questions, exclamations, pointed text (25)
    ("punct_edge", "מה שלומך?"),
    ("punct_edge", "איזה יום נפלא!"),
    ("punct_edge", "כן, בהחלט, אני מסכים איתך."),
    ("punct_edge", "אחת, שתיים, שלוש!"),
    ("punct_edge", "בית-ספר חדש נפתח בשכונה."),
    ("punct_edge", "בית־ספר יסודי קרוב לבית שלנו."),
    ("punct_edge", "תל-אביב היא עיר ללא הפסקה."),
    ("punct_edge", "האם תוכל לעזור לי? תודה רבה!"),
    ("punct_edge", "שלום! מה קורה? הכל בסדר."),
    ("punct_edge", "רגע... תן לי לחשוב על זה."),
    ("punct_edge", "הוא שאל: מתי נגיע?"),
    ("punct_edge", "הספר (מהדורה חדשה) נמצא על המדף."),
    ("punct_edge", "שָׁלוֹם עוֹלָם!"),
    ("punct_edge", "הַיְּלָדִים אָהֲבוּ אֶת הַסִּפּוּר."),
    ("punct_edge", "תּוֹדָה רַבָּה עַל הַכֹּל."),
    ("punct_edge", "שלום"),
    ("punct_edge", "תודה"),
    ("punct_edge", "בבקשה"),
    ("punct_edge", "סליחה"),
    ("punct_edge", "להתראות"),
    ("punct_edge", "מה חדש בעבודה, בבית ובלימודים?"),
    ("punct_edge", "לאט-לאט ובטוח מגיעים למטרה."),
    ("punct_edge", "היום, מחר ומחרתיים יהיה שמשי."),
    ("punct_edge", "צעד קטן לאדם, צעד גדול לאנושות."),
    ("punct_edge", "כך נשמע הקול בעברית במערכת הקריאה."),
]


def to_ids(phonemes: str, id_map: dict) -> list[int]:
    def map_val(k):
        v = id_map[k]
        return v if isinstance(v, list) else [v]

    pad = map_val("_")
    ids = []
    ids.extend(map_val("^"))
    ids.extend(pad)
    for ch in phonemes:
        if ch in id_map:
            ids.extend(map_val(ch))
            ids.extend(pad)
    ids.extend(map_val("$"))
    return ids


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--model", required=True)
    ap.add_argument("--config", required=True)
    ap.add_argument("-o", "--out", default="spike/phonikud-parity/corpus.json")
    args = ap.parse_args()

    assert len(SENTENCES) == 200, f"expected 200 sentences, got {len(SENTENCES)}"

    cfg = json.load(open(args.config, encoding="utf-8"))
    raw_map = cfg["phoneme_id_map"]
    id_map = {k: (v if isinstance(v, list) else [v]) for k, v in raw_map.items()}

    # Use ORT_ENABLE_BASIC so the INT8 reference matches unfused PyTorch/ONNX
    # semantics deterministically across ONNX Runtime versions (1.22.1 and 1.32.0
    # agree on 200/200 sentences under BASIC, whereas EXTENDED/ALL INT8 fusion
    # drifts across ORT versions and degrades Hebrew stress/gender accuracy).
    so = ort.SessionOptions()
    so.graph_optimization_level = ort.GraphOptimizationLevel.ORT_ENABLE_BASIC
    so.intra_op_num_threads = 4
    session = ort.InferenceSession(args.model, sess_options=so, providers=["CPUExecutionProvider"])
    model = Phonikud.from_session(session)
    entries = []
    for idx, (cat, text) in enumerate(SENTENCES):
        vocalized = model.add_diacritics(text)
        phonemes = phonemize(vocalized)
        ids = to_ids(phonemes, id_map)
        entries.append({
            "index": idx,
            "category": cat,
            "text": text,
            "vocalized": vocalized,
            "phonemes": phonemes,
            "ids": ids,
        })

    doc = {
        "source": "phonikud-onnx + phonikud (Python upstream reference)",
        "model_metadata": model.get_metadata(),
        "count": len(entries),
        "id_map": id_map,
        "entries": entries,
    }
    with open(args.out, "w", encoding="utf-8") as f:
        json.dump(doc, f, ensure_ascii=False, indent=2)
        f.write("\n")
    sys.stderr.write(f"wrote {len(entries)} sentences to {args.out}\n")


if __name__ == "__main__":
    main()
