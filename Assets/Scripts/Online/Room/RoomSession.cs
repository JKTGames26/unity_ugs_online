/// <summary>
/// ルームマッチの、シーンをまたいで残す情報。
/// 部屋に入ったまま、TitleSceneからDuelSceneへ移り、また戻ってくるので、static。
///
/// 通信の実装は、起動時に、UgsRoomBootstrap(UgsRoomService.csの中)が、自動で入れる。
/// UGSを使わずに、画面だけ確かめたい時は、UgsRoomBootstrap.UseMockInsteadOfOnline を true にする。
/// 画面側のコードは、どちらでも、変えなくてよい。
/// </summary>
public static class RoomSession
{
    private static IRoomService service;

    /// <summary>通信の窓口。何も入れていなければ、通信しない仮の実装が入る。</summary>
    public static IRoomService Service
    {
        get
        {
            if (service == null) service = new LocalMockRoomService();
            return service;
        }
        set { service = value; }
    }

    /// <summary>
    /// 決闘中の通信の窓口。本物の通信を使っている時だけ、入っている。
    /// 仮の実装の時は null で、決闘は、今まで通り、CPUが相手になる。
    /// </summary>
    public static IDuelChannel DuelChannel => Service as IDuelChannel;

    /// <summary>レートマッチ(他のプレイヤーとの対戦探し)の窓口。本物の通信を使っている時だけ入っている。無ければ null。</summary>
    public static IRateMatchService RateMatch => Service as IRateMatchService;

    /// <summary>いま、どこかの部屋に入っているか。</summary>
    public static bool InRoom => Service.CurrentRoom != null;

    /// <summary>
    /// 決闘のあと、TitleSceneを開いた時に、そのまま部屋の画面を開くか。
    /// DuelSceneの「部屋に戻る」で立てて、TitleControllerが読んで、下ろす。
    /// </summary>
    public static bool ReturnToRoomOnTitleLoad;
}
