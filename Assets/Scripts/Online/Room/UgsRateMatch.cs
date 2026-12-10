using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Netcode;
using Unity.Netcode.Transports.UTP;
using Unity.Services.Lobbies;
using Unity.Services.Lobbies.Models;
using Unity.Services.Relay;
using Unity.Services.Relay.Models;
using UnityEngine;

/// <summary>
/// レートマッチの相手探し(UgsRoomServiceの続き)。ルームマッチと同じ通信の土台(Lobby + Relay + Netcode)を使う。
///
/// 仕組み:
///  1. まず、Lobbyに「待っている人」がいないか探す(自分のレートの近く。時間とともに、範囲を広げる)。
///  2. いれば、その人の部屋に入る(自分がゲスト)。
///  3. いなければ、自分が部屋を作って待つ(自分がホスト)。待っている間も、2秒ごとに、他の待ち人を探す。
///     同時に待っていた2人がすれ違わないよう、部屋のIDが小さい方が待ち続け、大きい方が、そちらへ移る。
///  4. 2人そろったら、すぐ決闘(ホストが、立ち位置を決めて、合図を送る)。
///  5. 制限時間まで見つからなければ、失敗で返す(呼んだ側が、CPUと対戦させる)。
///
/// レートマッチの部屋には、ルームIDを付けないので、ルームマッチの一覧には、出てこない。
/// </summary>
public partial class UgsRoomService : IRateMatchService
{
    private const string KeyKind = "k";          // S3: レートマッチの部屋の印
    private const string KindRate = "RM";
    private const string KeyRating = "rt";       // N1: 待っている人のレート(範囲検索に使う)
    private const float RatePollSeconds = 2f;    // 他の待ち人を探す間隔(Lobbyの問い合わせの制限があるので、あまり短くしない)
    private const float RateConnectTimeout = 10f;
    private const float RateStartTimeout = 10f;

    private bool rateSearching;
    private volatile bool rateCancel;
    private bool rateStartReceived;
    private int rateSpawnIndex;

    public void CancelRateMatch()
    {
        rateCancel = true;
    }

    /// <summary>自分のレートを中心にした、探す範囲の半分の幅。最初は±100で、5秒ごとに+50、最大±350。</summary>
    private static int RateBand(float elapsed)
    {
        return Mathf.Min(350, 100 + 50 * Mathf.FloorToInt(elapsed / 5f));
    }

