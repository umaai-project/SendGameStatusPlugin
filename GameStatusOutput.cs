using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SendGameStatusPlugin;

internal static class GameStatusOutput
{
    /// <summary>正常打完：育成终局帧已落盘</summary>
    public const string ReasonNormalEnd = "normal_end";

    /// <summary>切局：观测到新的育成 ID，上一局被放弃</summary>
    public const string ReasonSwitched = "switched";

    /// <summary>启动遗留：上一进程留下的散帧，且当前活动局不是它</summary>
    public const string ReasonStale = "stale";

    static readonly JsonSerializerSettings Settings = new()
    {
        NullValueHandling = NullValueHandling.Ignore
    };

    static readonly object WriteGate = new();

    // 同一 (charaId, turn) 的重复调用计数器；按 (charaId, turn) 复合 key 累计 N。
    // 进程内有效，不跨插件重载保留。
    static readonly Dictionary<(long charaId, int turn), int> TurnSequence = [];

    public static string PluginDataDirectory { get; private set; } = Path.Combine("PluginData", "SendGameStatusPlugin");

    public static void Configure(string pluginDataDirectory)
        => PluginDataDirectory = pluginDataDirectory;

    public static void WritePluginData(object payload, int turn)
    {
        // 兜底收口：任何回合帧都要先过局边界，覆盖 start / check_event / load 之外的路径。
        GamePackBoundary.ObserveGame(GetSingleModeCharaId(payload));
        lock (WriteGate)
        {
            Write(PluginDataDirectory, payload, turn);
        }
    }

    public static void WriteScenarioData(object payload, int turn)
        => WritePluginData(payload, turn);

    /// <summary>
    /// 终局帧专用输出：game{charaId}_finalScore.json，按育成 ID 区分不同局。
    /// 不写 thisTurn.json、不参与回合序号计数——终局帧不进决策链路。
    /// 帧内同时携带整局玩家动作（actions），与终局数据一次原子落盘。
    /// </summary>
    public static void WriteFinalScore(object payload, long charaId)
    {
        lock (WriteGate)
        {
            Directory.CreateDirectory(PluginDataDirectory);
            var json = JsonConvert.SerializeObject(payload, Formatting.Indented, Settings);
            WriteAtomically(Path.Combine(PluginDataDirectory, $"game{charaId}_finalScore.json"), json);
        }
    }

    static void Write(string directory, object payload, int turn)
    {
        Directory.CreateDirectory(directory);
        var charaId = GetSingleModeCharaId(payload);
        var sequence = NextSequence(charaId, turn);

        var fileName = sequence > 1
            ? $"game{charaId}_turn{turn}_{sequence}.json"
            : $"game{charaId}_turn{turn}.json";
        var turnPath = Path.Combine(directory, fileName);
        var currentTurnPath = Path.Combine(directory, "thisTurn.json");

        Exception? lastException = null;
        for (var tried = 0; tried < 10; tried++)
        {
            try
            {
                var json = JsonConvert.SerializeObject(payload, Formatting.Indented, Settings);
                WriteAtomically(turnPath, json);
                WriteAtomically(currentTurnPath, json);
                return;
            }
            catch (Exception ex)
            {
                lastException = ex;
                Thread.Sleep(500);
            }
        }

        throw new IOException($"写入 {currentTurnPath} 失败，已重试 10 次。", lastException);
    }

    /// <summary>
    /// 同一 (charaId, turn) 的下一次序号；首调返回 1。
    /// </summary>
    static int NextSequence(long charaId, int turn)
    {
        var key = (charaId, turn);
        var n = TurnSequence.TryGetValue(key, out var current) ? current + 1 : 1;
        TurnSequence[key] = n;
        return n;
    }

    /// <summary>
    /// 从 payload 的 baseGame.single_mode_chara_id 取育成 ID。
    /// 要求 payload 实现 IHasBaseGame；不实现时返回 0。
    /// </summary>
    static long GetSingleModeCharaId(object payload)
        => payload is IHasBaseGame { baseGame: { } baseGame }
            ? baseGame.single_mode_chara_id
            : 0;

