using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using Unity.Collections;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

/// <summary>
/// ルームマッチの本物の通信。Unity Gaming Services(UGS)を使う。
///
///  ・Authentication  … 匿名ログイン(アカウント登録なしで、端末ごとの、プレイヤーIDをもらう)
///  ・Lobby           … 部屋の一覧・ID検索・パスワード付きの入室
///  ・Relay + Netcode … 部屋に入った2人の、リアルタイムの通信(準備完了・スタンプ・決闘の同期)
///
/// 部屋を作った人が「ホスト」で、決闘の勝敗を決める。相手は「ゲスト」。
/// 送るのは、プレイヤーID・名前・アバターid・スタンプid・決闘の報告だけ。
///
/// 画面側(RoomMatchController / RoomLobbyController)は、IRoomServiceだけを使うので、変更は要らない。
/// 決闘中の通信は、IDuelChannel(このクラスが一緒に実装している)を、DuelControllerが使う。
/// </summary>
public partial class UgsRoomService : IRoomService, IDuelChannel
{
    // ---------- 設定 ----------

    private const string MsgName = "rm";                // Netcodeの、名前付きメッセージの名前
    private const string KeyRoomId = "rid";             // Lobbyのデータ: 表示・検索に使う、ルームID(検索できるよう、S1に入れる)
    private const string KeyHostName = "hn";
    private const string KeyHostAvatar = "ha";
    private const string KeyStatus = "st";              // "W"=待機中 / "D"=対戦中
    private const string KeyRelay = "rc";               // Relayの参加コード(入室した人にだけ見える)
    private const string PasswordPrefix = "DUEL";       // Lobbyのパスワードは8文字以上なので、4〜8文字の合言葉の前に、これを足す
    private const string ConnectionType = "dtls";       // Relayの通信方式(暗号化あり)
    private const float HeartbeatSeconds = 15f;         // ホストが、部屋が生きていることを、知らせる間隔
    private const float ConnectTimeout = 15f;
    private const float SyncTimeout = 10f;
    private const int MaxNameLength = 16;

    private enum Msg : byte
    {
        Hello = 1,       // ゲスト→ホスト: 名前とアバター
        Sync = 2,        // ホスト→ゲスト: 部屋の状態ぜんぶ
        Ready = 3,       // ゲスト→ホスト: 準備完了のオン・オフ
        Stamp = 4,       // 両方向: スタンプ
        DuelStart = 5,   // ホスト→ゲスト: 決闘開始(立ち位置の番号)
        DuelReady = 6,   // 両方向: 決闘中、構え完了
        DuelGo = 7,      // ホスト→ゲスト: 両者構えた。待ち時間の開始
        DuelReport = 8,  // ゲスト→ホスト: 撃った・お手つき・時間切れ
        DuelVerdict = 9, // ホスト→ゲスト: 判定
        DuelDraw = 10,   // 両方向: 銃を抜き始めた(相手の画面で、キャラに銃を抜かせる)
        DuelEnter = 11   // 両方向: 決闘の画面に入った(構えの制限時間を、2人そろってから数えるため)
    }

    // ---------- 状態 ----------

    private RoomState state;
    private bool isHost;
    private string lobbyId;
    private ulong guestClientId;
    private bool guestConnected;
    private bool busy;      // 作成・入室の処理中
    private bool joining;   // 入室処理中(最初のSyncを待っている)
    private bool leaving;   // 自分から抜けている最中(切断を、閉じられたと扱わないため)
    private int roomGeneration;
    private NetworkManager hooked;
    private readonly Dictionary<string, string> lobbyIdByRoomId = new Dictionary<string, string>();

    // 決闘中の通信の状態
    private bool opponentReady;
    private bool hasGo;
    private float goWait;
    private bool opponentGone;
    private bool opponentDrew;
    private bool opponentEntered;
    private readonly Queue<DuelReport> reportQueue = new Queue<DuelReport>();
    private bool hasVerdict;
    private DuelVerdict verdict;

    public UgsRoomService()
    {
        // アプリを閉じる時(エディタの再生を止める時も)、自分の部屋を、一覧から消す
        Application.quitting += OnApplicationQuitting;
    }

    private void OnApplicationQuitting()
    {
        try
        {
            if (state == null || string.IsNullOrEmpty(lobbyId)) return;
            // 通信の完了は、待てない。送るだけ送る(間に合わなくても、ハートビートが止まれば、約30秒で消える)
            if (isHost) _ = LobbyService.Instance.DeleteLobbyAsync(lobbyId);
            else _ = LobbyService.Instance.RemovePlayerAsync(lobbyId, SafeLocalId());
        }
        catch { }
    }

    public RoomState CurrentRoom => state != null ? state.Clone() : null;

    public event Action<RoomState> RoomUpdated;
    public event Action<string, string> StampReceived;
    public event Action<DuelStartInfo> DuelStarting;
    public event Action<RoomError> RoomClosed;

    private string LocalId => AuthenticationService.Instance.PlayerId;

    // =====================================================================
    // 一覧・検索
    // =====================================================================

