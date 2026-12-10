using System.Collections.Generic;
using System.Text;

/// <summary>
/// プレイヤー名の、不適切な表現のチェック。
///   NameFilter.IsBad(name)   … 使えない名前か
///   NameFilter.Sanitize(name) … 使えない名前なら「プレイヤー」に置き換えて返す(他のプレイヤーの名前を表示する時に使う)
///
/// 全角・半角、大文字・小文字、ひらがな・カタカナ、空白や記号の混ぜ込み(f.u.c.k など)、
/// 数字による置き換え(sh1t など)を、そろえてから調べる。
/// 完全には防げないので、通報の窓口(お問い合わせ)も用意しておくこと。
///
/// 言葉を足したい時は、下の BadSubstrings(含んでいたらだめ)と BadExact(その言葉だけだとだめ)に足す。
/// 書き方: 英字は小文字、日本語はひらがな(カタカナで書いても、そろえて調べる)。
/// </summary>
public static class NameFilter
{
    // この言葉を「含んでいたら」だめ(ほかの言葉の一部になりにくいもの)
    private static readonly string[] BadSubstrings =
    {
        // 英語
        "fuck", "shit", "bitch", "cunt", "nigg", "fagg", "whore", "slut", "rapist", "nazi", "hitler",
        "pussy", "dildo", "blowjob", "handjob", "bastard", "retard", "porn", "molest", "kkk",
        "suicide", "killyou", "terrorist", "genocide", "cocksuck", "motherf", "asshole", "dickhead",
        // 日本語(ひらがなにそろえて調べる)
        "しんでしまえ", "しねよ", "しねえ", "ころす", "ころされ", "ひとごろし", "じさつ",
        "ちんこ", "ちんぽ", "ちんちん", "まんこ", "せっくす", "いんもう",
        "やりまん", "やりちん", "おなにー", "ぱいおつ", "ちくび", "ぽるの", "れいぷ",
        "きちがい", "きちげえ", "がいじ", "かたわ", "めくら", "つんぼ",
        "なちす", "ひとらー", "きんたま", "うんこ", "くたばれ",
        "死ね", "氏ね", "殺す", "殺し", "自殺", "強姦", "性器", "陰茎", "精子", "売春", "変態", "池沼",
    };

    // その言葉「だけ」の名前だと、だめ(短くて、ほかの言葉に混ざりやすいもの)
    private static readonly HashSet<string> BadExact = new HashSet<string>
    {
        "ass", "sex", "cum", "tit", "tits", "cock", "dick", "anal", "nude", "nudes", "gay", "fag", "kys", "rape", "kill", "pedo", "isis",
        "しね", "くそ", "かす", "ぼけ", "あほ", "ばか", "えた", "ひにん", "ぶらく", "うんち",
    };

    // 数字・記号の置き換え(l33t)
    private static readonly Dictionary<char, char> Leet = new Dictionary<char, char>
    {
        { '0', 'o' }, { '1', 'i' }, { '3', 'e' }, { '4', 'a' }, { '5', 's' }, { '7', 't' }, { '8', 'b' },
        { '@', 'a' }, { '$', 's' }, { '!', 'i' }, { '|', 'i' }, { '+', 't' },
    };

    private static string[] normalizedSubstrings;
    private static HashSet<string> normalizedExact;

    public static bool IsBad(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        EnsureReady();

        // 1) そのまま(数字は数字のまま)
        string plain = Normalize(name, false);
        if (Hit(plain)) return true;

        // 2) 数字・記号を、文字に置き換えて
        string leet = Normalize(name, true);
        if (leet != plain && Hit(leet)) return true;

        return false;
    }

    /// <summary>使えない名前なら、「プレイヤー」に置き換える。ほかの人の名前を画面に出す時に通す。</summary>
    public static string Sanitize(string name)
    {
        if (string.IsNullOrEmpty(name)) return name;
        return IsBad(name) ? Loc.T("プレイヤー") : name;
    }

    private static bool Hit(string s)
    {
        if (s.Length == 0) return false;
        if (normalizedExact.Contains(s)) return true;
        for (int i = 0; i < normalizedSubstrings.Length; i++)
        {
            if (s.Contains(normalizedSubstrings[i])) return true;
        }
        return false;
    }

    private static void EnsureReady()
    {
        if (normalizedSubstrings != null) return;
        var subs = new List<string>();
        foreach (string w in BadSubstrings) { string n = Normalize(w, false); if (n.Length > 0) subs.Add(n); }
        normalizedSubstrings = subs.ToArray();
        var ex = new HashSet<string>();
        foreach (string w in BadExact) { string n = Normalize(w, false); if (n.Length > 0) ex.Add(n); }
        normalizedExact = ex;
    }

    /// <summary>全角→半角、大文字→小文字、カタカナ→ひらがな、空白と記号を消す(必要なら数字を文字に置き換える)。</summary>
    private static string Normalize(string s, bool leet)
    {
        try { s = s.Normalize(NormalizationForm.FormKC); } catch (System.Exception) { }
        s = s.ToLowerInvariant();

        var sb = new StringBuilder(s.Length);
        foreach (char c0 in s)
        {
            char c = c0;
            // カタカナ → ひらがな(「ー」は、そのまま)
            if (c >= 'ァ' && c <= 'ヶ') c = (char)(c - 0x60);

            if (leet && Leet.TryGetValue(c, out char mapped)) c = mapped;

            // 文字と数字だけ残す(空白・記号・絵文字などの混ぜ込みを取り除く)
            if (char.IsLetterOrDigit(c) || c == 'ー') sb.Append(c);
        }
        return sb.ToString();
    }
}
