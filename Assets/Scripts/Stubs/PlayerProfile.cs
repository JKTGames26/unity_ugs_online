using UnityEngine;

/// <summary>
/// 【簡易版】実際のゲームでは、アバター選択や名前の検証も持つ大きなクラスです。
/// このキットのコードが使う2つの値(名前・アバターid)だけを、PlayerPrefsで持つ最小版にしています。
/// 自分のゲームに組み込む時は、自分のプレイヤー情報クラスに置き換えてください。
/// </summary>
public static class PlayerProfile
{
    private const string NameKey = "PlayerName";
    private const string AvatarKey = "PlayerAvatarId";

    public static string PlayerName
    {
        get => PlayerPrefs.GetString(NameKey, "");
        set { PlayerPrefs.SetString(NameKey, value); PlayerPrefs.Save(); }
    }

    /// <summary>相手に送る、アバターを表す文字列(画像そのものは送らない)。</summary>
    public static string AvatarId
    {
        get => PlayerPrefs.GetString(AvatarKey, "");
        set { PlayerPrefs.SetString(AvatarKey, value); PlayerPrefs.Save(); }
    }
}