    public async Task<RoomResult<List<RoomInfo>>> GetRoomListAsync()
    {
        try
        {
            if (!await EnsureSignedInAsync()) return RoomResult<List<RoomInfo>>.Fail(RoomError.Network);
            await CleanupStaleOwnLobbiesAsync();
            List<RoomInfo> list = await QueryRoomsAsync(null);
            return RoomResult<List<RoomInfo>>.Ok(list);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 部屋の一覧の取得に失敗: " + e.Message);
            return RoomResult<List<RoomInfo>>.Fail(MapError(e));
        }
    }

    public async Task<RoomResult<RoomInfo>> FindRoomAsync(string roomId)
    {
        roomId = RoomRules.NormalizeId(roomId);
        if (!RoomRules.IsValidId(roomId)) return RoomResult<RoomInfo>.Fail(RoomError.InvalidInput);

        try
        {
            if (!await EnsureSignedInAsync()) return RoomResult<RoomInfo>.Fail(RoomError.Network);
            List<RoomInfo> list = await QueryRoomsAsync(roomId);
            foreach (RoomInfo info in list) if (info.roomId == roomId) return RoomResult<RoomInfo>.Ok(info);
            return RoomResult<RoomInfo>.Fail(RoomError.NotFound);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 部屋の検索に失敗: " + e.Message);
            return RoomResult<RoomInfo>.Fail(MapError(e));
        }
    }

    /// <summary>Lobbyに、部屋を問い合わせる。roomIdFilterを渡すと、そのIDの部屋だけ。</summary>
    private async Task<List<RoomInfo>> QueryRoomsAsync(string roomIdFilter)
    {
        QueryLobbiesOptions options = new QueryLobbiesOptions
        {
            Count = 25,
            Order = new List<QueryOrder> { new QueryOrder(false, QueryOrder.FieldOptions.Created) }
        };
        if (!string.IsNullOrEmpty(roomIdFilter))
        {
            options.Filters = new List<QueryFilter>
            {
                new QueryFilter(QueryFilter.FieldOptions.S1, roomIdFilter, QueryFilter.OpOptions.EQ)
            };
        }

        QueryResponse response = await LobbyService.Instance.QueryLobbiesAsync(options);

        List<RoomInfo> result = new List<RoomInfo>();
        foreach (Lobby l in response.Results)
        {
            RoomInfo info = ToRoomInfo(l);
            if (info == null) continue; // このゲームの部屋ではない
            lobbyIdByRoomId[info.roomId] = l.Id;
            result.Add(info);
        }
        return result;
    }

    private static RoomInfo ToRoomInfo(Lobby l)
    {
        string rid = GetData(l, KeyRoomId);
        if (string.IsNullOrEmpty(rid)) return null;

        return new RoomInfo
        {
            roomId = rid,
            hostName = NameFilter.Sanitize(Clean(GetData(l, KeyHostName), MaxNameLength)),
            hostAvatarId = GetData(l, KeyHostAvatar),
            hasPassword = l.HasPassword == true,
            maxPlayers = l.MaxPlayers,
            playerCount = l.MaxPlayers - l.AvailableSlots,
            status = GetData(l, KeyStatus) == "D" ? RoomStatus.InDuel : RoomStatus.Waiting
        };
    }

    private static string GetData(Lobby l, string key)
    {
        if (l == null || l.Data == null) return "";
        return l.Data.TryGetValue(key, out DataObject d) && d != null && d.Value != null ? d.Value : "";
    }

    // =====================================================================
    // 作成・入室・退室
    // =====================================================================

