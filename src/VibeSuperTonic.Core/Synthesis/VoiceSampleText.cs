namespace VibeSuperTonic.Core.Synthesis;

/// <summary>
/// Language-appropriate sample and calibration probe sentences shared by the
/// Voices tab (Sample), Tune tab (Save &amp; Test), and per-language engine tools.
///
/// <para>A Hebrew or Japanese voice sampled with English Latin text either
/// skips characters or sounds broken; mapping the primary ISO 639-1 tag to a
/// natural short sentence in that script lets every language test honestly.</para>
/// </summary>
public static class VoiceSampleText
{
    public const string DefaultSample = "Hello. This is VibeSuperTonic reading aloud.";
    public const string DefaultTuneTest = "This is how the voice sounds at these settings.";

    /// <summary>Short preview sentence for a voice's language tag (e.g. <c>"he_IL"</c>, <c>"he"</c>, <c>"en_US"</c>).</summary>
    public static string ForLanguage(string? languageCode, bool tuneTest = false)
    {
        string? primary = NormalizePrimary(languageCode);
        if (primary is null)
            return tuneTest ? DefaultTuneTest : DefaultSample;

        return primary switch
        {
            "he" or "iw" => tuneTest
                ? "כך נשמע הקול עם ההגדרות הנוכחיות של המערכת."
                : "שלום, כך נשמע הקול בעברית במערכת הקריאה.",
            "yi" => tuneTest
                ? "אַזוי קלינגט די שטים מיט די איצטיקע אײַנשטעלונגען."
                : "שלום עליכם, דאָס איז אַ מוסטער פֿון דער שטים.",
            "ar" => tuneTest
                ? "هكذا يبدو الصوت بهذه الإعدادات الحالية."
                : "مرحبا، هذا نموذج لقراءة النص باللغة العربية.",
            "de" => tuneTest
                ? "So klingt die Stimme mit diesen Einstellungen."
                : "Hallo, dies ist eine kurze Hörprobe dieser Stimme.",
            "fr" => tuneTest
                ? "Voici comment la voix sonne avec ces réglages."
                : "Bonjour, ceci est un court extrait de cette voix.",
            "es" => tuneTest
                ? "Así suena la voz con esta configuración."
                : "Hola, esta es una breve muestra de esta voz.",
            "pt" => tuneTest
                ? "É assim que a voz soa com estas configurações."
                : "Olá, esta é uma pequena amostra desta voz.",
            "it" => tuneTest
                ? "Ecco come suona la voce con queste impostazioni."
                : "Ciao, questo è un breve esempio di questa voce.",
            "ru" => tuneTest
                ? "Так звучит голос с текущими настройками."
                : "Привет, это короткий пример звучания этого голоса.",
            "uk" => tuneTest
                ? "Так звучить голос із поточними налаштуваннями."
                : "Привіт, це короткий приклад звучання цього голосу.",
            "pl" => tuneTest
                ? "Tak brzmi głos przy obecnych ustawieniach."
                : "Cześć, to jest krótka próbka tego głosu.",
            "nl" => tuneTest
                ? "Zo klinkt de stem met deze instellingen."
                : "Hallo, dit is een kort voorbeeld van deze stem.",
            "tr" => tuneTest
                ? "Ses bu ayarlarla böyle duyuluyor."
                : "Merhaba, bu sesin kısa bir örneğidir.",
            "zh" => tuneTest
                ? "这是当前设置下的语音效果。"
                : "你好，这是一段简短的语音示例。",
            "ja" => tuneTest
                ? "現在の設定では、この声はこのように聞こえます。"
                : "こんにちは、これは音声の短いサンプルです。",
            "ko" => tuneTest
                ? "현재 설정에서는 목소리가 이렇게 들립니다."
                : "안녕하세요, 이 목소리의 짧은 예시입니다.",
            "hi" => tuneTest
                ? "इन सेटिंग्स के साथ यह आवाज़ ऐसी सुनाई देती है।"
                : "नमस्ते, यह इस आवाज़ का एक छोटा उदाहरण है।",
            "en" => tuneTest ? DefaultTuneTest : DefaultSample,
            _ => tuneTest ? DefaultTuneTest : DefaultSample,
        };
    }

    /// <summary>
    /// Minimal single-word warmup prompt in the voice's native script so startup GPU/phonemizer
    /// warmup produces non-empty phonemes across every supported engine and language.
    /// </summary>
    public static string WarmupWordForLanguage(string? languageCode) =>
        NormalizePrimary(languageCode) switch
        {
            "he" or "iw" or "yi" => "שלום",
            "ar" => "مرحبا",
            "ru" or "uk" => "Привет",
            "zh" or "cmn" => "你好",
            "ja" => "こんにちは",
            "ko" => "안녕",
            "hi" => "नमस्ते",
            _ => "Hi.",
        };

    /// <summary>Extract the lowercase primary ISO 639-1 tag from codes like <c>"he_IL"</c>, <c>"en-GB"</c>, <c>"he"</c>.</summary>
    public static string? NormalizePrimary(string? languageCode)
    {
        if (string.IsNullOrWhiteSpace(languageCode)) return null;
        string s = languageCode.Trim();
        int sep = s.IndexOfAny(['_', '-']);
        string primary = sep > 0 ? s[..sep] : s;
        return primary.Length >= 2 ? primary.ToLowerInvariant() : null;
    }
}
