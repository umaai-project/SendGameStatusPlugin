using System.IO.Compression;
using System.Reflection;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SendGameStatusPlugin;

internal static class GameStatusOutput
{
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
        lock (WriteGate)
        {
            Write(PluginDataDirectory, payload, turn);
        }
    }

    public static void WriteScenarioData(object payload, int turn)
        => WritePluginData(payload, turn);

    /// <summary>
    /// 终局帧专用输出：<c>game{charaId}_finalScore.json</c>，按育成 ID 区分不同局。
    /// 不写 <c>thisTurn.json</c>、不参与回合序号计数——终局帧不进决策链路。
    /// 帧内同时携带整局玩家动作（<c>actions</c>），与终局数据一次原子落盘。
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
    /// 从 payload 的 <c>baseGame.single_mode_chara_id</c> 取育成 ID。
    /// 要求 payload 实现 IHasBaseGame；不实现时返回 0。
    /// </summary>
    static long GetSingleModeCharaId(object payload)
        => payload is IHasBaseGame { baseGame: { } baseGame }
            ? baseGame.single_mode_chara_id
            : 0;

    /// <summary>局级摘要：写在终局帧的 `review` 段（不单独成文件）</summary>
    public sealed class ReviewMeta
    {
        public int schema = 1;
        public int startTurn;
        public int endTurn;
        public bool midEntry;
        public int frameCount;
        public int[] missingTurns = [];
        public long firstCapturedAt;
        public long lastCapturedAt;
        public List<Dictionary<string, object>> loads = [];
        public string pluginVersion = "";
        public object? ai;
    }

    static readonly Regex TurnFilePattern =
        new(@"^game(\d+)_turn(\d+)(?:_(\d+))?\.json$", RegexOptions.Compiled);

    /// <summary>局包路径（与帧同目录的 `game{id}.zip`，目录保持扁平）</summary>
    public static string GamePackPath(long charaId)
        => Path.Combine(PluginDataDirectory, $"game{charaId}.zip");

    /// <summary>旧版归档位置（`records/game{id}.zip`）：只读兼容，新包不再写这里</summary>
    static string LegacyGamePackPath(long charaId)
        => Path.Combine(PluginDataDirectory, "records", $"game{charaId}.zip");

    /// <summary>本局是否已归档（扁平位置或旧 records 位置存在即算，重复终局不再重打）</summary>
    public static bool GamePackExists(long charaId)
        => File.Exists(GamePackPath(charaId)) || File.Exists(LegacyGamePackPath(charaId));

    /// <summary>
    /// 枚举本局回合帧并按目录派生局级摘要；没有回合帧时返回 `null`（不写空摘要）。
    /// `loads` 为读档时间线；`finalTurn` 仅用于空目录兜底。
    /// </summary>
    public static ReviewMeta? BuildReview(
        long charaId, int finalTurn, IEnumerable<(int turn, long at)> loads)
    {
        var frames = TurnFiles(charaId);
        var review = new ReviewMeta { loads = [] };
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
        review.pluginVersion = PluginVersion();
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

    /// <summary>读帧内 `baseGame.isFullGame`；解析失败按整局处理（不误标中途载入）</summary>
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
        // 只留版本号：InformationalVersion 形如 `2026.11.14+<git sha>`，加号后的提交号不进 review。
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }

    /// <summary>
    /// 打包本局（帧 + 终局帧）为同目录的 `game{id}.zip`。
    /// 已存在则跳过（同一局只归档一次）；成功后由调用方清理散帧。
    /// </summary>
    public static bool PackGame(long charaId)
    {
        lock (WriteGate)
        {
            var target = GamePackPath(charaId);
            if (GamePackExists(charaId))
                return false;

            var finalPath = Path.Combine(PluginDataDirectory, $"game{charaId}_finalScore.json");
            var entries = TurnFiles(charaId).Select(frame => frame.path).ToList();
            if (File.Exists(finalPath))
                entries.Add(finalPath);
            var aiPath = AiDecisionPath(charaId);
            if (File.Exists(aiPath))
                entries.Add(aiPath);
            if (entries.Count == 0)
                return false;

            var partial = target + ".partial";
            try
            {
                using (var archive = ZipFile.Open(partial, ZipArchiveMode.Create))
                {
                    foreach (var path in entries)
                        archive.CreateEntryFromFile(path, Path.GetFileName(path), CompressionLevel.Optimal);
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

    /// <summary>归档成功后删除本局回合帧（保留 `thisTurn.json` 与终局帧）</summary>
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
        var temporaryPath = $"{path}.tmp";
        File.WriteAllText(temporaryPath, contents);
        File.Move(temporaryPath, path, true);
    }
}
