using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 翻訳の窓口。日本語の文を「キー」にして、英語の表(LocTableEn)から探す。
///   Loc.T("勝利!")                          → 英語の時は "Victory!"、日本語の時はそのまま
///   Loc.F("レート: {0}", rating)            → 翻訳してから、{0}に値を入れる
/// 表に無い文は、日本語のまま出る(落ちない)。表に無い文は、Console に1度だけ出る。
/// </summary>
public static class Loc
{
    public const string Ja = "ja";
    public const string En = "en";

    private const string KeyLanguage = "Language";
    private const string KeyChosen = "LanguageChosen";

    private static string current;
    private static readonly HashSet<string> reportedMissing = new HashSet<string>();

    /// <summary>言語が切り替わった時。画面の文字を、更新し直す。</summary>
    public static event Action LanguageChanged;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStatics()
    {
        current = null;
        LanguageChanged = null;
        reportedMissing.Clear();
    }

    // PlayerPrefsはメインスレッド専用なので、最初にここで言語を読み込んでおく(広告の通知など別スレッドからの呼び出し対策)
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Preload()
    {
        string unused = Language; // 読み込むだけ
    }

    /// <summary>今の言語("ja" か "en")。</summary>
    public static string Language
    {
        get
        {
            if (current == null)
            {
                current = PlayerPrefs.GetString(KeyLanguage, Ja);
                if (current != En) current = Ja;
            }
            return current;
        }
    }

    public static bool IsEnglish { get { return Language == En; } }

    /// <summary>プレイヤーが、言語を選んだことがあるか(初回起動の判定)。</summary>
    public static bool HasChosen { get { return PlayerPrefs.GetInt(KeyChosen, 0) == 1; } }

    public static void SetLanguage(string lang)
    {
        if (lang != En) lang = Ja;
        bool changed = current != lang;
        current = lang;
        PlayerPrefs.SetString(KeyLanguage, lang);
        PlayerPrefs.SetInt(KeyChosen, 1);
        PlayerPrefs.Save();
        if (changed && LanguageChanged != null) LanguageChanged.Invoke();
    }

    /// <summary>日本語の文を、今の言語にして返す。</summary>
    public static string T(string ja)
    {
        if (string.IsNullOrEmpty(ja) || !IsEnglish) return ja;
        string en;
        if (LocTableEn.Map.TryGetValue(ja, out en)) return en;
        // 前後に空白・改行が付いている場合は、外して探して、付け直す
        string core = ja.Trim();
        if (core.Length > 0 && core.Length != ja.Length && LocTableEn.Map.TryGetValue(core, out en))
        {
            int start = ja.IndexOf(core, System.StringComparison.Ordinal);
            return ja.Substring(0, start) + en + ja.Substring(start + core.Length);
        }
        // 全角・半角、空白、改行、「…」と「...」などの違いを無視して探す
        if (LocTableEn.Normalized.TryGetValue(Norm(ja), out en)) return en;
        ReportMissing(ja);
        return ja;
    }

    /// <summary>表の照合用に、文字を正規化する(空白・改行・見えない文字を消し、全角を半角にそろえる)。</summary>
    public static string Norm(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        try { s = s.Normalize(System.Text.NormalizationForm.FormKC); } catch (System.Exception) { }
        s = s.Replace("…", "...").Replace("\uFF1F", "?").Replace("\uFF01", "!");
        var sb = new System.Text.StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (char.IsWhiteSpace(c) || c == '\u200b' || c == '\u200c' || c == '\u200d' || c == '\ufeff') continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>翻訳してから、string.Format で値を入れる。</summary>
    public static string F(string jaFormat, params object[] args)
    {
        string fmt = T(jaFormat);
        try { return string.Format(fmt, args); }
        catch (FormatException) { return fmt; }
    }

    /// <summary>表にあるか(AutoLocalizeが使う)。</summary>
    public static bool HasTranslation(string ja)
    {
        if (string.IsNullOrEmpty(ja)) return false;
        return LocTableEn.Map.ContainsKey(ja) || LocTableEn.Map.ContainsKey(ja.Trim())
            || LocTableEn.Normalized.ContainsKey(Norm(ja));
    }

    public static bool ContainsJapanese(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((c >= '぀' && c <= 'ヿ') || (c >= '一' && c <= '鿿')) return true;
        }
        return false;
    }

    /// <summary>表に無い日本語を、1度だけ Console に出す(翻訳の抜けを探すため)。</summary>
    public static void ReportMissing(string ja, string where = null)
    {
        if (!ContainsJapanese(ja)) return;
        if (!reportedMissing.Add(ja)) return;
        Debug.Log("[Loc] 未翻訳: \"" + ja.Replace("\n", "\\n") + "\"" + (where != null ? "  (" + where + ")" : ""));
    }
}
