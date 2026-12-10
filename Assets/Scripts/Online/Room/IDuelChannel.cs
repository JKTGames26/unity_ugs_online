using System;

/// <summary>決闘中に、自分が相手(ホスト)へ伝える「報告」の種類。</summary>
public enum DuelReportKind : byte
{
    Shot = 1,    // 指を離して撃った(当たったか外したかは、onTargetで伝える)
    Foul = 2,    // 合図の前に、指を離した・構えゾーンから出た
    Timeout = 3  // 制限時間までに、撃てなかった
}

/// <summary>1人分の報告。時間は、「その人の画面に合図が出てから」の秒数。</summary>
public struct DuelReport
{
    public DuelReportKind kind;
    public float time;      // 合図から撃つまでの秒数(Shotの時)
    public bool onTarget;   // ターゲットに当たったか(Shotの時)
    public float distance;  // ターゲットの中心からのずれ(Shotの時。同着の判定に使う)
}

/// <summary>判定の理由。自分から見た結果で、届く。</summary>
public enum VerdictCause : byte
{
    WinFaster = 1,    // 自分が当てて、相手より速かった(相手が撃てなかった場合も含む)
    WinOppMiss = 2,   // 相手が外した
    WinOppFoul = 3,   // 相手がお手つきをした
    WinOppLeft = 4,   // 相手が切断した
    LoseSlower = 5,   // 相手のほうが速かった(自分が撃てなかった場合も含む)
    LoseMiss = 6,     // 自分が外した
    LoseFoul = 7,     // 自分がお手つきをした
    LoseBothTimeout = 8, // 2人とも撃てなかった(引き分け)
    WinOppIdle = 9,      // 相手が、構えの段階で、時間内に構えなかった
    LoseIdle = 10        // 自分が、構えの段階で、時間内に構えなかった
}

/// <summary>ホストが決めた、判定。自分から見た結果として、各端末に届く。</summary>
public struct DuelVerdict
{
    public VerdictCause cause;
    public float myTime;        // 自分の撃った時間(撃っていなければ -1)
    public float opponentTime;  // 相手の撃った時間(撃っていなければ -1)

    public bool Win => (cause >= VerdictCause.WinFaster && cause <= VerdictCause.WinOppLeft) || cause == VerdictCause.WinOppIdle;

    /// <summary>引き分けか(2人とも撃てなかった)。勝ちにも負けにもならない。</summary>
    public bool Draw => cause == VerdictCause.LoseBothTimeout;
}

/// <summary>
/// 決闘中の通信の窓口。ルームマッチの決闘で、DuelControllerが使う。
/// RoomSession.DuelChannel から取る(通信しない仮の実装では null になり、今まで通り、CPUが相手になる)。
///
/// 作りは、毎フレームの「ポーリング」。メッセージは、決闘画面が開く前に届くことがあるので、
/// 届いたものは窓口が覚えておき、DuelControllerが、好きな時に取り出す。
/// </summary>
public interface IDuelChannel
{
    /// <summary>自分がホストか。判定は、ホストだけが行う。</summary>
    bool IsHost { get; }

    /// <summary>ホスト側の、片道の通信の遅れ(秒)の目安。ホストは、この分だけ合図を遅らせて、2人の合図を揃える。</summary>
    float OneWayDelay { get; }

    /// <summary>相手が、構え完了を知らせてきたか。</summary>
    bool OpponentReady { get; }

    /// <summary>(ゲスト用)ホストから「待ち時間が始まる」の連絡が届いたか。</summary>
    bool HasGo { get; }

    /// <summary>(ゲスト用)ホストが決めた、合図までの待ち時間(秒)。</summary>
    float GoWait { get; }

    /// <summary>相手が、決闘の途中で切断した・退室したか。</summary>
    bool OpponentGone { get; }

    /// <summary>相手が、銃を抜き始めたか(構えゾーンを出た時など)。届いたら、こちらの画面の相手キャラも、銃を抜く。</summary>
    bool OpponentDrew { get; }

    /// <summary>相手が、決闘の画面を開いて、構えの段階に入ったか(構えの制限時間は、2人とも入ってから数える)。</summary>
    bool OpponentEntered { get; }

    /// <summary>自分が、決闘の画面を開いて、構えの段階に入ったことを、相手に伝える。</summary>
    void SendEnter();

