using System;
using System.IO;
using System.Text.Json;

namespace SurvivalLog.SaveMgr.Tests;

/// <summary>零依赖自测入口：sdk dotnet run --project SurvivalLog.SaveMgr.Tests -c Release；exit code=失败数。</summary>
internal static class Program
{
    private static int _fail;

    private static void Check(bool cond, string name)
    {
        if (cond) { Console.WriteLine("PASS " + name); return; }
        _fail++; Console.WriteLine("FAIL " + name);
    }

    private static int Main()
    {
        IntervalPolicyTests.Run(Check);
        SavepointTests.Run(Check);
        RestoreInjectorTests.Run(Check);
        PendingRegTests.Run(Check);
        Console.WriteLine(_fail == 0 ? "ALL GREEN" : $"FAILURES={_fail}");
        return _fail;
    }
}

internal static class IntervalPolicyTests
{
    public static void Run(Action<bool, string> check)
    {
        // intervalDays<=0 恒 false（关闭自动备份）
        check(!IntervalPolicy.ShouldBackup(10, null, 0), "ShouldBackup_Off_WhenIntervalZero");
        check(!IntervalPolicy.ShouldBackup(10, 7, 0), "ShouldBackup_Off_WhenIntervalZero_EvenWithLast");
        check(!IntervalPolicy.ShouldBackup(10, null, -1), "ShouldBackup_Off_WhenIntervalNegative");

        // 首次：无 lastAutoDay 且 interval>0 → true
        check(IntervalPolicy.ShouldBackup(10, null, 3), "ShouldBackup_First_WhenNoLastDay");

        // 到/超间隔才备：last=7 interval=3 → day9 false、day10 true、day13 true
        check(!IntervalPolicy.ShouldBackup(9, 7, 3), "ShouldBackup_False_BelowInterval");
        check(IntervalPolicy.ShouldBackup(10, 7, 3), "ShouldBackup_True_AtInterval");
        check(IntervalPolicy.ShouldBackup(13, 7, 3), "ShouldBackup_True_BeyondInterval");

        // interval=1 = 每天
        check(IntervalPolicy.ShouldBackup(8, 7, 1), "ShouldBackup_EveryDay_Interval1");

        // 同日幂等
        check(IntervalPolicy.IsSameDayDuplicate(10, 10), "SameDayDuplicate_True");
        check(!IntervalPolicy.IsSameDayDuplicate(11, 10), "SameDayDuplicate_False_DifferentDay");
        check(!IntervalPolicy.IsSameDayDuplicate(10, null), "SameDayDuplicate_False_Null");
    }
}