    /// <summary>
    /// 局级摘要：正常写进终局帧的 review 段，也作为局包内 game{id}_pack.json 的内容（不单独落盘）。
    /// </summary>
    public sealed class ReviewMeta
    {
        public int schema = 1;
        /// <summary>本局育成 ID，供合并旧包时校验同一局</summary>
        public long charaId;
        /// <summary>本局是否正常打完；false = 切局 / 启动遗留收口的不完整局</summary>
        public bool complete;
        /// <summary>打包来源：normal_end / switched / stale</summary>
        public string? reason;
        /// <summary>包内是否含终局帧</summary>
        public bool hasFinalFrame;
        /// <summary>是否由旧的不完整包合并重建（仅包内 pack.json 有，终局帧 review 里省略）</summary>
        public bool? merged;
        public int startTurn;
        public int endTurn;
        public bool midEntry;
        public int frameCount;
        /// <summary>包内条目总数（回合帧 + 终局帧 + ai-decision，不含 pack.json 自身，仅 pack.json 有）</summary>
        public int? entryCount;
        public int[] missingTurns = [];
        public long firstCapturedAt;
        public long lastCapturedAt;
        /// <summary>打包时刻（Unix 毫秒，仅 pack.json 有）</summary>
        public long? packedAt;
        public List<Dictionary<string, object>> loads = [];
        public string pluginVersion = "";
        public object? ai;
    }

    static readonly Regex TurnFilePattern =
        new(@"^game(\d+)_turn(\d+)(?:_(\d+))?\.json$", RegexOptions.Compiled);

    /// <summary>局包路径（与帧同目录的 game{id}.zip，目录保持扁平）</summary>
    public static string GamePackPath(long charaId)
        => Path.Combine(PluginDataDirectory, $"game{charaId}.zip");

    /// <summary>旧版归档位置（records/game{id}.zip）：只读兼容，新包不再写这里</summary>
    static string LegacyGamePackPath(long charaId)
        => Path.Combine(PluginDataDirectory, "records", $"game{charaId}.zip");

    /// <summary>本局是否已归档（扁平位置或旧 records 位置存在即算，重复终局不再重打）</summary>
    public static bool GamePackExists(long charaId)
        => File.Exists(GamePackPath(charaId)) || File.Exists(LegacyGamePackPath(charaId));

    /// <summary>已存在的局包路径（扁平优先，其次旧 records 位置）</summary>
    static string? ExistingPackPath(long charaId)
    {
        var flat = GamePackPath(charaId);
        if (File.Exists(flat))
            return flat;
        var legacy = LegacyGamePackPath(charaId);
        return File.Exists(legacy) ? legacy : null;
    }

    /// <summary>目录里「有回合帧、没局包」的育成 ID（插件启动时登记遗留局用，不打包）</summary>
    public static IReadOnlyList<long> UnpackedGames()
    {
        lock (WriteGate)
        {
            if (!Directory.Exists(PluginDataDirectory))
                return [];

            var ids = new HashSet<long>();
            foreach (var path in Directory.EnumerateFiles(PluginDataDirectory, "*.json"))
            {
                var match = TurnFilePattern.Match(Path.GetFileName(path));
                if (match.Success)
                    ids.Add(long.Parse(match.Groups[1].Value));
            }

            return ids.Where(id => !GamePackExists(id)).OrderBy(id => id).ToList();
        }
    }

    /// <summary>
    /// 枚举本局回合帧并按目录派生局级摘要。
    /// complete / reason 由调用方按局边界给定；没有回合帧时用 finalTurn 兜底。
    /// </summary>
    public static ReviewMeta BuildReview(
        long charaId,
        int finalTurn,
        IEnumerable<(int turn, long at)> loads,
        bool complete,
        string reason)
    {
        var frames = TurnFiles(charaId);
        var review = new ReviewMeta
        {
            charaId = charaId,
            complete = complete,
            reason = reason,
            hasFinalFrame = File.Exists(FinalScorePath(charaId)),
            pluginVersion = PluginVersion(),
            loads = [],
        };
        foreach (var (turn, at) in loads)
            review.loads.Add(new Dictionary<string, object> { ["turn"] = turn, ["at"] = at });

        if (frames.Count == 0)
        {
            review.startTurn = finalTurn;
            review.endTurn = finalTurn;
            review.midEntry = true;
            return review;
        }

        var turns = frames.Select(frame => frame.turn).Distinct().OrderBy(turn => turn).ToArray();
        review.startTurn = turns[0];
        review.endTurn = turns[^1];
        review.frameCount = frames.Count;
        review.missingTurns = Enumerable.Range(review.startTurn, review.endTurn - review.startTurn + 1)
            .Except(turns).Take(200).ToArray();
        review.midEntry = turns[0] > 0 || !ReadIsFullGame(frames.OrderBy(frame => frame.turn).First().path);
        review.firstCapturedAt = frames.Min(frame => frame.mtime);
        review.lastCapturedAt = frames.Max(frame => frame.mtime);
        var aiPath = AiDecisionPath(charaId);
        if (File.Exists(aiPath))
        {
            try
            {
                var ai = JObject.Parse(File.ReadAllText(aiPath));
                review.ai = new Dictionary<string, object?>
                {
                    ["present"] = true,
                    ["turn"] = ai.Value<int?>("turn"),
                    ["firstTurn"] = ai.Value<int?>("firstTurn"),
                    ["lastTurn"] = ai.Value<int?>("lastTurn"),
                    ["expected"] = ai.Value<double?>("expected"),
                    ["rank"] = ai.Value<string>("rank"),
                    ["writtenAt"] = ai.Value<long?>("writtenAt"),
                };
            }
            catch (Exception)
            {
                review.ai = new Dictionary<string, object?> { ["present"] = false };
            }
        }
        return review;
    }