    /// <summary>自分が、銃を抜き始めたことを、相手に伝える。</summary>
    void SendDraw();

    /// <summary>自分が構え完了したことを、相手に伝える。</summary>
    void SendReady();

    /// <summary>(ホスト用)「両者構えた。待ち時間が始まる」ことを、ゲストに伝える。</summary>
    void SendGo(float waitSeconds);

    /// <summary>(ゲスト用)自分の報告を、ホストに送る。</summary>
    void SendReport(DuelReport report);

    /// <summary>(ホスト用)ゲストに、判定を送る。ゲストから見た結果で渡す。</summary>
    void SendVerdict(DuelVerdict verdictForGuest);

    /// <summary>(ホスト用)届いている、ゲストの報告を1つ取り出す。無ければ false。</summary>
    bool TryDequeueReport(out DuelReport report);

    /// <summary>(ゲスト用)届いている、ホストの判定を取り出す。無ければ false。</summary>
    bool TryTakeVerdict(out DuelVerdict verdict);
}

/// <summary>
/// ホストが、2人の報告から、勝敗を決める。通信やUnityに依存しない、ただの計算。
///
/// 規則:
///  ・お手つきをした人が、負け。
///  ・外した人が、負け。2人とも外したら、先に撃った方が負け(時間の差が tieTolerance 以内なら、ずれの大きい方が負け)。
///    片方が外した時は、もう片方の報告(先に撃っていたかもしれない)を、少しの間、待つ。
///  ・2人とも当てたら、時間の差が tieTolerance 以内なら同着で、ずれの小さい方が勝ち。それ以外は、速い方が勝ち。
///  ・片方だけ当てて、もう片方が、撃てなかった(時間切れ)なら、当てた方が勝ち。
///  ・片方だけ当てて、もう片方の報告が、まだ届かない時は、通信の遅れを待ってから、当てた方を勝ちにする。
///  ・2人とも撃てなかったら、引き分け。
/// </summary>
public sealed class DuelArbiter
{
    public struct Outcome
    {
        public DuelVerdict host;
        public DuelVerdict guest;
    }

    private readonly float tieTolerance;
    private readonly float margin;

    private bool hasHost, hasGuest;
    private DuelReport hostReport, guestReport;
    private bool decided;

    public DuelArbiter(float tieTolerance = 0.05f, float margin = 0.15f)
    {
        this.tieTolerance = tieTolerance;
        this.margin = margin;
    }

    public bool Decided => decided;

    public void Submit(bool fromHost, DuelReport report)
    {
        if (decided) return;
        if (fromHost) { hostReport = report; hasHost = true; }
        else { guestReport = report; hasGuest = true; }
    }

