//! Thin C-ABI wrapper around `polyg2p` (Apache-2.0, zero eSpeak / GPL).
//!
//! Exposes exactly four C functions for C# `SafeHandle` P/Invoke:
//!   - `polyg2p_create(data_dir)`
//!   - `polyg2p_phonemize(handle, text, lang)`
//!   - `polyg2p_free_string(ptr)`
//!   - `polyg2p_destroy(handle)`
//!
//! Dispatches only the 6 BlueTTS V3 `polyg2p` languages (`en`, `es`, `es-419`, `it`,
//! `de`, `ru`; Hebrew uses `RenikudPlus`) directly through unmodified upstream `polyg2p`
//! modules at pinned commit `cbb613499adcda2d3039861c7d347c902e60fbd0`. Avoiding the
//! 16 unused language engines lets LTO strip ~1.5 MiB of dead static tables and keeps
//! `libpolyg2p.so` comfortably under the 4 MiB release budget while remaining 100%
//! output-identical to `polyg2p::G2p::phonemize`.

use std::ffi::{CStr, CString, c_char};
use std::path::PathBuf;
use std::ptr;
use std::sync::{Arc, OnceLock};

use polyg2p::text::Tok;
use polyg2p::{Lang, Out, de, en, es, fold, it, norm, num, ru, spell, text};

const TLD: &[&str] = &[
    "com", "org", "net", "edu", "gov", "io", "co", "de", "fr", "it", "es", "uk", "nl", "ru",
    "info", "eu", "ch", "at", "br", "pt", "se", "pl", "cz", "il", "tv", "me", "ai", "dev", "app",
    "html", "htm", "php", "pdf", "jpg", "png", "txt", "mp3", "mp4", "zip", "exe", "js", "py", "rs",
];

/// Opaque handle returned by `polyg2p_create` and freed by `polyg2p_destroy`.
///
/// All internal language tables are `OnceLock`-guarded, so `Polyg2pHandle` is
/// `Send + Sync` and safe for concurrent `polyg2p_phonemize` calls across threads.
pub struct Polyg2pHandle {
    data_dir: Option<PathBuf>,
    en: OnceLock<Arc<en::English>>,
    de: OnceLock<de::German>,
    it: OnceLock<it::Italian>,
    ru: OnceLock<ru::Russian>,
}

// Compile-time proof that concurrent phonemize calls across threads are sound.
const _: fn() = || {
    fn assert_send_sync<T: Send + Sync>() {}
    assert_send_sync::<Polyg2pHandle>();
};

impl Polyg2pHandle {
    fn new(data_dir: Option<PathBuf>) -> Self {
        Self {
            data_dir,
            en: OnceLock::new(),
            de: OnceLock::new(),
            it: OnceLock::new(),
            ru: OnceLock::new(),
        }
    }

    fn file(&self, name: &str) -> Option<PathBuf> {
        let p = self.data_dir.as_ref()?.join(name);
        p.exists().then_some(p)
    }

    fn english_arc(&self) -> &Arc<en::English> {
        self.en.get_or_init(|| {
            // BlueV3 release labels were generated with POLYG2P_EN_MODEL=large
            // (en-large.g2p). Prefer en-large.g2p when present unless the caller
            // explicitly asks for the small model via POLYG2P_EN_MODEL=small.
            let prefer_small = std::env::var("POLYG2P_EN_MODEL")
                .is_ok_and(|v| v.eq_ignore_ascii_case("small"));
            let model = if prefer_small {
                self.file("en.g2p")
            } else {
                self.file("en-large.g2p").or_else(|| self.file("en.g2p"))
            };
            Arc::new(en::English::load(self.file("en.lex").as_deref(), model.as_deref()))
        })
    }

    fn english(&self) -> &en::English {
        self.english_arc().as_ref()
    }

    fn german(&self) -> &de::German {
        self.de.get_or_init(|| {
            // BlueTTS uses rules-only German (never load CC-BY-SA de.lex even if present).
            de::German::load(None, self.file("de.g2p").as_deref())
        })
    }

    fn italian(&self) -> &it::Italian {
        self.it.get_or_init(|| {
            // BlueTTS uses rules-only Italian (never load CC-BY-SA it.lex even if present).
            it::Italian::load(None)
        })
    }

    fn russian(&self) -> &ru::Russian {
        self.ru.get_or_init(|| {
            let en_engine = Arc::clone(self.english_arc());
            ru::Russian::load(self.data_dir.as_deref()).with_latin(move |w| {
                let outs = Vec::new();
                en_engine.word(w, &outs)
            })
        })
    }

