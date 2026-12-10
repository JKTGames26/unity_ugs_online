using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// ルームマッチの「通信の窓口」。画面(RoomMatchController / RoomLobbyController)は、これだけを使う。
/// 実際の通信(Unity Gaming Servicesなど)は、この窓口を実装したクラスに入れる。
/// 今は、通信しない仮の実装(LocalMockRoomService)が、RoomSession.Service に入っている。
///
/// ・結果の通知(部屋の更新・スタンプ・決闘開始)は、イベントで、メインスレッド上で届く。
/// ・自分の名前とアバターは、実装側が PlayerProfile から取る。
/// ・パスワードは、部屋を作る時に、サーバーに預ける。入る時に、合っているかを、サーバーが調べる。
/// </summary>
public interface IRoomService
{
    /// <summary>自分が入っている部屋の状態。どこにも入っていなければ、null。</summary>
    RoomState CurrentRoom { get; }

    /// <summary>部屋の中の様子が変わった時(誰かが入った・抜けた・準備完了を押した)。</summary>
    event Action<RoomState> RoomUpdated;

    /// <summary>誰かがスタンプを送ってきた時。引数は、送った人のplayerIdと、スタンプのid。</summary>
    event Action<string, string> StampReceived;

    /// <summary>全員が準備完了になって、決闘が始まる時。</summary>
    event Action<DuelStartInfo> DuelStarting;

    /// <summary>部屋が閉じた・追い出された・通信が切れた時。部屋からは、もう抜けている状態になる。</summary>
    event Action<RoomError> RoomClosed;

    /// <summary>建っている部屋の一覧。</summary>
    Task<RoomResult<List<RoomInfo>>> GetRoomListAsync();

    /// <summary>ルームIDから、特定の部屋を探す。</summary>
    Task<RoomResult<RoomInfo>> FindRoomAsync(string roomId);

    /// <summary>部屋を作って、自分が入る。passwordが空なら、パスワードなし。</summary>
    Task<RoomResult<RoomState>> CreateRoomAsync(string password);

    /// <summary>部屋に入る。パスワードのある部屋では、passwordが合っている必要がある。</summary>
    Task<RoomResult<RoomState>> JoinRoomAsync(string roomId, string password);

    /// <summary>部屋から抜ける。ホストが抜けた場合は、部屋が閉じる。</summary>
    Task LeaveRoomAsync();

    /// <summary>準備完了のオン・オフ。全員がオンになると、DuelStartingが届く。</summary>
    Task SetReadyAsync(bool ready);

    /// <summary>スタンプを、部屋の相手に送る(送るのは、idの文字列だけ)。</summary>
    Task SendStampAsync(string stampId);

    /// <summary>決闘が終わったことを、部屋に伝える。全員の準備完了を解除して、部屋を「待機中」に戻す。</summary>
    Task NotifyDuelFinishedAsync();
}