internal static class SavepointTests
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "savemgr_sp_" + Guid.NewGuid().ToString("N"));
        try
        {
            var saves = Path.Combine(root, "Saves"); var data = Path.Combine(root, "data");
            Directory.CreateDirectory(saves); Directory.CreateDirectory(data);
            var main = Path.Combine(saves, "Save_t.bytes");
            File.WriteAllBytes(main, new byte[] { 1, 1 });
            var store = new StateStore(data);
            var staged = new System.Collections.Generic.List<string>();
            var svc = new SavepointService(store, () => "Save_t", () => main,
                () => 1, () => 10, saves,
                f => staged.Add(f), _ => { },
                waitTimeout: TimeSpan.FromSeconds(15),
                persist: () => { });

            // 结算只武装；主档未写 → 无新档
            svc.OnSettlement(10);
            svc.Tick();
            check(staged.Count == 0, "Settlement_Arms_Without_Staging");

            // 游戏写盘（mtime 越基线）→ Saves/ 新档 + lastAutoDay + 回调
            File.WriteAllBytes(main, new byte[] { 2, 2, 2 });
            File.SetLastWriteTime(main, DateTime.Now.AddSeconds(2));
            svc.Tick();
            check(staged.Count == 1 && staged[0].StartsWith("Save_") && staged[0].EndsWith(".bytes")
                  && File.Exists(Path.Combine(saves, staged[0]))
                  && store.ReadLastAutoDay("Save_t") == 10, "NewSave_On_MainWrite");

            // 同日重复结算：幂等
            svc.OnSettlement(10); svc.Tick();
            check(staged.Count == 1, "SameDay_Idempotent");

            // 间隔 3：day11/12 不备，day13 备
            var staged2 = new System.Collections.Generic.List<string>();
            var svc2 = new SavepointService(store, () => "Save_t", () => main,
                () => 3, () => 10, saves, f => staged2.Add(f), _ => { });
            foreach (var day in new[] { 11, 12, 13 })
            {
                svc2.OnSettlement(day);
                File.WriteAllBytes(main, new byte[] { (byte)day });
                File.SetLastWriteTime(main, DateTime.Now.AddSeconds(2));
                svc2.Tick();
            }
            check(staged2.Count == 1, "Interval_Respected");

            // 普通档不写盘 → 超时跳过零暂存（auto 无重试）
            var staged3 = new System.Collections.Generic.List<string>();
            var svc3 = new SavepointService(store, () => "Save_t", () => main,
                () => 1, () => 10, saves, f => staged3.Add(f), _ => { },
                waitTimeout: TimeSpan.FromMilliseconds(50));
            svc3.OnSettlement(20);
            System.Threading.Thread.Sleep(100);
            svc3.Tick();
            check(staged3.Count == 0, "Skip_When_No_Persist");

            // 手动：SaveGame 前两轮被静默拒 → 第 3 轮落盘成功（重试机制）
            var staged4 = new System.Collections.Generic.List<string>();
            var persistCalls = 0;
            var svc4 = new SavepointService(store, () => "Save_t", () => main,
                () => 1, () => 10, saves, f => staged4.Add(f), _ => { },
                waitTimeout: TimeSpan.FromMilliseconds(50),
                persist: () => { if (++persistCalls >= 3) { File.WriteAllBytes(main, new byte[] { 7 }); File.SetLastWriteTime(main, DateTime.Now.AddSeconds(2)); } });
            svc4.ManualSaveNow();
            for (var k = 0; k < 8; k++) { System.Threading.Thread.Sleep(60); svc4.Tick(); }
            check(staged4.Count == 1 && persistCalls == 3, "Manual_Retries_Until_Persist");

            // 结算：游戏在 2s 队列排空前已写完主档，凭 Postfix 当场采到的 baselineMtime 仍可命中
            var stagedBase = new System.Collections.Generic.List<string>();
            var svcBase = new SavepointService(store, () => "Save_base", () => main,
                () => 1, () => 10, saves, f => stagedBase.Add(f), _ => { });
            var preWriteMtime = File.GetLastWriteTime(main);
            File.WriteAllBytes(main, new byte[] { 5, 6, 7, 8 });
            File.SetLastWriteTime(main, preWriteMtime.AddSeconds(2));
            svcBase.OnSettlement(30, preWriteMtime);
            svcBase.Tick();
            check(stagedBase.Count == 1 && store.ReadLastAutoDay("Save_base") == 30,
                "Settlement_BaselineMtime_CapturesPreDrainWrite");

            // 保护上限：文件数超限拦截手动存档（不调 persist，不计 .bak）
            var qDir = Path.Combine(root, "SavesQuota");
            Directory.CreateDirectory(qDir);
            var qMain = Path.Combine(qDir, "Save_q0.bytes");
            File.WriteAllBytes(qMain, new byte[10]);
            File.WriteAllBytes(Path.Combine(qDir, "Save_q1.bytes"), new byte[10]);
            File.WriteAllBytes(Path.Combine(qDir, "Save_q2.bytes.bak"), new byte[999]);
            var qStaged = new System.Collections.Generic.List<string>();
            var qPersist = 0;
            var autoBlocked = new System.Collections.Generic.List<string>();
            var svcQ = new SavepointService(store, () => "Save_q0", () => qMain,
                () => 1, () => 10, qDir, f => qStaged.Add(f), _ => { },
                persist: () => qPersist++,
                onAutoLimitBlocked: m => autoBlocked.Add(m),
                maxCloudFiles: 2, maxCloudBytes: 1024 * 1024);
            var errCount = svcQ.ManualSaveNow();
            check(errCount != null && errCount.Contains("清理") && qPersist == 0,
                "Quota_Blocks_Manual_WhenFileCountReached");

            // 保护上限：自动存档超限时跳过武装并触发提醒回调
            var qMtime0 = File.GetLastWriteTime(qMain);
            File.WriteAllBytes(qMain, new byte[12]);
            File.SetLastWriteTime(qMain, qMtime0.AddSeconds(2));
            svcQ.OnSettlement(40, qMtime0);
            svcQ.Tick();
            check(qStaged.Count == 0 && autoBlocked.Count == 1 && autoBlocked[0].Contains("保护上限"),
                "Quota_Blocks_Auto_AndNotifies");

            // 保护上限：手动清理后立即可恢复手动与自动存档
            File.Delete(Path.Combine(qDir, "Save_q1.bytes"));
            check(svcQ.CheckQuota() == null, "Quota_Recovers_AfterManualCleanup");
            var errAfter = svcQ.ManualSaveNow();
            check(errAfter == null && qPersist == 1, "Quota_Allows_Manual_AfterCleanup");

            // 保护上限：总容量超限拦截手动存档（同时确认 .bak 不计入容量）
            var qBytesPersist = 0;
            var svcQB = new SavepointService(store, () => "Save_q0", () => qMain,
                () => 1, () => 10, qDir, _ => { }, _ => { },
                persist: () => qBytesPersist++,
                maxCloudFiles: 100, maxCloudBytes: 100);
            check(svcQB.CheckQuota() == null, "Quota_Ignores_BakBytes");
            var svcQBHit = new SavepointService(store, () => "Save_q0", () => qMain,
                () => 1, () => 10, qDir, _ => { }, _ => { },
                persist: () => qBytesPersist++,
                maxCloudFiles: 100, maxCloudBytes: 10);
            var errBytes = svcQBHit.ManualSaveNow();
            check(errBytes != null && errBytes.Contains("MB") && qBytesPersist == 0,
                "Quota_Blocks_Manual_WhenBytesReached");

            // 审查回归 1：ManualSaveNow 调 persist 抛异常后不留幽灵 _pending（超时绝不后台重试）
            var ghostCalls = 0;
            var ghostStaged = new System.Collections.Generic.List<string>();
            var svcGhost = new SavepointService(store, () => "Save_ghost", () => main,
                () => 1, () => 10, saves, f => ghostStaged.Add(f), _ => { },
                waitTimeout: TimeSpan.FromMilliseconds(30),
                persist: () => { ghostCalls++; throw new InvalidOperationException("too-early"); });
            var errGhost = svcGhost.ManualSaveNow();
            System.Threading.Thread.Sleep(60);
            svcGhost.Tick();
            check(errGhost == "too-early" && ghostCalls == 1 && ghostStaged.Count == 0,
                "Manual_PersistThrows_DoesNotLeaveGhostPending");

            // 审查回归 2：进行中的手动存档不会被跨天 OnSettlement 覆写
            var raceStaged = new System.Collections.Generic.List<string>();
            var svcRace = new SavepointService(store, () => "Save_race", () => main,
                () => 1, () => 10, saves, f => raceStaged.Add(f), _ => { },
                waitTimeout: TimeSpan.FromMilliseconds(30),
                persist: () => { });
            svcRace.ManualSaveNow();
            svcRace.OnSettlement(11);
            System.Threading.Thread.Sleep(60);
            svcRace.Tick(); // 重试 #1
            System.Threading.Thread.Sleep(60);
            svcRace.Tick(); // 重试 #2
            System.Threading.Thread.Sleep(60);
            svcRace.Tick(); // 超时回调 null（仅 manual 触发，证明未被 auto 覆写）
            check(raceStaged.Count == 1 && raceStaged[0] == null,
                "Manual_NotOverwritten_By_OnSettlement");

            // 审查回归 3：savesDir 惰性解析（构造期为 null、运行期就绪后限额与落盘均生效）
            var lazyReady = false;
            var lazyDir = Path.Combine(root, "SavesLazy");
            Directory.CreateDirectory(lazyDir);
            var lazyMain = Path.Combine(lazyDir, "Save_l0.bytes");
            File.WriteAllBytes(lazyMain, new byte[20]);
            var lazyStaged = new System.Collections.Generic.List<string>();
            var svcLazy = new SavepointService(store, () => "Save_l0", () => lazyMain,
                () => 1, () => 10, () => lazyReady ? lazyDir : null,
                f => lazyStaged.Add(f), _ => { },
                maxCloudFiles: 1, maxCloudBytes: 1024 * 1024);
            lazyReady = true;
            check(svcLazy.CheckQuota() != null, "LazySavesDir_ResolvesAfterBoot");

            // 审查回归 4：同秒撞名（含孤儿 .bak）按 +1s 顺延，产出名严格通过 IsTimestampName
            var colDir = Path.Combine(root, "SavesCol");
            Directory.CreateDirectory(colDir);
            var colMain = Path.Combine(colDir, "Save_c0.bytes");
            File.WriteAllBytes(colMain, new byte[] { 1, 2, 3 });
            var now = DateTime.Now;
            File.WriteAllBytes(Path.Combine(colDir, "Save_" + now.ToString("yyyy_MM_dd_HH_mm_ss") + ".bytes"), new byte[] { 9 });
            File.WriteAllBytes(Path.Combine(colDir, "Save_" + now.AddSeconds(1).ToString("yyyy_MM_dd_HH_mm_ss") + ".bytes.bak"), new byte[] { 9 });
            var colStaged = new System.Collections.Generic.List<string>();
            var svcCol = new SavepointService(store, () => "Save_c0", () => colMain,
                () => 1, () => 10, colDir, f => colStaged.Add(f), _ => { });
            var colM0 = File.GetLastWriteTime(colMain);
            File.WriteAllBytes(colMain, new byte[] { 4, 5, 6 });
            File.SetLastWriteTime(colMain, colM0.AddSeconds(2));
            svcCol.OnSettlement(50, colM0);
            svcCol.Tick();
            check(colStaged.Count == 1 && RestoreInjector.IsTimestampName(colStaged[0])
                  && !File.Exists(Path.Combine(colDir, colStaged[0] + ".bak")),
                "TimestampCollision_StepsSecond_AndPassesIsTimestampName");

            // StateStore 往返
            store.WriteLastAutoDay("Save_x", 7);
            check(new StateStore(data).ReadLastAutoDay("Save_x") == 7, "State_RoundTrip");

            // ReadStable mtime 栅栏
            var src = Path.Combine(root, "w.bytes");
            File.WriteAllBytes(src, new byte[] { 1, 2, 3 });
            var fence = false;
            try { BackupStore.ReadStable(src, () => { File.WriteAllBytes(src, new byte[] { 9 }); File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddSeconds(3)); }); }
            catch (System.IO.IOException) { fence = true; }
            check(fence, "ReadStable_Fence_Rejects_MidWriteChange");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