    fn phonemize(&self, text_in: &str, lang: Lang) -> String {
        if text_in.contains('[') {
            if let Some(out) = self.phonemize_with_tags(text_in, lang) {
                return out;
            }
        }
        let out = self.phonemize_plain(text_in, lang.base());
        match lang {
            Lang::EsLa => es::latin_american(&out),
            _ => out,
        }
    }

    fn phonemize_with_tags(&self, text_in: &str, lang: Lang) -> Option<String> {
        let mut parts: Vec<String> = Vec::new();
        let mut rest = text_in;
        let mut found = false;
        while let Some(a) = rest.find('[') {
            let Some(len) = rest[a..].find(']') else {
                break;
            };
            let tag = &rest[a..a + len + 1];
            let inner = &tag[1..tag.len() - 1];
            if inner.is_empty()
                || inner.len() > 40
                || !inner
                    .chars()
                    .all(|c| c.is_alphanumeric() || matches!(c, ' ' | '_' | '-' | '.' | '\''))
            {
                break;
            }
            found = true;
            let before = self.phonemize(rest[..a].trim(), lang);
            if !before.is_empty() {
                parts.push(before);
            }
            rest = &rest[a + len + 1..];
            let punct: String = rest
                .chars()
                .take_while(|c| text::KEPT_PUNCT.contains(c))
                .collect();
            rest = &rest[punct.len()..];
            parts.push(format!("{tag}{punct}"));
        }
        if !found {
            return None;
        }
        let after = self.phonemize(rest.trim(), lang);
        if !after.is_empty() {
            parts.push(after);
        }
        Some(parts.join(" "))
    }