    /// <summary>终局帧路径（与帧同目录，扁平）</summary>
    static string FinalScorePath(long charaId)
        => Path.Combine(PluginDataDirectory, $"game{charaId}_finalScore.json");

    /// <summary>AI 侧局终标记路径（与帧同目录，扁平）</summary>
    static string AiDecisionPath(long charaId)
        => Path.Combine(PluginDataDirectory, $"game{charaId}_ai-decision.json");

    /// <summary>本局回合帧（按 turn / 序号排序）</summary>
    static List<(int turn, int seq, string path, long mtime)> TurnFiles(long charaId)
    {
        var frames = new List<(int turn, int seq, string path, long mtime)>();
        if (!Directory.Exists(PluginDataDirectory))
            return frames;
        foreach (var path in Directory.EnumerateFiles(PluginDataDirectory, "*.json"))
        {
            var match = TurnFilePattern.Match(Path.GetFileName(path));
            if (!match.Success || long.Parse(match.Groups[1].Value) != charaId)
                continue;
            var turn = int.Parse(match.Groups[2].Value);
            var seq = match.Groups[3].Success ? int.Parse(match.Groups[3].Value) : 0;
            frames.Add((turn, seq, path, new DateTimeOffset(File.GetLastWriteTimeUtc(path)).ToUnixTimeMilliseconds()));
        }
        frames.Sort((a, b) => a.turn != b.turn ? a.turn.CompareTo(b.turn) : a.seq.CompareTo(b.seq));
        return frames;
    }

