using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Leaderboards;
using UnityEngine;

/// <summary>ランキングの1行分。</summary>
public class RankingEntry
{
    public int rank;          // 1位から始まる順位
    public string playerId;
    public string name;
    public string avatarId;
    public int rating;
    public bool isMe;
}

/// <summary>ランキングの取得結果。</summary>
public class RankingResult
{
    public bool ok;
    public List<RankingEntry> entries = new List<RankingEntry>(); // 上位(レートの高い順)
    public RankingEntry me;   // 自分の順位(100位より下でも入る)。まだ載っていなければ null
}

/// <summary>
/// 全プレイヤーのレートランキング。Unity Gaming Services の Leaderboards を使う。
///
/// ・ダッシュボードで作る Leaderboard の ID は、下の LeaderboardId と同じにする
///   (並び順: Descending=大きい順 / 更新: Latest=最新の値で上書き。「Keep best」だと、レートが下がっても反映されない)
/// ・自分のレートは、「レート・名前・アバターが前回の送信から変わっていたら」送る(RatingManagerに、通信は入れない)。
///   名前とアバターは、スコアに付けるメタデータとして送るので、ゲームで付けた名前がそのまま出る。
/// ・レートマッチを1回も遊んでいない人は、載せない。
///
/// 注意: スコアは、各端末から送る方式なので、改造された端末からは、嘘のレートを送れてしまう。
/// 本格的に防ぐ時は、Cloud Code から送る方式に、替える。
/// </summary>
public static class RankingService
{
    public const string LeaderboardId = "rating";
    public const int TopCount = 100;

    private const string SubmittedKeyPrefs = "RankingSubmittedSig";

    [Serializable]
    private class Meta { public string n; public string a; }

    private static bool submitting;

    /// <summary>自分のレートが載せる条件を満たすか(レートマッチを1回以上、遊んでいる)。</summary>
    public static bool HasPlayedRated => RatingManager.TotalMatches > 0;

    private static string CurrentSignature()
    {
        return RatingManager.CurrentRating + "|" + (PlayerProfile.PlayerName ?? "") + "|" + (PlayerProfile.AvatarId ?? "");
    }

    /// <summary>
    /// 自分のレートを、必要なら送る(前回と同じなら、何もしない)。何度呼んでもよく、失敗しても例外は出さない。
    /// 戻り値は、送れた(または、送る必要が無かった)か。
    /// </summary>
    public static async Task<bool> SubmitMyRatingIfNeededAsync()
    {
        if (submitting || !HasPlayedRated) return false;
        string signature = CurrentSignature();
        if (PlayerPrefs.GetString(SubmittedKeyPrefs, "") == signature) return true;

        submitting = true;
        try
        {
            if (!await UgsAuth.EnsureSignedInAsync()) return false;

            var metadata = new Dictionary<string, string>
            {
                { "n", Trim(PlayerProfile.PlayerName, 16) },
                { "a", Trim(PlayerProfile.AvatarId, 64) }
            };
            await LeaderboardsService.Instance.AddPlayerScoreAsync(
                LeaderboardId, RatingManager.CurrentRating, new AddPlayerScoreOptions { Metadata = metadata });

            PlayerPrefs.SetString(SubmittedKeyPrefs, signature);
            PlayerPrefs.Save();
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[RankingService] レートの送信に失敗: " + e.Message);
            return false;
        }
        finally
        {
            submitting = false;
        }
    }

    /// <summary>上位100位と、自分の順位を取る。通信できなければ ok=false。</summary>
    public static async Task<RankingResult> FetchAsync()
    {
        RankingResult result = new RankingResult();
        try
        {
            if (!await UgsAuth.EnsureSignedInAsync()) return result;

            // 自分の最新のレートを、先に送っておく(自分の分が、古いままにならないように)
            await SubmitMyRatingIfNeededAsync();

            string myId = AuthenticationService.Instance.PlayerId;

            var page = await LeaderboardsService.Instance.GetScoresAsync(
                LeaderboardId, new GetScoresOptions { Offset = 0, Limit = TopCount, IncludeMetadata = true });

            int index = 0;
            foreach (var e in page.Results)
            {
                RankingEntry entry = ToEntry(e.PlayerId, e.PlayerName, e.Score, e.Metadata, index + 1, myId);
                result.entries.Add(entry);
                if (entry.isMe) result.me = entry;
                index++;
            }

            // 自分が100位より下にいても、順位を知らせる
            if (result.me == null && HasPlayedRated)
            {
                try
                {
                    var mine = await LeaderboardsService.Instance.GetPlayerScoreAsync(
                        LeaderboardId, new GetPlayerScoreOptions { IncludeMetadata = true });
                    result.me = ToEntry(mine.PlayerId, mine.PlayerName, mine.Score, mine.Metadata, mine.Rank + 1, myId);
                }
                catch (Exception)
                {
                    // まだ載っていない(送信の反映待ちなど)。順位なしで返す
                }
            }

            result.ok = true;
            return result;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[RankingService] ランキングの取得に失敗: " + e.Message);
            return result;
        }
    }

    private static RankingEntry ToEntry(string playerId, string playerName, double score, string metadataJson, int rank, string myId)
    {
        Meta meta = null;
        if (!string.IsNullOrEmpty(metadataJson))
        {
            try { meta = JsonUtility.FromJson<Meta>(metadataJson); } catch { }
        }

        string name = meta != null && !string.IsNullOrEmpty(meta.n) ? meta.n : StripSuffix(playerName);
        return new RankingEntry
        {
            rank = rank,
            playerId = playerId,
            name = NameFilter.Sanitize(name),
            avatarId = meta != null ? meta.a ?? "" : "",
            rating = Mathf.RoundToInt((float)score),
            isMe = playerId == myId
        };
    }

    /// <summary>UGSが付ける「Name#1234」の、#以降を取る(メタデータが無い時の予備)。</summary>
    private static string StripSuffix(string playerName)
    {
        if (string.IsNullOrEmpty(playerName)) return "???";
        int i = playerName.IndexOf('#');
        return i > 0 ? playerName.Substring(0, i) : playerName;
    }

    private static string Trim(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s.Substring(0, max);
    }
}