    public async Task<RoomResult<RoomState>> CreateRoomAsync(string password)
    {
        if (state != null || busy) return RoomResult<RoomState>.Fail(RoomError.AlreadyInRoom);
        bool hasPassword = !string.IsNullOrEmpty(password);
        if (hasPassword && !RoomRules.IsValidPassword(password)) return RoomResult<RoomState>.Fail(RoomError.InvalidInput);

        busy = true;
        try
        {
            if (!await EnsureSignedInAsync()) return RoomResult<RoomState>.Fail(RoomError.Network);
            NetworkManager nm = await EnsureNetworkManagerAsync();
            if (nm == null) return RoomResult<RoomState>.Fail(RoomError.Network);

            string roomId = GenerateRoomId();
            string hostName = Clean(PlayerProfile.PlayerName, MaxNameLength);
            string avatarId = PlayerProfile.AvatarId ?? "";

            // 1. Relayの、通信の場所を借りる
            Allocation allocation = await RelayService.Instance.CreateAllocationAsync(2);
            string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

            // 2. 自分が、ホストとして、通信を始める
            UnityTransport transport = nm.NetworkConfig.NetworkTransport as UnityTransport;
            if (transport == null) throw new InvalidOperationException("NetworkManagerのTransportが、UnityTransportではありません。");
            transport.SetRelayServerData(AllocationUtils.ToRelayServerData(allocation, ConnectionType));

            HookNetwork(nm);
            if (!nm.StartHost()) { await TeardownNetworkAsync(); return RoomResult<RoomState>.Fail(RoomError.Network); }
            RegisterHandler(nm);

            // 3. Lobbyに、部屋を載せる(Relayの参加コードは、入った人にだけ見せる)
            CreateLobbyOptions options = new CreateLobbyOptions
            {
                IsPrivate = false,
                Data = new Dictionary<string, DataObject>
                {
                    { KeyRoomId, new DataObject(DataObject.VisibilityOptions.Public, roomId, DataObject.IndexOptions.S1) },
                    { KeyHostName, new DataObject(DataObject.VisibilityOptions.Public, hostName) },
                    { KeyHostAvatar, new DataObject(DataObject.VisibilityOptions.Public, avatarId) },
                    { KeyStatus, new DataObject(DataObject.VisibilityOptions.Public, "W", DataObject.IndexOptions.S2) },
                    { KeyRelay, new DataObject(DataObject.VisibilityOptions.Member, joinCode) }
                }
            };
            if (hasPassword) options.Password = PasswordPrefix + password;

            Lobby lobby;
            try
            {
                lobby = await LobbyService.Instance.CreateLobbyAsync(roomId, 2, options);
            }
            catch
            {
                await TeardownNetworkAsync();
                throw;
            }

            // 4. 部屋の状態を作る
            isHost = true;
            lobbyId = lobby.Id;
            guestClientId = 0;
            guestConnected = false;
            roomGeneration++;
            ResetDuelState();

            state = new RoomState { localPlayerId = LocalId };
            state.info = new RoomInfo
            {
                roomId = roomId,
                hostName = hostName,
                hostAvatarId = avatarId,
                hasPassword = hasPassword,
                playerCount = 1,
                maxPlayers = 2,
                status = RoomStatus.Waiting
            };
            state.players.Add(new RoomPlayer { playerId = LocalId, name = hostName, avatarId = avatarId, isHost = true, ready = false, rating = RatingManager.CurrentRating, winStreak = RatingManager.CurrentWinStreak });

            HeartbeatLoop(lobbyId, roomGeneration);
            return RoomResult<RoomState>.Ok(state.Clone());
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 部屋の作成に失敗: " + e);
            ClearRoomState();
            await TeardownNetworkAsync();
            return RoomResult<RoomState>.Fail(MapError(e));
        }
        finally
        {
            busy = false;
        }
    }

    public async Task<RoomResult<RoomState>> JoinRoomAsync(string roomId, string password)
    {
        roomId = RoomRules.NormalizeId(roomId);
        if (!RoomRules.IsValidId(roomId)) return RoomResult<RoomState>.Fail(RoomError.InvalidInput);
        if (state != null || busy) return RoomResult<RoomState>.Fail(RoomError.AlreadyInRoom);

        busy = true;
        string joinedLobbyId = null;
        try
        {
            if (!await EnsureSignedInAsync()) return RoomResult<RoomState>.Fail(RoomError.Network);
            NetworkManager nm = await EnsureNetworkManagerAsync();
            if (nm == null) return RoomResult<RoomState>.Fail(RoomError.Network);

            // 1. 部屋の、いまの様子を確かめる(入れるか・パスワードが要るか)
            List<RoomInfo> found = await QueryRoomsAsync(roomId);
            RoomInfo info = found.Find(r => r.roomId == roomId);
            if (info == null) return RoomResult<RoomState>.Fail(RoomError.NotFound);
            if (info.status == RoomStatus.InDuel) return RoomResult<RoomState>.Fail(RoomError.InDuel);
            if (info.IsFull) return RoomResult<RoomState>.Fail(RoomError.RoomFull);
            if (info.hasPassword && !RoomRules.IsValidPassword(password)) return RoomResult<RoomState>.Fail(RoomError.WrongPassword);

            // 2. Lobbyに入る(パスワードは、サーバーが調べる)
            JoinLobbyByIdOptions joinOptions = new JoinLobbyByIdOptions();
            if (info.hasPassword) joinOptions.Password = PasswordPrefix + password;
            Lobby lobby = await LobbyService.Instance.JoinLobbyByIdAsync(lobbyIdByRoomId[roomId], joinOptions);
            joinedLobbyId = lobby.Id;

            // 3. Relayに入って、ホストにつなぐ
            string relayCode = GetData(lobby, KeyRelay);
            if (string.IsNullOrEmpty(relayCode)) throw new InvalidOperationException("Relayの参加コードが、見つかりません。");

            JoinAllocation allocation = await RelayService.Instance.JoinAllocationAsync(relayCode);
            UnityTransport transport = nm.NetworkConfig.NetworkTransport as UnityTransport;
            if (transport == null) throw new InvalidOperationException("NetworkManagerのTransportが、UnityTransportではありません。");
            transport.SetRelayServerData(AllocationUtils.ToRelayServerData(allocation, ConnectionType));

            isHost = false;
            lobbyId = lobby.Id;
            joining = true;
            roomGeneration++;
            ResetDuelState();

            HookNetwork(nm);
            if (!nm.StartClient()) throw new InvalidOperationException("通信を、始められませんでした。");
            RegisterHandler(nm);

            if (!await WaitUntilAsync(() => nm.IsConnectedClient, ConnectTimeout))
                throw new TimeoutException("ホストにつながりませんでした。");

            // 4. 自己紹介を送り、部屋の状態が届くのを待つ
            string myName = Clean(PlayerProfile.PlayerName, MaxNameLength);
            string myAvatar = PlayerProfile.AvatarId ?? "";
            SendTo(NetworkManager.ServerClientId, Msg.Hello, w =>
            {
                w.WriteValueSafe(LocalId ?? "");
                w.WriteValueSafe(myName);
                w.WriteValueSafe(myAvatar);
                w.WriteValueSafe(RatingManager.CurrentRating);
                w.WriteValueSafe(RatingManager.CurrentWinStreak);
            });

            if (!await WaitUntilAsync(() => state != null, SyncTimeout))
                throw new TimeoutException("部屋の情報が届きませんでした。");

            joining = false;
            return RoomResult<RoomState>.Ok(state.Clone());
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 入室に失敗: " + e.Message);
            RoomError error = MapError(e);
            string toLeave = joinedLobbyId;
            ClearRoomState();
            await TeardownNetworkAsync();
            if (toLeave != null) await TryRemoveFromLobbyAsync(toLeave, SafeLocalId());
            return RoomResult<RoomState>.Fail(error);
        }
        finally
        {
            joining = false;
            busy = false;
        }
    }