    /// <summary>读帧内 baseGame.isFullGame；解析失败按整局处理（不误标中途载入）</summary>
    static bool ReadIsFullGame(string path)
    {
        try
        {
            var root = JObject.Parse(File.ReadAllText(path));
            return root["baseGame"]?["isFullGame"]?.Value<bool>() ?? true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    static string PluginVersion()
    {
        var assembly = typeof(GameStatusOutput).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? assembly.GetName().Version?.ToString()
                      ?? "";
        // 只留版本号：InformationalVersion 形如 2026.11.15+提交号，加号后的部分不进 review。
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }

    /// <summary>
    /// 打包本局（回合帧 + 终局帧 + ai-decision + pack.json）为同目录的 game{id}.zip。
    /// 三种局边界都走这里：正常结束、切局、启动遗留。已完整归档的局不重打；
    /// 旧包不完整而同局这次正常打完时，把旧包条目一并并入、重建为完整包（合并前校验育成 ID）。
    /// 成功与否由调用方决定是否清理散帧。
    /// </summary>
    /// <param name="complete">本局是否正常打完</param>
    /// <param name="reason">打包来源，见 ReasonNormalEnd 等常量</param>
    /// <param name="loads">读档时间线；切局时必须传清空前的快照</param>
    /// <param name="review">已有的局级摘要（终局帧里那份）；为 null 时按磁盘帧现算</param>
    public static bool PackGame(
        long charaId,
        bool complete,
        string reason,
        IEnumerable<(int turn, long at)>? loads = null,
        ReviewMeta? review = null)
    {
        lock (WriteGate)
        {
            var target = GamePackPath(charaId);
            var existing = ExistingPackPath(charaId);

            var diskEntries = TurnFiles(charaId).Select(frame => frame.path).ToList();
            var finalPath = FinalScorePath(charaId);
            var hasFinal = File.Exists(finalPath);
            if (hasFinal)
                diskEntries.Add(finalPath);
            var aiPath = AiDecisionPath(charaId);
            if (File.Exists(aiPath))
                diskEntries.Add(aiPath);

            if (existing is null && diskEntries.Count == 0)
                return false;

            var merge = false;
            if (existing is not null)
            {
                var archived = ReadPackMeta(existing);
                // 没有 pack.json 的是历史包（当年只在正常结束时打），按完整处理，不重打。
                var archivedComplete = archived?.Value<bool?>("complete") ?? true;
                if (archivedComplete)
                    return false;
                // 旧包本来就不完整、这次也不是正常结束：没有新信息，不重写。
                if (!complete)
                    return false;
                merge = (archived?.Value<long?>("charaId") ?? charaId) == charaId;
            }

            var partial = target + ".partial";
            try
            {
                var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var archive = ZipFile.Open(partial, ZipArchiveMode.Create))
                {
                    if (merge)
                        CopyPackEntries(existing!, archive, written);

                    foreach (var path in diskEntries)
                    {
                        var name = Path.GetFileName(path);
                        if (!written.Add(name))
                            continue;
                        archive.CreateEntryFromFile(path, name, CompressionLevel.Optimal);
                    }

                    WritePackMeta(archive, charaId, written, complete, reason, hasFinal, merge, loads, review);
                }
                File.Move(partial, target, true);
                return true;
            }
            catch (Exception exception)
            {
                TryLogPackFailure(charaId, exception);
                TryDelete(partial);
                return false;
            }
        }
    }

    /// <summary>把旧包条目原样搬进新包（同名条目留给磁盘帧覆盖），pack.json 不搬（稍后按本次结果重写）</summary>
    static void CopyPackEntries(string sourcePath, ZipArchive target, HashSet<string> written)
    {
        using var source = ZipFile.OpenRead(sourcePath);
        foreach (var entry in source.Entries)
        {
            if (entry.FullName.EndsWith("_pack.json", StringComparison.OrdinalIgnoreCase))
                continue;
            if (!written.Add(entry.FullName))
                continue;

            var copy = target.CreateEntry(entry.FullName, CompressionLevel.Optimal);
            using var reader = entry.Open();
            using var writer = copy.Open();
            reader.CopyTo(writer);
        }
    }

    /// <summary>
    /// 写包内 game{id}_pack.json：本次打包的完整度标记。
    /// 回合相关字段按「包内实际回合帧名」重算，合并重建时也以最终包内容为准。
    /// </summary>
    static void WritePackMeta(
        ZipArchive archive,
        long charaId,
        IReadOnlyCollection<string> entryNames,
        bool complete,
        string reason,
        bool hasFinalFrame,
        bool merged,
        IEnumerable<(int turn, long at)>? loads,
        ReviewMeta? review)
    {
        var frames = entryNames
            .Select(name => TurnFilePattern.Match(name))
            .Where(match => match.Success)
            .Select(match => int.Parse(match.Groups[2].Value))
            .ToArray();
        var turns = frames.Distinct().OrderBy(turn => turn).ToArray();

        var meta = review ?? BuildReview(charaId, turns.Length > 0 ? turns[^1] : 0, loads ?? [], complete, reason);
        meta.charaId = charaId;
        meta.complete = complete;
        meta.reason = reason;
        meta.hasFinalFrame = hasFinalFrame;
        meta.merged = merged;
        meta.entryCount = entryNames.Count;
        meta.packedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        if (turns.Length > 0)
        {
            meta.startTurn = turns[0];
            meta.endTurn = turns[^1];
            meta.frameCount = frames.Length;
            meta.missingTurns = Enumerable.Range(turns[0], turns[^1] - turns[0] + 1)
                .Except(turns).Take(200).ToArray();
        }

        var entry = archive.CreateEntry($"game{charaId}_pack.json");
        using var writer = new StreamWriter(entry.Open());
        writer.Write(JsonConvert.SerializeObject(meta, Formatting.Indented, Settings));
    }

    /// <summary>读旧包里的 pack.json；没有该条目或解析失败返回 null（按「历史完整包」处理）</summary>
    static JObject? ReadPackMeta(string packPath)
    {
        try
        {
            using var archive = ZipFile.OpenRead(packPath);
            foreach (var entry in archive.Entries)
            {
                if (!entry.FullName.EndsWith("_pack.json", StringComparison.OrdinalIgnoreCase))
                    continue;
                using var reader = new StreamReader(entry.Open());
                return JObject.Parse(reader.ReadToEnd());
            }
        }
        catch (Exception)
        {
            // 旧包不可读：按历史包处理，不在此时冒险重写
        }
        return null;
    }

    /// <summary>
    /// 归档成功后删除本局回合帧与 ai-decision，保留 thisTurn.json 与终局帧。
    /// 不完整的局同样清理：那一局已经不会再写帧了。
    /// </summary>
    public static int CleanupFrames(long charaId)
    {
        lock (WriteGate)
        {
            var removed = 0;
            foreach (var frame in TurnFiles(charaId))
            {
                if (TryDelete(frame.path))
                    removed++;
            }
            TryDelete(AiDecisionPath(charaId));
            return removed;
        }
    }

    static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    static void TryLogPackFailure(long charaId, Exception exception)
    {
        try
        {
            File.AppendAllText(
                Path.Combine(PluginDataDirectory, "pack_failures.log"),
                $"{DateTimeOffset.UtcNow:O}\t{charaId}\t{exception.GetType().Name}\t{exception.Message}\n");
        }
        catch (Exception)
        {
            // 日志失败不影响主流程
        }
    }

    static void WriteAtomically(string path, string contents)
    {
        var temporaryPath = path + ".tmp";
        File.WriteAllText(temporaryPath, contents);
        File.Move(temporaryPath, path, true);
    }
}
