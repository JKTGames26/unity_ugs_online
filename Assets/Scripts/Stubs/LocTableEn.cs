using System.Collections.Generic;

/// <summary>
/// 【簡易版】実際のゲームでは、日本語の文 → 英語の文の、大きな翻訳表です。
/// このキットでは空にしてあるので、Loc.T は日本語の文をそのまま返します。
/// 英語表示が欲しい時は、「日本語の文, 英語の文」の組を足してください。
/// </summary>
public static class LocTableEn
{
    public static readonly Dictionary<string, string> Map = new Dictionary<string, string>
    {
        // { "パスワードが違います", "Wrong password." },
    };

    /// <summary>照合用。空白・全角半角の違いを無視した版(Loc.Norm でそろえたキー)。</summary>
    public static readonly Dictionary<string, string> Normalized = BuildNormalized();

    private static Dictionary<string, string> BuildNormalized()
    {
        var d = new Dictionary<string, string>();
        foreach (var kv in Map)
        {
            string k = Loc.Norm(kv.Key);
            if (k.Length > 0 && !d.ContainsKey(k)) d[k] = kv.Value;
        }
        return d;
    }
}