    public async Task LeaveRoomAsync()
    {
        if (state == null && !busy && lobbyId == null) return;

        leaving = true;
        string id = lobbyId;
        bool wasHost = isHost;
        string myId = SafeLocalId();

        ClearRoomState();
        await TeardownNetworkAsync();

        if (id != null)
        {
            try
            {
                if (wasHost) await LobbyService.Instance.DeleteLobbyAsync(id);
                else await LobbyService.Instance.RemovePlayerAsync(id, myId);
            }
            catch (Exception e)
            {
                Debug.LogWarning("[UgsRoomService] 退室の処理で、エラー(無視してよい): " + e.Message);
            }
        }
        leaving = false;
    }

    // =====================================================================
    // 部屋の中の操作
    // =====================================================================

    public Task SetReadyAsync(bool ready)
    {
        if (state == null || state.info.status != RoomStatus.Waiting) return Task.CompletedTask;

        RoomPlayer me = state.LocalPlayer;
        if (me == null) return Task.CompletedTask;
        me.ready = ready;

        if (isHost)
        {
            BroadcastSync();
            RaiseUpdated();
            CheckStartDuel();
        }
        else
        {
            RaiseUpdated(); // 先に、自分の画面だけ更新しておく(ホストからの返事で、確定する)
            SendTo(NetworkManager.ServerClientId, Msg.Ready, w => w.WriteValueSafe(ready));
        }
        return Task.CompletedTask;
    }

    public Task SendStampAsync(string stampId)
    {
        if (state == null || string.IsNullOrEmpty(stampId)) return Task.CompletedTask;
        string id = stampId;
        SendToPeer(Msg.Stamp, w => w.WriteValueSafe(id));
        return Task.CompletedTask;
    }

    public Task NotifyDuelFinishedAsync()
    {
        // 決闘が終わった合図。判断は、ホストだけが行い、全員の準備完了を外して、「待機中」に戻す
        if (state == null || !isHost) return Task.CompletedTask;
        if (state.info.status != RoomStatus.InDuel) return Task.CompletedTask;

        state.info.status = RoomStatus.Waiting;
        foreach (RoomPlayer p in state.players) p.ready = false;
        BroadcastSync();
        SetLobbyStatus("W");
        RaiseUpdated();
        return Task.CompletedTask;
    }

    /// <summary>(ホスト)2人とも、準備完了なら、決闘を始める。</summary>
    private void CheckStartDuel()
    {
        if (!isHost || state == null) return;
        if (state.info.status != RoomStatus.Waiting) return;
        if (state.players.Count < 2 || !guestConnected) return;
        foreach (RoomPlayer p in state.players) if (!p.ready) return;

        state.info.status = RoomStatus.InDuel;
        ResetDuelState();
        int spawnIndex = UnityEngine.Random.Range(0, 1000); // 立ち位置は、ホストが決める(両者で同じ場所にするため)

        BroadcastSync();
        SendTo(guestClientId, Msg.DuelStart, w => w.WriteValueSafe(spawnIndex));
        SetLobbyStatus("D");
        RaiseUpdated();

        RoomPlayer opponent = state.Opponent;
        DuelStarting?.Invoke(new DuelStartInfo
        {
            spawnIndex = spawnIndex,
            opponentName = opponent != null ? opponent.name : "",
            opponentAvatarId = opponent != null ? opponent.avatarId : ""
        });
    }

    // =====================================================================
    // メッセージの受信
    // =====================================================================

    private void OnMessage(ulong senderId, FastBufferReader reader)
    {
        try
        {
            reader.ReadValueSafe(out byte typeByte);
            switch ((Msg)typeByte)
            {
                case Msg.Hello: if (isHost) HandleHello(senderId, reader); break;
                case Msg.Sync: if (!isHost) HandleSync(reader); break;
                case Msg.Ready: if (isHost) HandleReady(senderId, reader); break;
                case Msg.Stamp: HandleStamp(reader); break;
                case Msg.DuelStart: if (!isHost) HandleDuelStart(reader); break;
                case Msg.DuelReady: opponentReady = true; break;
                case Msg.DuelEnter: opponentEntered = true; break;
                case Msg.DuelDraw: opponentDrew = true; Debug.Log("[UgsRoomService] DuelDraw を受信"); break;
                case Msg.DuelGo:
                    reader.ReadValueSafe(out float wait);
                    goWait = Mathf.Clamp(wait, 0f, 30f);
                    hasGo = true;
                    break;
                case Msg.DuelReport: if (isHost) HandleDuelReport(reader); break;
                case Msg.DuelVerdict: if (!isHost) HandleDuelVerdict(reader); break;
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] メッセージの処理でエラー: " + e);
        }
    }