internal static class RestoreInjectorTests
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "savemgr_ri_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, "Save_a.bytes"), "x");
            check(RestoreInjector.PathIsFree(root, "Save_b"), "PathIsFree_True_New");
            check(!RestoreInjector.PathIsFree(root, "Save_a"), "PathIsFree_False_Existing");
            check(!RestoreInjector.PathIsFree(root, "Save_a.bytes"), "PathIsFree_False_Existing_WithExt");
            check(RestoreInjector.PathIsFree(root, "Save_b.bytes"), "PathIsFree_True_New_WithExt");

            // 名字生成器恒返回已占名 → 重试 3 次后失败，且目录零写入
            var made = RestoreInjector.ResolveFreeName(root, () => "Save_a", maxTries: 3);
            var wrote = Directory.GetFiles(root, "*.bytes").Length;
            check(made == null && wrote == 1, "RetryUntilFree_Fails_After3");

            // 第二次返回新名 → 成功
            var n = 0;
            var ok = RestoreInjector.ResolveFreeName(root, () => n++ == 0 ? "Save_a" : "Save_new", maxTries: 3);
            check(ok == "Save_new", "RetryUntilFree_SecondTry_Wins");

            // 孤儿 .bak 占用也算不空闲（会被 LoadWithBackupFallback 配对旧字节）
            File.WriteAllText(Path.Combine(root, "Save_c.bytes.bak"), "old");
            check(!RestoreInjector.PathIsFree(root, "Save_c"), "PathIsFree_False_WhenOnlyBakExists");

            // Name 时间戳律校验
            check(RestoreInjector.IsTimestampName("Save_2026_10_31_21_15_55.bytes"), "IsTimestampName_True_Valid");
            check(RestoreInjector.IsTimestampName("Save_2026_10_31_21_15_55"), "IsTimestampName_True_NoExt");
            check(!RestoreInjector.IsTimestampName("Save_2026_10_31_21_15_55_2.bytes"), "IsTimestampName_False_Suffixed");
            check(!RestoreInjector.IsTimestampName("探针注入"), "IsTimestampName_False_NotTimestamp");

            // ReadStable mtime 栅栏：读取中途文件被改写+mtime 翻新 → 抛 IOException
            var src = Path.Combine(root, "writable.bytes");
            File.WriteAllBytes(src, new byte[] { 1, 2, 3 });
            var fenceThrown = false;
            try
            {
                BackupStore.ReadStable(src, () =>
                {
                    File.WriteAllBytes(src, new byte[] { 9, 9, 9, 9 });
                    File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddSeconds(3));
                });
            }
            catch (System.IO.IOException) { fenceThrown = true; }
            check(fenceThrown, "ReadStable_Fence_Rejects_MidWriteChange");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}