    fn phonemize_plain(&self, text_in: &str, lang: Lang) -> String {
        if lang == Lang::Ru {
            return self.russian().phonemize(text_in);
        }
        let toks = text::tokenize(text_in);
        let mut outs: Vec<Out> = Vec::with_capacity(toks.len());
        let mut words: Vec<String> = Vec::new();
        let mut skip = 0usize;
        let next_word = |i: usize| -> Option<&str> {
            toks[i..]
                .iter()
                .find_map(|t| match t {
                    Tok::Word(w) => Some(w.as_str()),
                    Tok::Sep => None,
                    _ => Some(""),
                })
                .filter(|w| !w.is_empty())
        };
        for (ti, t) in toks.iter().enumerate() {
            if ti < skip {
                continue;
            }
            match t {
                Tok::Word(w)
                    if lang == Lang::En
                        && w == "St"
                        && toks.get(ti + 1) == Some(&Tok::Punct('.')) =>
                {
                    let nw = next_word(ti + 2);
                    let saint =
                        nw.is_some_and(|w| w.chars().next().is_some_and(|c| c.is_uppercase()));
                    if saint {
                        self.push_word(&mut outs, w, lang);
                    } else {
                        self.push_word(&mut outs, "street", lang);
                        if nw.is_some() {
                            skip = ti + 2;
                        }
                    }
                }
                Tok::Word(w)
                    if toks.get(ti + 1) == Some(&Tok::Punct('.')) && {
                        let lw = w.to_lowercase();
                        let two = match (toks.get(ti + 2), toks.get(ti + 3)) {
                            (Some(Tok::Word(b)), after) => {
                                let key = format!("{lw}.{}", b.to_lowercase());
                                norm::abbrev(lang, &key).map(|x| {
                                    (
                                        x,
                                        if after == Some(&Tok::Punct('.')) {
                                            ti + 4
                                        } else {
                                            ti + 3
                                        },
                                    )
                                })
                            }
                            _ => None,
                        };
                        let one = norm::abbrev(lang, &lw).map(|x| (x, ti + 2));
                        if let Some((full, end)) = two.or(one) {
                            for part in full.split(' ') {
                                self.push_word(&mut outs, part, lang);
                            }
                            let key = if end == ti + 2 {
                                lw.clone()
                            } else {
                                format!(
                                    "{lw}.{}",
                                    match &toks[ti + 2] {
                                        Tok::Word(b) => b.to_lowercase(),
                                        _ => String::new(),
                                    }
                                )
                            };
                            let cap_next = next_word(end)
                                .is_some_and(|w| w.chars().next().is_some_and(|c| c.is_uppercase()));
                            let title = norm::is_title(lang, &key);
                            let keep_dot = next_word(end).is_none()
                                || cap_next
                                    && (norm::sentence_final(&key) || lang != Lang::De && !title);
                            skip = if keep_dot { end - 1 } else { end };
                            true
                        } else {
                            false
                        }
                    } => {}
                Tok::Word(w) => self.push_word(&mut outs, w, lang),
                Tok::Sym(c)
                    if num::is_currency(*c) && matches!(toks.get(ti + 1), Some(Tok::Num(_))) =>
                {
                    if let Some(Tok::Num(n)) = toks.get(ti + 1) {
                        words.clear();
                        num::currency(*c, n, lang, &mut words);
                        for w in words.drain(..) {
                            self.push_word(&mut outs, &w, lang);
                        }
                        skip = ti + 2;
                    }
                }
                Tok::Num(n) => {
                    let next = toks[ti + 1..].iter().find_map(|t| match t {
                        Tok::Word(w) => Some(w.as_str()),
                        Tok::Sym(_) | Tok::Punct(_) => Some(""),
                        _ => None,
                    });
                    let prev = outs
                        .last()
                        .map(|o| o.src.as_str())
                        .unwrap_or("")
                        .to_string();
                    words.clear();
                    let month_after = toks.get(ti + 1) == Some(&Tok::Punct('.'))
                        && next_word(ti + 2)
                            .is_some_and(|w| norm::is_month(lang, &w.to_lowercase()));
                    if month_after
                        && n.chars().all(|c| c.is_ascii_digit())
                        && n.len() <= 2
                        && lang == Lang::De
                    {
                        let d: u128 = n.parse().unwrap_or(0);
                        words.push(norm::de_ordinal(d, norm::de_dative(&prev)));
                        skip = ti + 2;
                    } else {
                        num::expand(n, lang, &prev, next.unwrap_or(""), &mut words);
                    }
                    if lang == Lang::De && words.iter().any(|w| w == "Uhr") {
                        if let Some(k) = toks[ti + 1..]
                            .iter()
                            .position(|t| !matches!(t, Tok::Sep))
                        {
                            if matches!(&toks[ti + 1 + k], Tok::Word(w) if w.eq_ignore_ascii_case("uhr"))
                            {
                                skip = ti + 2 + k;
                            }
                        }
                    }
                    for w in words.drain(..) {
                        self.push_word(&mut outs, &w, lang);
                    }
                }
                Tok::Sym(c) => {
                    if let Some(ws) = num::symbol(*c, lang) {
                        for w in ws.split(' ') {
                            self.push_word(&mut outs, w, lang);
                        }
                    }
                }
                Tok::Punct('.')
                    if ti > 0
                        && matches!(toks[ti - 1], Tok::Word(_))
                        && matches!(toks.get(ti + 1), Some(Tok::Word(w)) if {
                            let w = w.to_lowercase();
                            let prev = outs.last().map(|o| o.src.as_str()).unwrap_or("");
                            prev == "www" || TLD.contains(&w.as_str())
                        }) =>
                {
                    let dot = match lang {
                        Lang::En => "dot",
                        Lang::De => "Punkt",
                        Lang::Es | Lang::It => "punto",
                        _ => "dot",
                    };
                    self.push_word(&mut outs, dot, lang);
                }
                Tok::Punct(p) => {
                    if let Some(o) = outs.last_mut() {
                        if !o.punct.is_empty() && *p == '.' && o.punct.ends_with('.') {
                            continue;
                        }
                        o.punct.push(*p);
                        o.pause_after = true;
                    }
                }
                Tok::Sep => {}
            }
        }
        match lang {
            Lang::Es | Lang::EsLa => es::join(&mut outs),
            Lang::En => self.english().join(&mut outs),
            Lang::It => it::join(&mut outs),
            Lang::De | Lang::Ru => {}
            _ => {}
        }
        let mut s = String::with_capacity(text_in.len() * 2);
        for o in &outs {
            if o.ph.is_empty() {
                if !o.punct.is_empty() {
                    s.push_str(&o.punct);
                }
                continue;
            }
            if !s.is_empty() && !o.src.is_empty() && !o.ph.starts_with('\u{0}') {
                s.push(' ');
            }
            s.push_str(o.ph.trim_start_matches('\u{0}'));
            s.push_str(&o.punct);
        }
        fold::fold(s.trim())
    }

    fn push_word(&self, outs: &mut Vec<Out>, w: &str, lang: Lang) {
        if w.eq_ignore_ascii_case("www") {
            let ph = if lang == Lang::En {
                Some("dˌʌbəljuːdˌʌbəljuːdˈʌbəljuː".to_string())
            } else {
                spell::spell("WWW", lang)
            };
            if let Some(ph) = ph {
                outs.push(Out {
                    ph,
                    punct: String::new(),
                    pause_after: false,
                    src: "www".into(),
                });
                return;
            }
        }
        let lw = w.to_lowercase();
        let single_letter = w.chars().count() == 1
            && w.chars().next().is_some_and(|c| {
                c.is_ascii_uppercase() && !"AEIOUY".contains(c)
                    || c.is_lowercase()
                        && !"aeiouyàèìòùáéíóúâêôäöüãõ".contains(c)
                        && matches!(lang, Lang::Es | Lang::It | Lang::De)
            });
        if lang != Lang::En && (spell::is_acronym(w) || single_letter) {
            if let Some(ph) = spell::spell(w, lang) {
                outs.push(Out {
                    ph,
                    punct: String::new(),
                    pause_after: false,
                    src: lw,
                });
                return;
            }
        }
        let ph = match lang {
            Lang::Es | Lang::EsLa => es::word(&lw),
            Lang::En => self.english().word(w, outs),
            Lang::It => self.italian().word(&lw),
            Lang::De => self.german().word(w),
            Lang::Ru => self.russian().phonemize(w),
            _ => String::new(),
        };
        outs.push(Out {
            ph,
            punct: String::new(),
            pause_after: false,
            src: lw,
        });
    }
}