    /// <summary>(ホスト)ゲストが入ってきた。</summary>
    private void HandleHello(ulong senderId, FastBufferReader reader)
    {
        reader.ReadValueSafe(out string playerId);
        reader.ReadValueSafe(out string name);
        reader.ReadValueSafe(out string avatarId);
        reader.ReadValueSafe(out int guestRating);
        reader.ReadValueSafe(out int guestStreak);
        if (state == null) return;

        if (state.players.Count >= 2)
        {
            // 3人目は、入れない
            if (NetworkManager.Singleton != null && senderId != guestClientId) NetworkManager.Singleton.DisconnectClient(senderId);
            return;
        }

        guestClientId = senderId;
        guestConnected = true;
        state.players.Add(new RoomPlayer
        {
            playerId = Clean(playerId, 64),
            name = NameFilter.Sanitize(Clean(name, MaxNameLength)),
            avatarId = Clean(avatarId, 64),
            isHost = false,
            ready = false,
            rating = Mathf.Clamp(guestRating, 0, 99999),
            winStreak = Mathf.Clamp(guestStreak, 0, 9999)
        });
        state.info.playerCount = state.players.Count;
        BroadcastSync();
        RaiseUpdated();
    }

    /// <summary>(ホスト)ゲストが、準備完了を押した。</summary>
    private void HandleReady(ulong senderId, FastBufferReader reader)
    {
        reader.ReadValueSafe(out bool ready);
        if (state == null || state.info.status != RoomStatus.Waiting) return;

        foreach (RoomPlayer p in state.players)
        {
            if (!p.isHost) p.ready = ready;
        }
        BroadcastSync();
        RaiseUpdated();
        CheckStartDuel();
    }

    private void HandleStamp(FastBufferReader reader)
    {
        reader.ReadValueSafe(out string stampId);
        if (state == null) return;
        RoomPlayer opponent = state.Opponent;
        if (opponent == null) return;
        StampReceived?.Invoke(opponent.playerId, Clean(stampId, 64));
    }

    /// <summary>(ゲスト)ホストから、部屋の状態が届いた。</summary>
    private void HandleSync(FastBufferReader reader)
    {
        if (state == null && !joining) return;

        reader.ReadValueSafe(out string roomId);
        reader.ReadValueSafe(out bool hasPassword);
        reader.ReadValueSafe(out byte status);
        reader.ReadValueSafe(out int count);

        RoomState s = new RoomState { localPlayerId = LocalId };
        for (int i = 0; i < count; i++)
        {
            reader.ReadValueSafe(out string pid);
            reader.ReadValueSafe(out string name);
            reader.ReadValueSafe(out string avatar);
            reader.ReadValueSafe(out bool host);
            reader.ReadValueSafe(out bool ready);
            reader.ReadValueSafe(out int rating);
            reader.ReadValueSafe(out int streak);
            s.players.Add(new RoomPlayer
            {
                rating = Mathf.Clamp(rating, 0, 99999),
                winStreak = Mathf.Clamp(streak, 0, 9999),
                playerId = Clean(pid, 64),
                name = NameFilter.Sanitize(Clean(name, MaxNameLength)),
                avatarId = Clean(avatar, 64),
                isHost = host,
                ready = ready
            });
        }

        RoomPlayer hostPlayer = s.players.Find(p => p.isHost);
        s.info = new RoomInfo
        {
            roomId = Clean(roomId, 16),
            hostName = hostPlayer != null ? hostPlayer.name : "",
            hostAvatarId = hostPlayer != null ? hostPlayer.avatarId : "",
            hasPassword = hasPassword,
            maxPlayers = 2,
            playerCount = s.players.Count,
            status = status == 1 ? RoomStatus.InDuel : RoomStatus.Waiting
        };

        state = s;
        RaiseUpdated();
    }

    /// <summary>(ゲスト)決闘が始まる。</summary>
    private void HandleDuelStart(FastBufferReader reader)
    {
        reader.ReadValueSafe(out int spawnIndex);
        if (state == null) return;

        rateSpawnIndex = spawnIndex;
        rateStartReceived = true;
        ResetDuelState();
        state.info.status = RoomStatus.InDuel;
        RoomPlayer opponent = state.Opponent;
        RaiseUpdated();
        DuelStarting?.Invoke(new DuelStartInfo
        {
            spawnIndex = spawnIndex,
            opponentName = opponent != null ? opponent.name : "",
            opponentAvatarId = opponent != null ? opponent.avatarId : ""
        });
    }

    private void HandleDuelReport(FastBufferReader reader)
    {
        reader.ReadValueSafe(out byte kind);
        reader.ReadValueSafe(out float time);
        reader.ReadValueSafe(out bool onTarget);
        reader.ReadValueSafe(out float distance);
        reportQueue.Enqueue(new DuelReport
        {
            kind = (DuelReportKind)kind,
            time = Mathf.Clamp(time, 0f, 60f),
            onTarget = onTarget,
            distance = distance
        });
    }

