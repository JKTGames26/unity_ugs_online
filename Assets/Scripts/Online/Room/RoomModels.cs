using System;
using System.Collections.Generic;

/// <summary>部屋の状態。待機中は入れる。対戦中と満員は入れない。</summary>
public enum RoomStatus { Waiting, InDuel }

/// <summary>ルーム操作が失敗した理由。画面に出す文は RoomRules.ErrorMessage() で作る。</summary>
public enum RoomError
{
    None,
    NotFound,      // 部屋が見つからない(消えた・IDが違う)
    WrongPassword, // パスワードが違う
    RoomFull,      // 満員
    InDuel,        // 対戦中で入れない
    InvalidInput,  // IDやパスワードの形が正しくない
    AlreadyInRoom, // すでにどこかの部屋に入っている
    Network,       // 通信に失敗した
    RoomClosed,    // 部屋が閉じられた(ホストが抜けたなど)
    Unknown
}

/// <summary>部屋一覧に並ぶ、部屋1つ分の情報。</summary>
[Serializable]
public class RoomInfo
{
    public string roomId = "";       // 表示・検索に使うID(英数字6文字)
    public string hostName = "";
    public string hostAvatarId = "";
    public bool hasPassword;
    public int playerCount;
    public int maxPlayers = 2;
    public RoomStatus status = RoomStatus.Waiting;

    public bool IsFull => playerCount >= maxPlayers;
    public bool CanJoin => !IsFull && status == RoomStatus.Waiting;

    public RoomInfo Clone() => (RoomInfo)MemberwiseClone();
}

/// <summary>部屋の中にいる1人分の情報。</summary>
[Serializable]
public class RoomPlayer
{
    public string playerId = "";
    public string name = "";
    public string avatarId = "";
    public bool isHost;
    public bool ready;
    public int winStreak; // その人の連勝数(VS画面で、相手に見せる)
    public int rating;   // その人のレート(レートマッチで、相手のレートを知るために使う)

    public RoomPlayer Clone() => (RoomPlayer)MemberwiseClone();
}

/// <summary>自分が入っている部屋の、いまの状態。サービスは、変わるたびに、新しいコピーを渡す。</summary>
[Serializable]
public class RoomState
{
    public RoomInfo info = new RoomInfo();
    public List<RoomPlayer> players = new List<RoomPlayer>();
    public string localPlayerId = "";

    public RoomPlayer LocalPlayer
    {
        get
        {
            foreach (RoomPlayer p in players) if (p.playerId == localPlayerId) return p;
            return null;
        }
    }

    public RoomPlayer Opponent
    {
        get
        {
            foreach (RoomPlayer p in players) if (p.playerId != localPlayerId) return p;
            return null;
        }
    }

    public bool IsHost => LocalPlayer != null && LocalPlayer.isHost;

    public RoomState Clone()
    {
        RoomState s = new RoomState { info = info.Clone(), localPlayerId = localPlayerId };
        foreach (RoomPlayer p in players) s.players.Add(p.Clone());
        return s;
    }
}

/// <summary>ルーム操作の結果。ok=falseの時は、errorに理由が入る。</summary>
public class RoomResult<T>
{
    public bool ok;
    public T value;
    public RoomError error;

    public static RoomResult<T> Ok(T value) => new RoomResult<T> { ok = true, value = value };
    public static RoomResult<T> Fail(RoomError error) => new RoomResult<T> { ok = false, error = error };
}

/// <summary>全員が準備完了になって、決闘が始まる時に、両方の端末へ届く情報。</summary>
public class DuelStartInfo
{
    public int spawnIndex;            // 決闘の立ち位置の番号(両方の画面で同じ場所にするため、ホストが決める)
    public string opponentName = "";  // 自分から見た、相手の名前
    public string opponentAvatarId = "";
}

/// <summary>ルームのルール(IDやパスワードの形)と、エラーの文。</summary>
public static class RoomRules
{
    public const int IdLength = 6;
    public const int PasswordMin = 4;
    public const int PasswordMax = 4;

    /// <summary>ルームIDの文字。見間違えやすい 0 O 1 I は、使わない。</summary>
    public const string IdAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>入力されたIDを整える(前後の空白を取り、大文字にする)。</summary>
    public static string NormalizeId(string raw)
    {
        return string.IsNullOrEmpty(raw) ? "" : raw.Trim().ToUpperInvariant();
    }

    public static bool IsValidId(string id)
    {
        if (string.IsNullOrEmpty(id) || id.Length != IdLength) return false;
        foreach (char c in id) if (!IsAsciiAlnum(c)) return false;
        return true;
    }

    /// <summary>パスワードは、半角の数字4桁。</summary>
    public static bool IsValidPassword(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        if (password.Length < PasswordMin || password.Length > PasswordMax) return false;
        foreach (char c in password) if (c < '0' || c > '9') return false;
        return true;
    }

    private static bool IsAsciiAlnum(char c)
    {
        return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
    }

    public static string ErrorMessage(RoomError error)
    {
        switch (error)
        {
            case RoomError.NotFound: return Loc.T("部屋が見つかりませんでした");
            case RoomError.WrongPassword: return Loc.T("パスワードが違います");
            case RoomError.RoomFull: return Loc.T("この部屋は満員です");
            case RoomError.InDuel: return Loc.T("この部屋は、対戦中です");
            case RoomError.InvalidInput: return Loc.T("入力が正しくありません");
            case RoomError.AlreadyInRoom: return Loc.T("すでに部屋に入っています");
            case RoomError.Network: return Loc.T("通信に失敗しました。もう一度、試してください");
            case RoomError.RoomClosed: return Loc.T("部屋が閉じられました");
            default: return Loc.T("エラーが起きました");
        }
    }
}