#[cfg(unix)]
fn parse_path(cstr: &CStr) -> Option<PathBuf> {
    use std::ffi::OsStr;
    use std::os::unix::ffi::OsStrExt;
    let bytes = cstr.to_bytes();
    if bytes.is_empty() {
        return None;
    }
    Some(PathBuf::from(OsStr::from_bytes(bytes)))
}

#[cfg(not(unix))]
fn parse_path(cstr: &CStr) -> Option<PathBuf> {
    let s = cstr.to_str().ok()?;
    if s.is_empty() {
        return None;
    }
    Some(PathBuf::from(s))
}

fn parse_lang(s: &str) -> Option<Lang> {
    match s.to_ascii_lowercase().as_str() {
        "en" | "en-us" | "en_us" | "eng" => Some(Lang::En),
        "es" | "es-es" | "spa" => Some(Lang::Es),
        "es-419" | "es-la" | "es-mx" | "es-ar" | "es-us" | "es-co" | "es-cl" | "es-pe"
        | "es-ve" | "es-419-sys" => Some(Lang::EsLa),
        "it" | "it-it" | "ita" => Some(Lang::It),
        "de" | "ge" | "de-de" | "deu" | "ger" => Some(Lang::De),
        "ru" | "ru-ru" | "rus" => Some(Lang::Ru),
        _ => None,
    }
}

/// Create a new `polyg2p` instance.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn polyg2p_create(data_dir: *const c_char) -> *mut Polyg2pHandle {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let dir = if data_dir.is_null() {
            None
        } else {
            let cstr = unsafe { CStr::from_ptr(data_dir) };
            if cstr.to_bytes().is_empty() {
                None
            } else {
                match parse_path(cstr) {
                    Some(p) => Some(p),
                    None => return ptr::null_mut(),
                }
            }
        };

        Box::into_raw(Box::new(Polyg2pHandle::new(dir)))
    }))
    .unwrap_or(ptr::null_mut())
}

/// Phonemize UTF-8 `text` in language `lang` (`en`, `es`, `es-419`, `it`, `de`, `ru`).
///
/// Returns a newly allocated NUL-terminated UTF-8 string that MUST be freed with
/// `polyg2p_free_string`. Returns null on null pointer, invalid UTF-8, unknown language,
/// or any caught internal panic (e.g., corrupted `.lex`/`.g2p` data file).
#[unsafe(no_mangle)]
pub unsafe extern "C" fn polyg2p_phonemize(
    handle: *const Polyg2pHandle,
    text_ptr: *const c_char,
    lang_ptr: *const c_char,
) -> *mut c_char {
    if handle.is_null() || text_ptr.is_null() || lang_ptr.is_null() {
        return ptr::null_mut();
    }

    std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
        let g2p = unsafe { &*handle };

        let lang_str = match unsafe { CStr::from_ptr(lang_ptr) }.to_str() {
            Ok(s) => s,
            Err(_) => return ptr::null_mut(),
        };
        let Some(lang) = parse_lang(lang_str) else {
            return ptr::null_mut();
        };

        let text_str = match unsafe { CStr::from_ptr(text_ptr) }.to_str() {
            Ok(s) => s,
            Err(_) => return ptr::null_mut(),
        };

        let mut ipa = g2p.phonemize(text_str, lang);
        if ipa.as_bytes().contains(&0) {
            ipa.retain(|c| c != '\0');
        }

        match CString::new(ipa) {
            Ok(cstr) => cstr.into_raw(),
            Err(_) => ptr::null_mut(),
        }
    }))
    .unwrap_or(ptr::null_mut())
}

/// Free a string previously returned by `polyg2p_phonemize`. Safe to call with null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn polyg2p_free_string(ptr: *mut c_char) {
    if !ptr.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            drop(CString::from_raw(ptr));
        }));
    }
}

/// Destroy a handle created by `polyg2p_create`. Safe to call with null.
#[unsafe(no_mangle)]
pub unsafe extern "C" fn polyg2p_destroy(handle: *mut Polyg2pHandle) {
    if !handle.is_null() {
        let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| unsafe {
            drop(Box::from_raw(handle));
        }));
    }
}
