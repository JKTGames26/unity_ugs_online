using System.Threading.Tasks;

/// <summary>レートマッチで、対戦相手が見つかった時の結果。</summary>
public class RateMatchResult
{
    public bool ok;                  // 対戦相手が見つかったか
    public bool cancelled;           // 自分で、やめたか(okがfalseの時だけ)
    public bool isHost;
    public int spawnIndex;           // 決闘の立ち位置の番号(両者で同じ)
    public string opponentName = "";
    public string opponentAvatarId = "";
    public int opponentRating;
    public int opponentWinStreak;

    public static RateMatchResult Fail(bool cancelled = false) => new RateMatchResult { ok = false, cancelled = cancelled };
}

/// <summary>
/// レートマッチの「相手探し」の窓口。同じくらいのレートの、待っている人を探し、
/// いなければ、自分が待つ。時間内に見つからなければ、失敗で返す(その時は、CPUと対戦する)。
/// 見つかった後の決闘中の通信は、IDuelChannel(ルームマッチと同じ)を使う。
/// </summary>
public interface IRateMatchService
{
    /// <summary>相手を探す。見つかる・時間切れ・キャンセルのどれかで、終わる。</summary>
    Task<RateMatchResult> FindRateMatchAsync(int myRating, float timeoutSeconds);

    /// <summary>探すのをやめる(FindRateMatchAsyncが、cancelled=trueで終わる)。</summary>
    void CancelRateMatch();
}
