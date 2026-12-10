using UnityEngine;

/// <summary>
/// プレイヤーのレートを管理する静的クラス。
/// PlayerPrefsに保存するため、シーンをまたいでも、アプリを再起動しても値が保持される。
/// MonoBehaviourではないので、シーンに置く必要はなく、どこからでも RatingManager.CurrentRating
/// のように直接呼び出せる。
/// </summary>
public static class RatingManager
{
    private const string RatingPrefsKey = "PlayerRating";
    private const int DefaultRating = 1500;

    private const string WinStreakPrefsKey = "PlayerWinStreak";

    private const string BestRatingPrefsKey = "PlayerBestRating";
    private const string BestWinStreakPrefsKey = "PlayerBestWinStreak";

    private const string TotalWinsPrefsKey = "PlayerTotalWins";
    private const string TotalLossesPrefsKey = "PlayerTotalLosses";

    /// <summary>レートマッチの通算の勝ち数。この記録を付け始める前の分は、数えられていない。</summary>
    public static int TotalWins => PlayerPrefs.GetInt(TotalWinsPrefsKey, 0);

    /// <summary>レートマッチの通算の負け数。</summary>
    public static int TotalLosses => PlayerPrefs.GetInt(TotalLossesPrefsKey, 0);

    /// <summary>レートマッチの通算対戦回数(勝ち+負け)。</summary>
    public static int TotalMatches => TotalWins + TotalLosses;

    /// <summary>通算の勝率(0〜1)。1戦もしていない時は0。</summary>
    public static float WinRate => TotalMatches > 0 ? TotalWins / (float)TotalMatches : 0f;

    /// <summary>
    /// これまでの最高レート。アバターの解放条件(「レート○○到達」)に使う。
    /// 以前から遊んでいる人も、今のレートは最高として数える。
    /// </summary>
    public static int BestRating => Mathf.Max(PlayerPrefs.GetInt(BestRatingPrefsKey, 0), CurrentRating);

    /// <summary>
    /// これまでの最高連勝数。アバターの解放条件(「○○連勝」)に使う。
    /// 以前から遊んでいる人も、今の連勝数は最高として数える。
    /// </summary>
    public static int BestWinStreak => Mathf.Max(PlayerPrefs.GetInt(BestWinStreakPrefsKey, 0), CurrentWinStreak);

    /// <summary>現在のレート</summary>
    public static int CurrentRating => PlayerPrefs.GetInt(RatingPrefsKey, DefaultRating);

    /// <summary>現在の連勝数(対戦相手の種類に関係なく、連続で勝った回数)。負けた時点で0にリセットされる</summary>
    public static int CurrentWinStreak => PlayerPrefs.GetInt(WinStreakPrefsKey, 0);

    // ---------- レート計算の設定 ----------

    /// <summary>レートの下限。これ以下には下がらない。</summary>
    public const int MinRating = 100;

    private const string LoseStreakPrefsKey = "PlayerLoseStreak";

    /// <summary>今の連敗数。勝つと0に戻る。</summary>
    public static int CurrentLoseStreak => PlayerPrefs.GetInt(LoseStreakPrefsKey, 0);

    /// <summary>結果の内訳。結果画面の表示や、確認用に使う。</summary>
    public struct Result
    {
        public int before, after, delta;
        public int opponentRating;
        public float expected;   // 勝つと見込まれていた確率(0〜1)
        public int k;            // 使ったK値
        public float streakMult; // 連勝・連敗による補正倍率(1なら補正なし)
    }

    /// <summary>期待勝率(Elo)。相手のレートが高いほど、小さくなる。</summary>
    public static float ExpectedScore(int myRating, int opponentRating)
    {
        return 1f / (1f + Mathf.Pow(10f, (opponentRating - myRating) / 400f));
    }

    /// <summary>
    /// K値(1回で動く大きさの基準)。レートが高いほど小さくなって、安定する。
    /// </summary>
    public static int GetK(int rating)
    {
        if (rating < 2000) return 32;
        if (rating < 2400) return 24;
        return 16;
    }

    /// <summary>
    /// 連勝・連敗による補正倍率。    ///  ・3連勝目から、増加が1連勝ごとに+10%(最大+30%)
    ///  ・3連敗目から、減少が1連敗ごとに-10%(最大-30%)
    /// ※引数の連勝・連敗数は、この試合の「前」の数。
    /// </summary>
    private static float GetStreakMultiplier(bool win, int winStreakBefore, int loseStreakBefore)
    {
        if (win)
        {
            int n = winStreakBefore + 1; // この勝ちを含めた連勝数
            return n >= 3 ? 1f + Mathf.Min(0.3f, (n - 2) * 0.1f) : 1f;
        }
        int m = loseStreakBefore + 1;
        return m >= 3 ? 1f - Mathf.Min(0.3f, (m - 2) * 0.1f) : 1f;
    }

    /// <summary>
    /// 勝敗を反映して、レート・連勝数などを更新する。戻り値はレートの増減幅。
    /// opponentRating が 0 以下なら、相手は自分と同じレートとして計算する。
    /// </summary>
    public static int ApplyResult(bool win, int opponentRating)
    {
        return ApplyResultDetailed(win, opponentRating).delta;
    }