    public async Task<RateMatchResult> FindRateMatchAsync(int myRating, float timeoutSeconds)
    {
        if (rateSearching) return RateMatchResult.Fail();
        rateSearching = true;
        rateCancel = false;
        try
        {
            return await FindRateMatchCoreAsync(myRating, timeoutSeconds);
        }
        catch (OperationCanceledException)
        {
            await SafeLeaveAsync();
            return RateMatchResult.Fail(true);
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] レートマッチの相手探しに失敗: " + e);
            await SafeLeaveAsync();
            return RateMatchResult.Fail();
        }
        finally
        {
            busy = false;
            rateSearching = false;
        }
    }

    private async Task SafeLeaveAsync()
    {
        try { await LeaveRoomAsync(); }
        catch (Exception e) { Debug.LogWarning("[UgsRoomService] 片付けでエラー(無視してよい): " + e.Message); }
    }

    private async Task<RateMatchResult> FindRateMatchCoreAsync(int myRating, float timeoutSeconds)
    {
        if (!await EnsureSignedInAsync()) return RateMatchResult.Fail();

        // 前の対戦の部屋が残っていたら、片付けてから始める
        if (state != null || lobbyId != null) await LeaveRoomAsync();
        if (busy) return RateMatchResult.Fail();

        await CleanupStaleOwnLobbiesAsync();
        busy = true;

        NetworkManager nm = await EnsureNetworkManagerAsync();
        if (nm == null) return RateMatchResult.Fail();

        float start = Time.realtimeSinceStartup;
        float nextPoll = 0f;
        bool hosting = false;

        while (true)
        {
            float elapsed = Time.realtimeSinceStartup - start;
            if (rateCancel) { await SafeLeaveAsync(); return RateMatchResult.Fail(true); }
            if (elapsed >= timeoutSeconds) { await SafeLeaveAsync(); return RateMatchResult.Fail(); }

            // 待っている部屋に、ゲストが来た → 決闘を始める
            if (hosting && guestConnected && state != null && state.players.Count >= 2)
                return StartRateDuelAsHost();

            if (Time.realtimeSinceStartup >= nextPoll)
            {
                nextPoll = Time.realtimeSinceStartup + RatePollSeconds;

                // ゲストが接続中の間は、動かない
                bool someoneConnecting = hosting && guestClientId != 0;
                if (!someoneConnecting)
                {
                    Lobby target = await FindWaitingLobbyAsync(myRating, elapsed, hosting ? lobbyId : null);
                    if (target != null)
                    {
                        if (hosting)
                        {
                            // すれ違い防止: IDが小さい方が待ち続ける。自分の方が大きいなら、相手の部屋へ移る
                            if (string.CompareOrdinal(target.Id, lobbyId) < 0 && guestClientId == 0)
                            {
                                await LeaveRoomAsync();
                                hosting = false;
                                busy = true; // LeaveRoomAsyncの後も、処理中の印は保つ
                                RateMatchResult joined = await TryJoinAsGuestAsync(nm, target);
                                if (joined != null) return joined;
                            }
                        }
                        else
                        {
                            RateMatchResult joined = await TryJoinAsGuestAsync(nm, target);
                            if (joined != null) return joined;
                        }
                    }
                    else if (!hosting)
                    {
                        hosting = await StartHostingAsync(nm, myRating);
                    }
                }
            }

            await Task.Delay(100);
        }
    }

    /// <summary>待っている部屋を探して、レートが一番近いものを返す。無ければ null。</summary>
    private async Task<Lobby> FindWaitingLobbyAsync(int myRating, float elapsed, string excludeLobbyId)
    {
        try
        {
            int band = RateBand(elapsed);
            QueryLobbiesOptions options = new QueryLobbiesOptions
            {
                Count = 10,
                Filters = new List<QueryFilter>
                {
                    new QueryFilter(QueryFilter.FieldOptions.S3, KindRate, QueryFilter.OpOptions.EQ),
                    new QueryFilter(QueryFilter.FieldOptions.S2, "W", QueryFilter.OpOptions.EQ),
                    new QueryFilter(QueryFilter.FieldOptions.AvailableSlots, "0", QueryFilter.OpOptions.GT),
                    new QueryFilter(QueryFilter.FieldOptions.N1, (myRating - band).ToString(), QueryFilter.OpOptions.GE),
                    new QueryFilter(QueryFilter.FieldOptions.N1, (myRating + band).ToString(), QueryFilter.OpOptions.LE)
                }
            };
            QueryResponse response = await LobbyService.Instance.QueryLobbiesAsync(options);

            Lobby best = null;
            int bestDiff = int.MaxValue;
            foreach (Lobby l in response.Results)
            {
                if (l.Id == excludeLobbyId) continue;
                if (l.HostId == SafeLocalId()) continue;
                int r = ParseInt(GetData(l, KeyRating), myRating);
                int diff = Mathf.Abs(r - myRating);
                if (diff < bestDiff) { bestDiff = diff; best = l; }
            }
            return best;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 待ち人の検索に失敗(続けます): " + e.Message);
            return null;
        }
    }

    private static int ParseInt(string text, int fallback)
    {
        return int.TryParse(text, out int v) ? v : fallback;
    }

    /// <summary>待っている部屋を作る(自分がホスト)。成功したら true。</summary>
    private async Task<bool> StartHostingAsync(NetworkManager nm, int myRating)
    {
        try
        {
            string hostName = Clean(PlayerProfile.PlayerName, MaxNameLength);
            string avatarId = PlayerProfile.AvatarId ?? "";

            Allocation allocation = await RelayService.Instance.CreateAllocationAsync(2);
            string joinCode = await RelayService.Instance.GetJoinCodeAsync(allocation.AllocationId);

            UnityTransport transport = nm.NetworkConfig.NetworkTransport as UnityTransport;
            if (transport == null) throw new InvalidOperationException("NetworkManagerのTransportが、UnityTransportではありません。");
            transport.SetRelayServerData(AllocationUtils.ToRelayServerData(allocation, ConnectionType));

            HookNetwork(nm);
            if (!nm.StartHost()) { await TeardownNetworkAsync(); return false; }
            RegisterHandler(nm);

            CreateLobbyOptions options = new CreateLobbyOptions
            {
                IsPrivate = false,
                Data = new Dictionary<string, DataObject>
                {
                    { KeyKind, new DataObject(DataObject.VisibilityOptions.Public, KindRate, DataObject.IndexOptions.S3) },
                    { KeyStatus, new DataObject(DataObject.VisibilityOptions.Public, "W", DataObject.IndexOptions.S2) },
                    { KeyRating, new DataObject(DataObject.VisibilityOptions.Public, myRating.ToString(), DataObject.IndexOptions.N1) },
                    { KeyRelay, new DataObject(DataObject.VisibilityOptions.Member, joinCode) }
                }
            };

            Lobby lobby;
            try
            {
                lobby = await LobbyService.Instance.CreateLobbyAsync("rate", 2, options);
            }
            catch
            {
                await TeardownNetworkAsync();
                throw;
            }

            isHost = true;
            lobbyId = lobby.Id;
            guestClientId = 0;
            guestConnected = false;
            roomGeneration++;
            ResetDuelState();

            state = new RoomState { localPlayerId = LocalId };
            state.info = new RoomInfo
            {
                roomId = "RATE",
                hostName = hostName,
                hostAvatarId = avatarId,
                hasPassword = false,
                playerCount = 1,
                maxPlayers = 2,
                status = RoomStatus.Waiting
            };
            state.players.Add(new RoomPlayer
            {
                playerId = LocalId, name = hostName, avatarId = avatarId, isHost = true, ready = false, rating = myRating,
                winStreak = RatingManager.CurrentWinStreak
            });

            HeartbeatLoop(lobbyId, roomGeneration);
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 待ち部屋の作成に失敗(続けます): " + e.Message);
            ClearRoomState();
            await TeardownNetworkAsync();
            return false;
        }
    }

    /// <summary>(ホスト)ゲストがそろった。すぐ決闘を始める。</summary>
    private RateMatchResult StartRateDuelAsHost()
    {
        foreach (RoomPlayer p in state.players) p.ready = true;
        state.info.status = RoomStatus.InDuel;
        ResetDuelState();
        int spawnIndex = UnityEngine.Random.Range(0, 1000);

        BroadcastSync();
        SendTo(guestClientId, Msg.DuelStart, w => w.WriteValueSafe(spawnIndex));
        SetLobbyStatus("D");

        RoomPlayer opponent = state.Opponent;
        return new RateMatchResult
        {
            ok = true,
            isHost = true,
            spawnIndex = spawnIndex,
            opponentName = opponent != null ? opponent.name : "",
            opponentAvatarId = opponent != null ? opponent.avatarId : "",
            opponentRating = opponent != null ? opponent.rating : 0,
            opponentWinStreak = opponent != null ? opponent.winStreak : 0
        };
    }

    /// <summary>待っていた部屋に入る(自分がゲスト)。うまくいかなければ、片付けて null(探し続ける)。</summary>
    private async Task<RateMatchResult> TryJoinAsGuestAsync(NetworkManager nm, Lobby candidate)
    {
        string joinedLobbyId = null;
        try
        {
            Lobby lobby = await LobbyService.Instance.JoinLobbyByIdAsync(candidate.Id, new JoinLobbyByIdOptions());
            joinedLobbyId = lobby.Id;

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
            rateStartReceived = false;

            HookNetwork(nm);
            if (!nm.StartClient()) throw new InvalidOperationException("通信を、始められませんでした。");
            RegisterHandler(nm);

            if (!await WaitUntilAsync(() => nm.IsConnectedClient || rateCancel, RateConnectTimeout) || !nm.IsConnectedClient)
                throw new TimeoutException("ホストにつながりませんでした。");
            ThrowIfCancelled();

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

            // ホストが、決闘の合図(DuelStart)を送ってくるのを待つ(部屋の状態Syncも、先に届く)
            if (!await WaitUntilAsync(() => rateStartReceived || rateCancel, RateStartTimeout + 5f) || !rateStartReceived)
                throw new TimeoutException("ホストからの開始の合図が、届きませんでした。");
            ThrowIfCancelled();

            joining = false;
            RoomPlayer opponent = state != null ? state.Opponent : null;
            return new RateMatchResult
            {
                ok = true,
                isHost = false,
                spawnIndex = rateSpawnIndex,
                opponentName = opponent != null ? opponent.name : "",
                opponentAvatarId = opponent != null ? opponent.avatarId : "",
                opponentRating = opponent != null ? opponent.rating : 0,
                opponentWinStreak = opponent != null ? opponent.winStreak : 0
            };
        }
        catch (OperationCanceledException)
        {
            await CleanupFailedJoinAsync(joinedLobbyId);
            throw;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsRoomService] 待ち部屋への入室に失敗(探し続けます): " + e.Message);
            await CleanupFailedJoinAsync(joinedLobbyId);
            return null;
        }
        finally
        {
            joining = false;
        }
    }

    private async Task CleanupFailedJoinAsync(string joinedLobbyId)
    {
        ClearRoomState();
        await TeardownNetworkAsync();
        if (joinedLobbyId != null) await TryRemoveFromLobbyAsync(joinedLobbyId, SafeLocalId());
        busy = true; // 探している間は、処理中の印を保つ
    }

    private void ThrowIfCancelled()
    {
        if (rateCancel) throw new OperationCanceledException();
    }
}