    private void HandleDuelVerdict(FastBufferReader reader)
    {
        reader.ReadValueSafe(out byte cause);
        reader.ReadValueSafe(out float myTime);
        reader.ReadValueSafe(out float oppTime);
        verdict = new DuelVerdict { cause = (VerdictCause)cause, myTime = myTime, opponentTime = oppTime };
        hasVerdict = true;
    }

    // =====================================================================
    // メッセージの送信
    // =====================================================================

    private void SendBroadcastSyncBody(FastBufferWriter w)
    {
        w.WriteValueSafe(state.info.roomId ?? "");
        w.WriteValueSafe(state.info.hasPassword);
        w.WriteValueSafe((byte)(state.info.status == RoomStatus.InDuel ? 1 : 0));
        w.WriteValueSafe(state.players.Count);
        foreach (RoomPlayer p in state.players)
        {
            w.WriteValueSafe(p.playerId ?? "");
            w.WriteValueSafe(p.name ?? "");
            w.WriteValueSafe(p.avatarId ?? "");
            w.WriteValueSafe(p.isHost);
            w.WriteValueSafe(p.ready);
            w.WriteValueSafe(p.rating);
            w.WriteValueSafe(p.winStreak);
        }
    }

    /// <summary>(ホスト)部屋の状態を、ゲストに送る。</summary>
    private void BroadcastSync()
    {
        if (!isHost || state == null || !guestConnected) return;
        SendTo(guestClientId, Msg.Sync, SendBroadcastSyncBody);
    }

    private void SendToPeer(Msg type, Action<FastBufferWriter> body)
    {
        if (isHost)
        {
            if (guestConnected) SendTo(guestClientId, type, body);
        }
        else
        {
            SendTo(NetworkManager.ServerClientId, type, body);
        }
    }

    private void SendTo(ulong target, Msg type, Action<FastBufferWriter> body)
    {
        NetworkManager nm = NetworkManager.Singleton;
        if (nm == null || !nm.IsListening || nm.CustomMessagingManager == null) return;

        try
        {
            using (FastBufferWriter writer = new FastBufferWriter(1024, Allocator.Temp, 4096))
            {
                writer.WriteValueSafe((byte)type);
                body?.Invoke(writer);
                nm.CustomMessagingManager.SendNamedMessage(MsgName, target, writer);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 送信に失敗: " + e.Message);
        }
    }

    // =====================================================================
    // 切断
    // =====================================================================

    private void OnClientConnected(ulong clientId)
    {
        // ホスト側: ゲストが、通信につながった(部屋に載るのは、Helloが届いてから)
        if (!isHost || clientId == NetworkManager.ServerClientId) return;
        if (guestConnected && clientId != guestClientId)
        {
            if (NetworkManager.Singleton != null) NetworkManager.Singleton.DisconnectClient(clientId);
            return;
        }
        guestClientId = clientId;
    }

    private void OnClientDisconnected(ulong clientId)
    {
        if (leaving || state == null) return;

        if (isHost)
        {
            if (clientId == guestClientId || !guestConnected) HandleGuestGone();
        }
        else
        {
            HandleHostGone();
        }
    }

    /// <summary>(ホスト)ゲストが、いなくなった。</summary>
    private void HandleGuestGone()
    {
        if (state == null) return;

        string gonePlayerId = null;
        foreach (RoomPlayer p in state.players) if (!p.isHost) gonePlayerId = p.playerId;
        state.players.RemoveAll(p => !p.isHost);
        foreach (RoomPlayer p in state.players) p.ready = false;
        state.info.playerCount = state.players.Count;
        state.info.status = RoomStatus.Waiting;
        guestConnected = false;
        guestClientId = 0;
        opponentGone = true;

        SetLobbyStatus("W");
        if (!string.IsNullOrEmpty(gonePlayerId) && lobbyId != null) _ = TryRemoveFromLobbyAsync(lobbyId, gonePlayerId); // 空いた席を、Lobbyに戻す
        RaiseUpdated();
    }

    /// <summary>(ゲスト)ホストが、いなくなった(部屋が閉じた)。</summary>
    private void HandleHostGone()
    {
        string oldLobby = lobbyId;
        string myId = SafeLocalId();
        opponentGone = true;
        ClearRoomState();
        _ = TeardownNetworkAsync();
        if (oldLobby != null) _ = TryRemoveFromLobbyAsync(oldLobby, myId);
        RoomClosed?.Invoke(RoomError.RoomClosed);
    }

    // =====================================================================
    // 決闘中の通信(IDuelChannel)
    // =====================================================================

    public bool IsHost => isHost;

    public float OneWayDelay
    {
        get
        {
            if (!isHost) return 0f;
            NetworkManager nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsListening || !guestConnected) return 0f;
            try
            {
                ulong rttMs = nm.NetworkConfig.NetworkTransport.GetCurrentRtt(guestClientId);
                return Mathf.Clamp(rttMs / 2000f, 0f, 0.5f);
            }
            catch
            {
                return 0f;
            }
        }
    }

