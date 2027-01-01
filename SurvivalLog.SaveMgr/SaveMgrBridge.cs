using System;
using System.Collections.Generic;
using HarmonyLib;

namespace SurvivalLog.SaveMgr;

/// <summary>
/// JS → C# 主动通知桥（Harmony Prefix on BaseWebView.HandleMessageEmitted）：
/// 注意：严禁挂 [HarmonyPatch] 特性，否则 SaveMgrPlugin.InstallPatches() 扫描程序集会二次打补丁！
/// 由 SaveMgrPlugin.Load() 显式调用 Install()，失败时自动降级回 __smDrain 轮询。
/// </summary>
internal static class SaveMgrBridge
{
    private const string PrefixTag = "__SAVEMGR__:";
    private static bool _attempted;
    private static readonly HashSet<string> Warned = new();

    internal static bool Installed { get; private set; }

    internal static void Install()
    {
        if (_attempted) return;
        _attempted = true;
        try
        {
            var target = AccessTools.Method(
                typeof(Vuplex.WebView.Internal.BaseWebView),
                "HandleMessageEmitted",
                new[] { typeof(string) });
            if (target == null)
            {
                SaveMgrPlugin.Trace("HandleMessageEmitted 缺失，按钮通信降级回轮询");
                return;
            }

            var h = new Harmony(SaveMgrPlugin.Guid + ".bridge");
            h.Patch(target, prefix: new HarmonyMethod(typeof(SaveMgrBridge), nameof(HandleMessagePrefix)));
            Installed = true;
            SaveMgrPlugin.Trace("主动通知桥已挂（HandleMessageEmitted）：立即存档改走 vuplex.postMessage，轮询清零");
        }
        catch (Exception e)
        {
            SaveMgrPlugin.Trace("主动通知桥安装异常（降级回轮询）: " + e.Message);
        }
    }

    private static bool HandleMessagePrefix(string __0)
    {
        if (string.IsNullOrEmpty(__0)) return true;
        bool own = __0.StartsWith(PrefixTag, StringComparison.Ordinal);
        try
        {
            if (!own) return true;
            if (SaveMgrPlugin.Enabled == null || SaveMgrPlugin.Enabled.Value)
            {
                var payload = __0.Substring(PrefixTag.Length);
                if (payload.StartsWith("act:", StringComparison.Ordinal))
                {
                    var act = payload.Substring(4);
                    if (!string.IsNullOrEmpty(act))
                        SaveMgrRuntime.Enqueue(() => MenuButtons.HandleOne(act));
                }
            }
            return false;
        }
        catch (Exception e)
        {
            if (Warned.Add("prefix"))
                SaveMgrPlugin.Trace("主动通知桥处理异常: " + e.Message);
            return !own;
        }
    }
}