    /// <param name="now">ホストの画面に合図が出てからの秒数(合図の前は 0)</param>
    /// <param name="limit">合図からの、制限時間(秒)</param>
    /// <param name="oneWayDelay">片道の通信の遅れの目安(秒)</param>
    public bool TryDecide(float now, float limit, float oneWayDelay, out Outcome outcome)
    {
        outcome = default;
        if (decided) return false;

        // 1. お手つき
        bool hFoul = hasHost && hostReport.kind == DuelReportKind.Foul;
        bool gFoul = hasGuest && guestReport.kind == DuelReportKind.Foul;
        if (hFoul || gFoul)
        {
            if (hFoul && gFoul) return Done(Both(VerdictCause.LoseFoul, VerdictCause.LoseFoul, -1f, -1f), out outcome);
            if (hFoul) return Done(Make(VerdictCause.LoseFoul, VerdictCause.WinOppFoul, -1f, -1f), out outcome);
            return Done(Make(VerdictCause.WinOppFoul, VerdictCause.LoseFoul, -1f, -1f), out outcome);
        }

        // 長く待っても報告が来ない側は、時間切れとみなす(通信が切れた時などの保険)
        float watchdog = limit + oneWayDelay * 2f + margin + 1.5f;
        bool h = hasHost, g = hasGuest;
        DuelReport hr = hostReport, gr = guestReport;
        if (now >= watchdog)
        {
            if (!h) { hr = new DuelReport { kind = DuelReportKind.Timeout }; h = true; }
            if (!g) { gr = new DuelReport { kind = DuelReportKind.Timeout }; g = true; }
        }

        bool hMiss = h && hr.kind == DuelReportKind.Shot && !hr.onTarget;
        bool gMiss = g && gr.kind == DuelReportKind.Shot && !gr.onTarget;
        bool hHit = h && hr.kind == DuelReportKind.Shot && hr.onTarget;
        bool gHit = g && gr.kind == DuelReportKind.Shot && gr.onTarget;
        bool hTimeout = h && hr.kind == DuelReportKind.Timeout;
        bool gTimeout = g && gr.kind == DuelReportKind.Timeout;

        float ht = hHit || hMiss ? hr.time : -1f;
        float gt = gHit || gMiss ? gr.time : -1f;

        // 2. 外した人は、負け。2人とも外したら、先に撃った方が負け
        if (hMiss && gMiss)
        {
            bool hostLoses = HostMissedFirst(hr, gr);
            return Done(Make(hostLoses ? VerdictCause.LoseMiss : VerdictCause.WinOppMiss,
                             hostLoses ? VerdictCause.WinOppMiss : VerdictCause.LoseMiss, ht, gt), out outcome);
        }

        // 片方が外した時、もう片方が、それより先に撃っていた報告が、まだ届いていないかもしれないので、少し待つ
        float missWindow = tieTolerance + oneWayDelay + margin;
        if (hMiss)
        {
            if (!g && now < hr.time + missWindow) return false;
            return Done(Make(VerdictCause.LoseMiss, gHit ? VerdictCause.WinFaster : VerdictCause.WinOppMiss, ht, gt), out outcome);
        }
        if (gMiss)
        {
            if (!h && now < gr.time + missWindow) return false;
            return Done(Make(hHit ? VerdictCause.WinFaster : VerdictCause.WinOppMiss, VerdictCause.LoseMiss, ht, gt), out outcome);
        }

        // 3. 2人とも当てた
        if (hHit && gHit)
        {
            bool hostWins = HostWinsBothHit(hr, gr);
            return Done(Make(hostWins ? VerdictCause.WinFaster : VerdictCause.LoseSlower,
                             hostWins ? VerdictCause.LoseSlower : VerdictCause.WinFaster, ht, gt), out outcome);
        }

        // 4. 片方だけ当てた
        if (hHit)
        {
            if (gTimeout || now >= hr.time + tieTolerance + oneWayDelay + margin)
                return Done(Make(VerdictCause.WinFaster, VerdictCause.LoseSlower, ht, -1f), out outcome);
            return false; // 相手の報告を、もう少し待つ
        }
        if (gHit)
        {
            if (hTimeout || now >= gr.time + tieTolerance + oneWayDelay + margin)
                return Done(Make(VerdictCause.LoseSlower, VerdictCause.WinFaster, -1f, gt), out outcome);
            return false;
        }

        // 5. 2人とも撃てなかった
        if (hTimeout && gTimeout) return Done(Both(VerdictCause.LoseBothTimeout, VerdictCause.LoseBothTimeout, -1f, -1f), out outcome);

        return false;
    }

    private bool HostWinsBothHit(DuelReport hr, DuelReport gr)
    {
        float diff = hr.time - gr.time;
        if (diff < -tieTolerance) return true;
        if (diff > tieTolerance) return false;
        if (hr.distance < gr.distance) return true;
        if (gr.distance < hr.distance) return false;
        return true; // 完全に同じなら、ホストの勝ち
    }

    /// <summary>2人とも外した時、ホストが「先に外した側」か。時間の差が小さい時は、ずれの大きい方。それも同じなら、ゲスト。</summary>
    private bool HostMissedFirst(DuelReport hr, DuelReport gr)
    {
        float diff = hr.time - gr.time;
        if (diff < -tieTolerance) return true;
        if (diff > tieTolerance) return false;
        if (hr.distance > gr.distance) return true;
        return false;
    }

    private static Outcome Make(VerdictCause hostCause, VerdictCause guestCause, float hostTime, float guestTime)
    {
        return new Outcome
        {
            host = new DuelVerdict { cause = hostCause, myTime = hostTime, opponentTime = guestTime },
            guest = new DuelVerdict { cause = guestCause, myTime = guestTime, opponentTime = hostTime }
        };
    }

    private static Outcome Both(VerdictCause hostCause, VerdictCause guestCause, float hostTime, float guestTime)
    {
        return Make(hostCause, guestCause, hostTime, guestTime);
    }

    private bool Done(Outcome o, out Outcome result)
    {
        decided = true;
        result = o;
        return true;
    }
}
