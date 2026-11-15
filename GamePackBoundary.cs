namespace SendGameStatusPlugin;

/// <summary>
/// 局边界收口：正常结束、切局、启动遗留三种情况都走 <see cref="GameStatusOutput.PackGame"/>。
/// 判定只看「局数（single_mode_chara_id）是否变化」：
/// - 同一局再次出现 → 继续录，不打包；
/// - 观测到不同的局 → 上一局打成不完整包（switched），并兜底扫描上一进程遗留的局（stale）；
/// - 插件启动时只登记遗留局、不打包；首个活动局若就是遗留局，视为继续录。
/// 退出 / 插件卸载不打包：URA 重启后继续同一局是常见操作，提前定死会丢掉完整包。
/// </summary>
internal static class GamePackBoundary
{
    static readonly object Gate = new();

    // 启动时目录里「有回合帧、没局包」的局；一旦确认不是活动局就收口。
    static readonly HashSet<long> LegacyGames = [];

    // 当前正在写的局；0 表示尚未观测到（刚启动 / 刚重载）。
    static long ActiveGameId;

    /// <summary>插件初始化：登记遗留局，不打包（等确定活动局再收口）</summary>
    public static void Initialize()
    {
        lock (Gate)
        {
            ActiveGameId = 0;
            LegacyGames.Clear();
            foreach (var charaId in GameStatusOutput.UnpackedGames())
                LegacyGames.Add(charaId);
        }
    }

    /// <summary>
    /// 观测到一局的响应（任意带 single_mode_chara_id 的响应、或任一回合帧）。
    /// 必须在 ActionLog / LoadLog 的 ObserveGame 之前调用：那里会清掉上一局的读档时间线。
    /// </summary>
    public static void ObserveGame(long charaId)
    {
        if (charaId <= 0)
            return;

        long previous = 0;
        var previousLoads = new List<(int turn, long at)>();
        List<long>? sweep = null;

        lock (Gate)
        {
            if (ActiveGameId == charaId)
                return;

            if (ActiveGameId != 0)
            {
                // 切局：上一局的读档时间线还没被清空，先取快照再收口。
                previous = ActiveGameId;
                previousLoads = LoadLog.Snapshot(previous);
                ActiveGameId = charaId;
                sweep = [.. LegacyGames];
                LegacyGames.Clear();
            }
            else
            {
                ActiveGameId = charaId;
                if (LegacyGames.Remove(charaId))
                    return; // 局数不变：这是上一进程没打完的同一局，继续录。

                // 局数改变（活动局不在遗留集合里）：兜底扫描遗留局。
                sweep = [.. LegacyGames];
                LegacyGames.Clear();
            }
        }

        if (previous != 0)
            CloseGame(previous, GameStatusOutput.ReasonSwitched, previousLoads);

        if (sweep is null)
            return;
        foreach (var charaId_ in sweep)
            CloseGame(charaId_, GameStatusOutput.ReasonStale, LoadLog.Snapshot(charaId_));
    }

    /// <summary>把一局收口成不完整包并清理散帧；已归档的局直接跳过</summary>
    static void CloseGame(long charaId, string reason, IEnumerable<(int turn, long at)> loads)
    {
        if (GameStatusOutput.GamePackExists(charaId))
            return;

        if (GameStatusOutput.PackGame(charaId, complete: false, reason, loads))
            GameStatusOutput.CleanupFrames(charaId);
    }
}
