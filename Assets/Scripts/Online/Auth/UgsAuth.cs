using System;
using System.Threading.Tasks;
using Unity.Services.Authentication;
using Unity.Services.Core;
using Unity.Services.Core.Environments; // SetEnvironmentName を使うために必要
using UnityEngine;

/// <summary>
/// UGSへの匿名ログインを、ゲーム全体で1つにまとめた窓口。ルームマッチ・レートマッチ・ランキングが、共通で使う。
/// 何度呼んでも、ログインは1回だけ。ログインできたら true を返す。
/// </summary>
public static class UgsAuth
{
    private static Task<bool> initTask;

    public static Task<bool> EnsureSignedInAsync()
    {
        if (initTask == null || (initTask.IsCompleted && !initTask.Result)) initTask = InitAsync();
        return initTask;
    }

    private static async Task<bool> InitAsync()
    {
        try
        {
            if (UnityServices.State == ServicesInitializationState.Uninitialized)
            {
                // 検証用と本番で、環境(データの置き場)を分ける
                var options = new InitializationOptions().SetEnvironmentName(BuildConfig.UgsEnvironment);
                await UnityServices.InitializeAsync(options);
                Debug.Log("[UgsAuth] UGS環境: " + BuildConfig.UgsEnvironment + "  (" + BuildConfig.Describe() + ")");
            }

            if (!AuthenticationService.Instance.IsSignedIn)
            {
#if UNITY_EDITOR
                // エディタで、2つ同時に動かして試す時、別々のプレイヤーとして扱うための名前(プロジェクトの場所で決める)
                AuthenticationService.Instance.SwitchProfile("ed" + Mathf.Abs(Application.dataPath.GetHashCode()).ToString());
#endif
                await AuthenticationService.Instance.SignInAnonymouslyAsync();
            }
            return AuthenticationService.Instance.IsSignedIn;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[UgsAuth] UGSの初期化・ログインに失敗しました。Unity Cloudのプロジェクトと、つながっているか確認してください。\n" + e);
            return false;
        }
    }
}