    public bool OpponentReady => opponentReady;
    public bool HasGo => hasGo;
    public float GoWait => goWait;
    public bool OpponentGone => opponentGone;
    public bool OpponentDrew => opponentDrew;
    public bool OpponentEntered => opponentEntered;

    public void SendEnter()
    {
        SendToPeer(Msg.DuelEnter, null);
    }

    public void SendDraw()
    {
        SendToPeer(Msg.DuelDraw, null);
    }

    public void SendReady()
    {
        SendToPeer(Msg.DuelReady, null);
    }

    public void SendGo(float waitSeconds)
    {
        float wait = waitSeconds;
        SendToPeer(Msg.DuelGo, w => w.WriteValueSafe(wait));
    }

    public void SendReport(DuelReport report)
    {
        DuelReport r = report;
        SendToPeer(Msg.DuelReport, w =>
        {
            w.WriteValueSafe((byte)r.kind);
            w.WriteValueSafe(r.time);
            w.WriteValueSafe(r.onTarget);
            w.WriteValueSafe(r.distance);
        });
    }

    public void SendVerdict(DuelVerdict verdictForGuest)
    {
        DuelVerdict v = verdictForGuest;
        SendToPeer(Msg.DuelVerdict, w =>
        {
            w.WriteValueSafe((byte)v.cause);
            w.WriteValueSafe(v.myTime);
            w.WriteValueSafe(v.opponentTime);
        });
    }

    public bool TryDequeueReport(out DuelReport report)
    {
        if (reportQueue.Count > 0)
        {
            report = reportQueue.Dequeue();
            return true;
        }
        report = default;
        return false;
    }

    public bool TryTakeVerdict(out DuelVerdict v)
    {
        if (hasVerdict)
        {
            hasVerdict = false;
            v = verdict;
            return true;
        }
        v = default;
        return false;
    }

    private void ResetDuelState()
    {
        opponentReady = false;
        hasGo = false;
        goWait = 0f;
        opponentGone = false;
        opponentDrew = false;
        opponentEntered = false;
        reportQueue.Clear();
        hasVerdict = false;
    }

    // =====================================================================
    // 土台(ログイン・NetworkManager・Lobbyの維持)
    // =====================================================================

    private Task<bool> EnsureSignedInAsync()
    {
        return UgsAuth.EnsureSignedInAsync(); // ログインは、ゲーム全体で共通(ランキングなども同じ)
    }

    /// <summary>NetworkManagerを用意する。シーンに置いてあればそれを使い、無ければ、自動で作る。</summary>
    private async Task<NetworkManager> EnsureNetworkManagerAsync()
    {
        NetworkManager nm = NetworkManager.Singleton;
        if (nm == null)
        {
            GameObject go = new GameObject("NetworkManager (Room)");
            go.SetActive(false); // 設定を入れ終わるまで、動かさない
            UnityTransport transport = go.AddComponent<UnityTransport>();
            nm = go.AddComponent<NetworkManager>();
            nm.NetworkConfig = new NetworkConfig
            {
                NetworkTransport = transport,
                EnableSceneManagement = false, // シーンの移動は、各端末が、自分で行う
                ConnectionApproval = false
            };
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.SetActive(true);
        }

        if (nm.NetworkConfig != null && nm.NetworkConfig.EnableSceneManagement && !nm.IsListening)
        {
            // シーン管理が、オンのままだと、片方がシーンを移るたびに、もう片方を巻き込んでしまう
            nm.NetworkConfig.EnableSceneManagement = false;
        }

        // 前回の通信を、止めている最中なら、終わるまで待つ
        float end = Time.realtimeSinceStartup + 5f;
        while (nm != null && nm.ShutdownInProgress && Time.realtimeSinceStartup < end) await Task.Delay(30);
        if (nm != null && nm.IsListening) nm.Shutdown(); // 前の通信が残っていたら、止める
        end = Time.realtimeSinceStartup + 5f;
        while (nm != null && nm.ShutdownInProgress && Time.realtimeSinceStartup < end) await Task.Delay(30);

        return nm;
    }

    private void HookNetwork(NetworkManager nm)
    {
        UnhookNetwork();
        hooked = nm;
        nm.OnClientConnectedCallback += OnClientConnected;
        nm.OnClientDisconnectCallback += OnClientDisconnected;
    }

    private void UnhookNetwork()
    {
        if (hooked == null) return;
        try
        {
            hooked.OnClientConnectedCallback -= OnClientConnected;
            hooked.OnClientDisconnectCallback -= OnClientDisconnected;
            if (hooked.CustomMessagingManager != null) hooked.CustomMessagingManager.UnregisterNamedMessageHandler(MsgName);
        }
        catch { }
        hooked = null;
    }

    private void RegisterHandler(NetworkManager nm)
    {
        if (nm.CustomMessagingManager != null) nm.CustomMessagingManager.RegisterNamedMessageHandler(MsgName, OnMessage);
    }

    private async Task TeardownNetworkAsync()
    {
        NetworkManager nm = hooked != null ? hooked : NetworkManager.Singleton;
        UnhookNetwork();
        if (nm == null) return;

        try
        {
            if (nm.IsListening) nm.Shutdown();
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 通信を止める時にエラー: " + e.Message);
        }

        float end = Time.realtimeSinceStartup + 5f;
        while (nm != null && nm.ShutdownInProgress && Time.realtimeSinceStartup < end) await Task.Delay(30);
    }