    public static Result ApplyResultDetailed(bool win, int opponentRating)
    {
        return ApplyCore(win ? 1f : 0f, opponentRating);
    }

    /// <summary>引き分け(2人とも撃てなかった)。0.5勝として計算する。連勝・連敗は、そのまま。</summary>
    public static Result ApplyDrawDetailed(int opponentRating)
    {
        return ApplyCore(0.5f, opponentRating);
    }

    private static Result ApplyCore(float score, int opponentRating)
    {
        bool win = score > 0.5f;
        bool lose = score < 0.5f;

        int before = CurrentRating;
        if (opponentRating <= 0) opponentRating = before;

        int k = GetK(before);
        float expected = ExpectedScore(before, opponentRating);
        float streakMult = win || lose ? GetStreakMultiplier(win, CurrentWinStreak, CurrentLoseStreak) : 1f;

        float raw = k * (score - expected) * streakMult;
        int delta = Mathf.RoundToInt(raw);
        // 勝って増えない、負けて減らない、ということがないようにする
        if (win && delta < 1) delta = 1;
        if (lose && delta > -1) delta = -1;

        int newRating = Mathf.Max(MinRating, before + delta);
        delta = newRating - before; // 下限で止まった時は、実際の増減に合わせる
        PlayerPrefs.SetInt(RatingPrefsKey, newRating);

        if (win) PlayerPrefs.SetInt(TotalWinsPrefsKey, TotalWins + 1);
        else if (lose) PlayerPrefs.SetInt(TotalLossesPrefsKey, TotalLosses + 1);

        int newStreak = CurrentWinStreak;
        if (win) { newStreak = CurrentWinStreak + 1; PlayerPrefs.SetInt(LoseStreakPrefsKey, 0); }
        else if (lose) { newStreak = 0; PlayerPrefs.SetInt(LoseStreakPrefsKey, CurrentLoseStreak + 1); }
        PlayerPrefs.SetInt(WinStreakPrefsKey, newStreak);

        // 自己最高を更新(下がっても、一度届いた記録は残る)
        if (newRating > PlayerPrefs.GetInt(BestRatingPrefsKey, 0)) PlayerPrefs.SetInt(BestRatingPrefsKey, newRating);
        if (newStreak > PlayerPrefs.GetInt(BestWinStreakPrefsKey, 0)) PlayerPrefs.SetInt(BestWinStreakPrefsKey, newStreak);

        PlayerPrefs.Save();

        return new Result
        {
            before = before, after = newRating, delta = delta, opponentRating = opponentRating,
            expected = expected, k = k, streakMult = streakMult
        };
    }

    // ---------- 対戦の途中で、アプリを終わらせた時の扱い ----------
    // 本物の人との対戦では、負けそうな時にアプリを落として、負けを無かったことにできてしまう。
    // それを防ぐため、決闘が始まった時に「対戦中」の印を付け、結果が出たら外す。
    // 印が残ったまま次に起動したら、敗北として記録する。

    private const string PendingPrefsKey = "PlayerPendingMatchOpp";

    /// <summary>オンライン対戦の決闘が始まった。印を付ける(相手のレートを覚えておく)。</summary>
    public static void BeginPendingMatch(int opponentRating)
    {
        PlayerPrefs.SetInt(PendingPrefsKey, Mathf.Max(1, opponentRating));
        PlayerPrefs.Save();
    }

    /// <summary>結果が出た。印を外す。</summary>
    public static void ClearPendingMatch()
    {
        if (!PlayerPrefs.HasKey(PendingPrefsKey)) return;
        PlayerPrefs.DeleteKey(PendingPrefsKey);
        PlayerPrefs.Save();
    }

    /// <summary>
    /// 前回、対戦の途中で終わっていたら、敗北として記録する。戻り値は、レートの増減(無ければ null)。
    /// </summary>
    public static int? ResolvePendingMatchAsLoss()
    {
        if (!PlayerPrefs.HasKey(PendingPrefsKey)) return null;
        int opp = PlayerPrefs.GetInt(PendingPrefsKey, 0);
        PlayerPrefs.DeleteKey(PendingPrefsKey);
        return ApplyCore(0f, opp).delta;
    }

    /// <summary>
    /// 疑似マッチング用の、対戦相手のレートを作る。自分のレートの近くで、ばらつきを持たせる
    /// (正規分布。標準偏差は150。±300を超えない)。
    /// 本物のマッチングに替える時は、相手の本当のレートを MatchContext.OpponentRating に入れればよい。
    /// </summary>
    public static int GenerateOpponentRating()
    {
        float sd = 150f;
        float u1 = Mathf.Max(1e-6f, Random.value);
        float u2 = Random.value;
        float gauss = Mathf.Sqrt(-2f * Mathf.Log(u1)) * Mathf.Cos(2f * Mathf.PI * u2);
        float offset = Mathf.Clamp(gauss * sd, -300f, 300f);
        return Mathf.Max(MinRating, CurrentRating + Mathf.RoundToInt(offset));
    }
}