internal static class PendingRegTests
{
    public static void Run(Action<bool, string> check)
    {
        // 往返：file+source 保留（无尽类型回填源随队列落盘）
        var a = PendingReg.Serialize(new[] { new PendingReg("Save_1.bytes", "主档.bytes") });
        var b = PendingReg.Deserialize(a);
        check(b.Count == 1 && b[0].File == "Save_1.bytes" && b[0].Source == "主档.bytes",
            "PendingReg_RoundTrip_KeepsFileAndSource");

        // 旧格式兼容：纯 string[]（1.0.0 pending.json）→ source=null（注册侧回落当前档名）
        var legacy = PendingReg.Deserialize("[\"Save_a.bytes\",\"Save_b.bytes\"]");
        check(legacy.Count == 2 && legacy[0].File == "Save_a.bytes" && legacy[0].Source == null
              && legacy[1].File == "Save_b.bytes" && legacy[1].Source == null,
            "PendingReg_LegacyStringArray_SourceNull");

        // 新旧混排（升级瞬间崩溃的最坏现场）
        var mixed = PendingReg.Deserialize("[\"Save_a.bytes\",{\"f\":\"Save_b.bytes\",\"s\":\"x.bytes\"}]");
        check(mixed.Count == 2 && mixed[0].Source == null && mixed[1].File == "Save_b.bytes" && mixed[1].Source == "x.bytes",
            "PendingReg_MixedFormats_Tolerated");

        // source=null 序列化省略 s，往返仍 null
        var c = PendingReg.Serialize(new[] { new PendingReg("Save_2.bytes", null) });
        check(!c.Contains("\"s\""), "PendingReg_NullSource_OmittedInJson");
        check(PendingReg.Deserialize(c)[0].Source == null, "PendingReg_NullSource_RoundTrip");

        // 空队列 / null 队列
        check(PendingReg.Deserialize(PendingReg.Serialize(new PendingReg[0])).Count == 0, "PendingReg_EmptyRoundTrip");
        check(PendingReg.Deserialize(PendingReg.Serialize(null)).Count == 0, "PendingReg_NullList_SerializesEmpty");

        // 坏 JSON / 空 / 非数组根 / 缺 f 的对象 → 空表或跳过，不抛
        check(PendingReg.Deserialize(null).Count == 0, "PendingReg_NullJson_Empty");
        check(PendingReg.Deserialize("").Count == 0, "PendingReg_EmptyJson_Empty");
        check(PendingReg.Deserialize("garbage{").Count == 0, "PendingReg_BadJson_Empty");
        check(PendingReg.Deserialize("{\"f\":\"x\"}").Count == 0, "PendingReg_NonArrayRoot_Empty");
        check(PendingReg.Deserialize("[{\"s\":\"only_source\"}]").Count == 0, "PendingReg_ObjectWithoutFile_Skipped");
    }
}
