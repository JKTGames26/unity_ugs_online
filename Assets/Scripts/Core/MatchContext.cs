/// <summary>
/// 「これから戦う相手」の情報を、TitleScene(マッチング・VS画面)から
/// DuelSceneへ受け渡すための入れ物。シーンをまたぐのでstatic。
///
/// 今は疑似マッチングなので、TitleControllerがランダムに決めてここへ入れる。
/// マルチプレイ実装後は、サーバーから届いた相手の名前・アバターidを入れるだけでよい。
/// </summary>
public static class MatchContext
{
    public static string OpponentName = "";
    public static string OpponentAvatarId = "";

    /// <summary>
    /// 決闘を始める位置の候補の番号。-1ならDuelScene側でランダムに決める。
    /// マルチプレイでは、両者の画面で同じ場所になるよう、サーバーが決めた番号をここに入れる。
    /// </summary>
    public static int SpawnIndex = -1;

    /// <summary>
    /// ルームマッチ(友達との対戦)の決闘か。trueの時は、レート・ライフ・コインに影響させず、
    /// 決闘のあとは「部屋に戻る」。レートマッチ(マッチング)を始める時は、falseに戻すこと。
    /// </summary>
    public static bool IsRoomMatch = false;

    /// <summary>
    /// レートマッチの対戦相手のレート。レートの増減の計算に使う(0以下なら、自分と同じ扱い)。
    /// 今は疑似マッチングなので、TitleControllerが作って入れる。
    /// </summary>
    public static int OpponentRating = 0;

    /// <summary>対戦相手の連勝数(VS画面に出す)。</summary>
    public static int OpponentWinStreak = 0;

    /// <summary>
    /// レートマッチの相手が、本物の人間か(trueなら、通信で対戦し、決闘のあとに、部屋を片付ける)。
    /// falseなら、CPUが相手。
    /// </summary>
    public static bool IsOnlineRate = false;

    public static void Clear()
    {
        OpponentName = "";
        OpponentAvatarId = "";
        SpawnIndex = -1;
        IsRoomMatch = false;
        OpponentRating = 0;
        OpponentWinStreak = 0;
        IsOnlineRate = false;
    }
}