    private void ClearRoomState()
    {
        state = null;
        isHost = false;
        lobbyId = null;
        guestClientId = 0;
        guestConnected = false;
        joining = false;
        roomGeneration++;
    }

    /// <summary>(ホスト)定期的に、部屋が生きていることを、Lobbyに知らせる。止めると、部屋が自動で消える。</summary>
    private async void HeartbeatLoop(string id, int generation)
    {
        try
        {
            while (true)
            {
                await Task.Delay((int)(HeartbeatSeconds * 1000f));
                if (generation != roomGeneration || state == null || !isHost || lobbyId != id) return;
                await LobbyService.Instance.SendHeartbeatPingAsync(id);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] ハートビートでエラー: " + e.Message);
        }
    }

    /// <summary>(ホスト)部屋の「待機中/対戦中」を、一覧に反映する。</summary>
    private async void SetLobbyStatus(string status)
    {
        if (!isHost || lobbyId == null) return;
        try
        {
            await LobbyService.Instance.UpdateLobbyAsync(lobbyId, new UpdateLobbyOptions
            {
                Data = new Dictionary<string, DataObject>
                {
                    { KeyStatus, new DataObject(DataObject.VisibilityOptions.Public, status, DataObject.IndexOptions.S2) }
                }
            });
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 部屋の状態の更新に失敗: " + e.Message);
        }
    }

    private bool staleCleaned;

    /// <summary>
    /// 前回、アプリが突然終わるなどして、残ってしまった自分の部屋を、片付ける(起動後、1回だけ)。
    /// 自分が入ったままの部屋の、ホストなら部屋を消し、ゲストなら抜ける。
    /// 部屋の中にいる間・入室の最中は、しない。
    /// </summary>
    private async Task CleanupStaleOwnLobbiesAsync()
    {
        if (staleCleaned || state != null || busy) return;
        staleCleaned = true;

        try
        {
            List<string> joined = await LobbyService.Instance.GetJoinedLobbiesAsync();
            foreach (string id in joined)
            {
                try
                {
                    await LobbyService.Instance.DeleteLobbyAsync(id); // ホストなら、部屋が消える
                }
                catch
                {
                    await TryRemoveFromLobbyAsync(id, SafeLocalId()); // ホストでなければ、抜ける
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 前回の部屋の片付けに失敗(無視してよい): " + e.Message);
        }
    }

    private static async Task TryRemoveFromLobbyAsync(string id, string playerId)
    {
        if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(playerId)) return;
        try
        {
            await LobbyService.Instance.RemovePlayerAsync(id, playerId);
        }
        catch
        {
            // すでに部屋が消えている場合など。無視してよい
        }
    }

    // =====================================================================
    // 小さな道具
    // =====================================================================

    private void RaiseUpdated()
    {
        if (state != null) RoomUpdated?.Invoke(state.Clone());
    }

    private static string SafeLocalId()
    {
        try { return AuthenticationService.Instance.PlayerId; }
        catch { return ""; }
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, float timeoutSeconds)
    {
        float end = Time.realtimeSinceStartup + timeoutSeconds;
        while (!condition())
        {
            if (Time.realtimeSinceStartup > end) return false;
            await Task.Delay(30);
        }
        return true;
    }

    private static string GenerateRoomId()
    {
        StringBuilder sb = new StringBuilder(RoomRules.IdLength);
        for (int i = 0; i < RoomRules.IdLength; i++)
        {
            sb.Append(RoomRules.IdAlphabet[UnityEngine.Random.Range(0, RoomRules.IdAlphabet.Length)]);
        }
        return sb.ToString();
    }

    /// <summary>相手から届いた文字を、安全な形に整える(制御文字を取り、長さを切る)。</summary>
    private static string Clean(string raw, int maxLength)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        StringBuilder sb = new StringBuilder(raw.Length);
        foreach (char c in raw)
        {
            if (char.IsControl(c)) continue;
            sb.Append(c);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString();
    }

    private static RoomError MapError(Exception e)
    {
        if (e is LobbyServiceException le)
        {
            string text = le.Reason.ToString() + " " + (le.Message ?? "");
            if (Has(text, "assword")) return RoomError.WrongPassword;
            if (Has(text, "Full")) return RoomError.RoomFull;
            if (Has(text, "NotFound") || Has(text, "not found")) return RoomError.NotFound;
            return RoomError.Network;
        }
        return RoomError.Network;
    }

    private static bool Has(string text, string part)
    {
        return text.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0;
    }
}

/// <summary>
/// ゲームの起動時に、通信の実装を、UGS版に入れ替える。
/// UGSを使わずに、画面だけ確かめたい時は、下の値を true にする(今まで通りの、仮の部屋になる)。
/// </summary>
public static class UgsRoomBootstrap
{
    public const bool UseMockInsteadOfOnline = false;

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
    private static void Init()
    {
        if (UseMockInsteadOfOnline) return;
        RoomSession.Service = new UgsRoomService();
    }
}
