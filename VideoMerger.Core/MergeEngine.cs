using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace VideoMerger;

/// <summary>
/// フォルダごとの動画結合エンジン。ストリームコピー優先、サイズガード
/// （ソース合計×1.3+50MB）、長さ検証後に元ファイルを source/ へ移動、という
/// 安全側の仕様を土台に、出力名・出力先・コーデック・チャプター等を選べる。
/// ffmpeg ログは試行ごと（.merged_tmp.mp4.{copy,nvenc,x264,x265,svtav1}.log）に
/// 残し、再試行で前の失敗理由が上書きされないようにしている。
/// </summary>
public sealed partial class MergeEngine
{
    public const double MaxOutputRatio = 1.3;
    private const long ReserveBytes = 2L * 1024 * 1024 * 1024;
    public const string ManifestFileName = ".videomerger.json";

    private static readonly string[] Extensions =
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".wmv",
        ".flv", ".mpg", ".mpeg", ".ts", ".m2ts", ".3gp",
    };

    public static bool IsVideoFile(string path) =>
        Extensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    public static bool FfmpegAvailable() =>
        FindOnPath("ffmpeg") is not null && FindOnPath("ffprobe") is not null;

    private static string? FindOnPath(string name)
    {
        string? pathVar = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathVar)) return null;
        foreach (string dir in pathVar.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (string candidate in new[] { name + ".exe", name })
            {
                string full = Path.Combine(dir.Trim(), candidate);
                if (File.Exists(full)) return full;
            }
        }
        return null;
    }

    // ---------- スキャン ----------

    public Task<List<FolderPlan>> ScanAsync(
        string target, Action<string> log, CancellationToken ct) =>
        ScanAsync(new[] { target }, new MergeOptions(), log, ct);

    public async Task<List<FolderPlan>> ScanAsync(
        IReadOnlyList<string> roots,
        MergeOptions options,
        Action<string> log,
        CancellationToken ct)
    {
        options.Normalize();
        var units = DiscoverUnits(roots, options);
        var plans = new List<FolderPlan>();
        var manifests = new Dictionary<string, List<ManifestEntry>>(
            StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < units.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            (string root, string folder) = units[i];
            if (!manifests.TryGetValue(root, out List<ManifestEntry>? manifest))
            {
                manifest = LoadManifest(root);
                manifests[root] = manifest;
            }
            plans.Add(await BuildPlanAsync(
                root, folder, i + 1, options, manifest, log, ct));
        }

        MarkDuplicateOutputs(plans);
        return plans;
    }

    /// <summary>予定出力先が重なるフォルダを2つ目以降ブロックする。</summary>
    public static void MarkDuplicateOutputs(IReadOnlyList<FolderPlan> plans)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (FolderPlan plan in plans)
        {
            if (!plan.CanProcess) continue;
            if (!seen.Add(plan.OutputPath))
                plan.BlockAsDuplicateOutput();
        }
    }

    private static List<(string Root, string Folder)> DiscoverUnits(
        IReadOnlyList<string> roots, MergeOptions options)
    {
        int depth = options.Recursive ? options.ScanDepth : 1;
        var units = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            var folders = new List<string>();
            CollectFolders(root, depth, folders);

            List<string> selected;
            if (!options.Recursive)
            {
                selected = folders;
            }
            else
            {
                var candidates = folders
                    .Where(f => CandidateVideos(f).Count >= 2)
                    .ToList();
                selected = candidates
                    .Where(f => !candidates.Any(other =>
                        !other.Equals(f, StringComparison.OrdinalIgnoreCase)
                        && IsAncestorOf(f, other)))
                    .ToList();
            }

            foreach (string folder in selected
                .OrderBy(f => Path.GetRelativePath(root, f), NaturalSortComparer.Instance))
            {
                if (seen.Add(folder))
                    units.Add((root, folder));
            }
        }
        return units;
    }

    private static void CollectFolders(string dir, int depth, List<string> result)
    {
        if (depth <= 0) return;
        string[] subdirs;
        try { subdirs = Directory.GetDirectories(dir); }
        catch { return; }
        foreach (string sub in subdirs)
        {
            string name = Path.GetFileName(sub);
            if (name.Equals("source", StringComparison.OrdinalIgnoreCase)
                || name.Equals("short", StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(sub);
            CollectFolders(sub, depth - 1, result);
        }
    }

    private static bool IsAncestorOf(string ancestor, string path)
    {
        string a = Path.GetFullPath(ancestor).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(a, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>旧来出力名と一時ファイルを除いた入力候補（自然順）。</summary>
    private static List<string> CandidateVideos(string folder)
    {
        string legacyName = Path.GetFileName(folder) + ".mp4";
        try
        {
            return Directory.GetFiles(folder)
                .Where(f => IsVideoFile(f)
                    && !Path.GetFileName(f).Equals(legacyName, StringComparison.OrdinalIgnoreCase)
                    && !Path.GetFileName(f).Equals(".merged_tmp.mp4", StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f), NaturalSortComparer.Instance)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }

    private async Task<FolderPlan> BuildPlanAsync(
        string root, string folder, int batchIndex, MergeOptions options,
        List<ManifestEntry> manifest, Action<string> log, CancellationToken ct)
    {
        string folderName = Path.GetFileName(folder);
        string relative = Path.GetRelativePath(root, folder);
        var candidates = CandidateVideos(folder);
        string firstName = candidates.Count > 0
            ? Path.GetFileNameWithoutExtension(candidates[0]) : "";

        string plannedName = OutputNaming.ComputeFileName(
            options.Naming, folderName, firstName, candidates.Count, batchIndex);
        bool sameFolderDest = options.OutputMode == OutputDestinationMode.SameFolder;
        string legacyName = folderName + ".mp4";
        bool plannedInCandidates = candidates.Any(f =>
            Path.GetFileName(f).Equals(plannedName, StringComparison.OrdinalIgnoreCase));
        bool plannedExcludedNonLegacy = sameFolderDest && plannedInCandidates
            && !plannedName.Equals(legacyName, StringComparison.OrdinalIgnoreCase);

        var videos = sameFolderDest
            ? candidates.Where(f => !Path.GetFileName(f)
                .Equals(plannedName, StringComparison.OrdinalIgnoreCase)).ToList()
            : candidates;
        long sourceBytes = videos.Sum(f => new FileInfo(f).Length);

        ManifestEntry? entry = manifest.FirstOrDefault(e =>
            e.Folder.Equals(relative, StringComparison.OrdinalIgnoreCase));
        bool processed = false;
        if (entry is not null)
        {
            if (File.Exists(entry.OutputPath))
            {
                processed = true;
            }
            else
            {
                log($"[{relative}] マニフェストに記録がありますが出力ファイルが" +
                    "見つからないため、再処理可能として扱います。");
            }
        }

        string destDir = options.OutputMode switch
        {
            OutputDestinationMode.Flat => options.OutputDir,
            OutputDestinationMode.Structure => Path.Combine(
                options.OutputDir, OutputNaming.SanitizeBaseName(folderName, "output")),
            _ => folder,
        };
        bool tempPresent = File.Exists(Path.Combine(folder, ".merged_tmp.mp4"))
            || (options.OutputMode == OutputDestinationMode.Structure
                && destDir.Length > 0
                && File.Exists(Path.Combine(destDir, ".merged_tmp.mp4")));

        var infos = new List<ProbeInfo>();
        bool probeFailed = false;
        if (videos.Count >= 2)
        {
            foreach (string video in videos)
            {
                ProbeInfo? info = await ProbeAsync(video, ct);
                if (info is null || info.Duration <= 0)
                {
                    probeFailed = true;
                    break;
                }
                infos.Add(info);
            }
        }
        if (probeFailed)
        {
            log($"[{relative}] ffprobeで読めないファイルがあるためスキップします。" +
                "元ファイルはそのままです。");
        }

        bool baseCanProcess = !processed && videos.Count >= 2 && !probeFailed;
        string baseStatus = processed
            ? "処理済み（マニフェストに記録あり）"
            : videos.Count == 0
                ? "スキップ（動画なし）"
                : videos.Count == 1
                    ? "スキップ（動画が1本のみ）"
                    : "スキップ（ffprobeで読めないファイルがあります）";

        var (compatible, reason) = infos.Count >= 2 && !probeFailed
            ? TestCompatible(infos) : (false, "");

        var plan = new FolderPlan
        {
            FolderPath = folder,
            FolderName = folderName,
            RootPath = root,
            RelativePath = relative,
            VideoPaths = videos,
            Infos = infos,
            SourceBytes = sourceBytes,
            TotalDuration = infos.Sum(i => i.Duration),
            Compatible = compatible,
            CompatReason = reason,
            BatchIndex = batchIndex,
            FirstVideoName = firstName,
            NamingCount = candidates.Count,
            BaseCanProcess = baseCanProcess,
            BaseStatus = baseStatus,
            PlannedExcludedNonLegacy = plannedExcludedNonLegacy,
            ScanOutputFileName = plannedName,
            TempPresent = tempPresent,
            IsProcessedManifest = processed,
            Include = baseCanProcess,
            Status = baseCanProcess ? "待機中" : baseStatus,
        };
        plan.ApplyOutputSettings(options);
        return plan;
    }

    /// <summary>
    /// ドラッグ＆ドロップされた動画ファイル群から、その場限りの1単位を作る。
    /// 全ファイルが同じフォルダにある前提（呼び出し側で確認）。
    /// </summary>
    public async Task<FolderPlan> CreateAdhocPlanAsync(
        IReadOnlyList<string> files, MergeOptions options,
        Action<string> log, CancellationToken ct)
    {
        options.Normalize();
        var videos = files
            .Where(IsVideoFile)
            .OrderBy(f => Path.GetFileName(f), NaturalSortComparer.Instance)
            .ToList();
        string folder = Path.GetDirectoryName(videos[0]) ?? "";
        string folderName = Path.GetFileName(folder);
        string root = Path.GetDirectoryName(folder) ?? folder;
        string firstName = Path.GetFileNameWithoutExtension(videos[0]);
        string plannedName = OutputNaming.ComputeFileName(
            options.Naming, folderName, firstName, videos.Count, 1);
        bool plannedInFiles = videos.Any(f =>
            Path.GetFileName(f).Equals(plannedName, StringComparison.OrdinalIgnoreCase));

        var infos = new List<ProbeInfo>();
        bool probeFailed = false;
        foreach (string video in videos)
        {
            ProbeInfo? info = await ProbeAsync(video, ct);
            if (info is null || info.Duration <= 0)
            {
                probeFailed = true;
                break;
            }
            infos.Add(info);
        }
        if (probeFailed)
            log($"[{folderName}] ffprobeで読めないファイルがあります。");

        bool baseCanProcess = videos.Count >= 2 && !probeFailed;
        var (compatible, reason) = infos.Count >= 2 && !probeFailed
            ? TestCompatible(infos) : (false, "");

        var plan = new FolderPlan
        {
            FolderPath = folder,
            FolderName = folderName,
            RootPath = root,
            RelativePath = folderName,
            VideoPaths = videos,
            Infos = infos,
            SourceBytes = videos.Sum(f => new FileInfo(f).Length),
            TotalDuration = infos.Sum(i => i.Duration),
            Compatible = compatible,
            CompatReason = reason,
            BatchIndex = 1,
            FirstVideoName = firstName,
            NamingCount = videos.Count,
            BaseCanProcess = baseCanProcess,
            BaseStatus = videos.Count < 2
                ? "スキップ（動画が1本のみ）"
                : "スキップ（ffprobeで読めないファイルがあります）",
            PlannedExcludedNonLegacy = plannedInFiles
                && options.OutputMode == OutputDestinationMode.SameFolder,
            ScanOutputFileName = plannedName,
            TempPresent = File.Exists(Path.Combine(folder, ".merged_tmp.mp4")),
            Include = baseCanProcess,
            Status = baseCanProcess ? "待機中" : "スキップ",
        };
        plan.ApplyOutputSettings(options);
        return plan;
    }

    private static (bool Compatible, string Reason) TestCompatible(List<ProbeInfo> infos)
    {
        var reasons = new List<string>();
        void Add(string reason)
        {
            if (!reasons.Contains(reason)) reasons.Add(reason);
        }

        ProbeInfo first = infos[0];
        string[] copyVideoCodecs = { "h264", "hevc", "av1", "mpeg4" };
        string[] copyAudioCodecs = { "aac", "mp3", "opus" };

        if (!copyVideoCodecs.Contains(first.VideoCodec))
            Add($"映像コーデック {first.VideoCodec}");

        foreach (ProbeInfo info in infos)
        {
            if (info.VideoCodec != first.VideoCodec) Add("映像コーデックが混在");
            if (info.Width != first.Width || info.Height != first.Height) Add("解像度が混在");
            if (info.PixFmt != first.PixFmt) Add("ピクセル形式が混在");
            if (Math.Abs(info.Fps - first.Fps) > 0.11) Add("フレームレートが混在");
            if (info.Rotation != 0) Add("回転メタデータあり");
            if (info.HasAudio != first.HasAudio) Add("音声なしのファイルが混在");
            if (info.HasAudio && first.HasAudio)
            {
                if (info.AudioCodec != first.AudioCodec) Add("音声コーデックが混在");
                if (info.SampleRate != first.SampleRate) Add("サンプルレートが混在");
                if (info.Channels != first.Channels) Add("チャンネル数が混在");
                if (!copyAudioCodecs.Contains(info.AudioCodec))
                    Add($"音声コーデック {info.AudioCodec}");
            }
        }

        return (reasons.Count == 0, string.Join("、", reasons));
    }

    /// <summary>
    /// ストリームコピーでよいか。互換性に加え、選択コーデック・音声・
    /// 解像度／fps 上限・loudnorm と食い違う場合は再エンコードに回す。
    /// </summary>
    public static bool CopyAllowed(FolderPlan plan, MergeOptions options, out string reason)
    {
        var reasons = new List<string>();
        if (!plan.Compatible)
            reasons.Add(plan.CompatReason);
        if (plan.Infos.Count > 0)
        {
            ProbeInfo first = plan.Infos[0];
            if (first.VideoCodec != options.ProbeCodecName)
                reasons.Add($"選択コーデック（{options.ProbeCodecName}）と異なる");
            if (first.HasAudio && first.AudioCodec != options.AudioProbeCodecName)
                reasons.Add($"選択音声（{options.AudioProbeCodecName}）と異なる");
            int height = Math.Abs(first.Rotation) % 180 == 90 ? first.Width : first.Height;
            if (options.MaxHeight > 0 && height > options.MaxHeight)
                reasons.Add($"解像度上限 {options.MaxHeight}p 超過");
            if (first.Fps > options.EffectiveFpsCap + 0.11)
                reasons.Add($"fps上限 {options.EffectiveFpsCap:N0} 超過");
        }
        // loudnorm は再エンコード時のみ。コピー時はスキップしてログに残す。
        reason = string.Join("、", reasons.Where(r => r.Length > 0));
        return reasons.Count == 0;
    }

    // ---------- 見積もり ----------

    /// <summary>出力サイズの粗い見積もり範囲（バイト）。</summary>
    public static (double Low, double High) EstimateOutputBytes(
        FolderPlan plan, MergeOptions options)
    {
        if (!plan.CanProcess || plan.TotalDuration <= 0)
            return (0, 0);
        if (CopyAllowed(plan, options, out _))
            return (plan.SourceBytes * 0.98, plan.SourceBytes * 1.01);
        double aggregateBps = plan.SourceBytes * 8.0 / plan.TotalDuration;
        double videoCapBps = Math.Max(300_000, aggregateBps * 0.92 - 160_000);
        double capped = (videoCapBps + options.AudioBitrateKbps * 1000.0)
            * plan.TotalDuration / 8.0;
        double estimate = options.BitrateCap
            ? Math.Min(capped, plan.SourceBytes)
            : plan.SourceBytes * 0.85;
        return (estimate * 0.55, estimate);
    }

    /// <summary>処理時間の粗い見積もり（秒）。実測ではなく目安。</summary>
    public static double EstimateSeconds(FolderPlan plan, MergeOptions options)
    {
        if (!plan.CanProcess || plan.TotalDuration <= 0)
            return 0;
        if (CopyAllowed(plan, options, out _))
            return plan.TotalDuration / 15.0 + 2;
        double speed = options.EffectiveVideoEncoder(options.Encoder) switch
        {
            "h264_nvenc" or "hevc_nvenc" => 3.0,
            "libx264" => options.Preset switch
            {
                SpeedPreset.Fast => 2.0, SpeedPreset.Quality => 0.5, _ => 1.0,
            },
            "libx265" => options.Preset switch
            {
                SpeedPreset.Fast => 1.0, SpeedPreset.Quality => 0.25, _ => 0.5,
            },
            _ => options.Preset switch
            {
                SpeedPreset.Fast => 0.5, SpeedPreset.Quality => 0.12, _ => 0.25,
            },
        };
        return plan.TotalDuration / speed + 2;
    }

    // ---------- マニフェスト ----------

    public sealed class ManifestSource
    {
        public string Name { get; set; } = "";
        public long Size { get; set; }
    }

    public sealed class ManifestEntry
    {
        public string Folder { get; set; } = "";
        public string OutputPath { get; set; } = "";
        public string OutputName { get; set; } = "";
        public List<ManifestSource> Sources { get; set; } = new();
        public string CompletedAt { get; set; } = "";
        public string Encoder { get; set; } = "";
        public string Codec { get; set; } = "";
    }

    private sealed class ManifestFile
    {
        public List<ManifestEntry> Entries { get; set; } = new();
    }

    private static List<ManifestEntry> LoadManifest(string root)
    {
        try
        {
            string path = Path.Combine(root, ManifestFileName);
            if (!File.Exists(path)) return new List<ManifestEntry>();
            var file = JsonSerializer.Deserialize<ManifestFile>(File.ReadAllText(path));
            return file?.Entries ?? new List<ManifestEntry>();
        }
        catch
        {
            return new List<ManifestEntry>();
        }
    }

    private static void SaveManifestEntry(
        FolderPlan plan, MergeOptions options,
        List<ManifestSource> sources, Action<string> log)
    {
        try
        {
            string root = plan.RootPath.Length > 0 ? plan.RootPath : plan.FolderPath;
            var entries = LoadManifest(root);
            entries.RemoveAll(e =>
                e.Folder.Equals(plan.RelativePath, StringComparison.OrdinalIgnoreCase));
            entries.Add(new ManifestEntry
            {
                Folder = plan.RelativePath,
                OutputPath = plan.OutputPath,
                OutputName = plan.OutputFileName,
                Sources = sources,
                CompletedAt = DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture),
                Encoder = options.EffectiveVideoEncoder(options.Encoder),
                Codec = options.ProbeCodecName,
            });
            string path = Path.Combine(root, ManifestFileName);
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(
                new ManifestFile { Entries = entries },
                new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            log($"    マニフェストを書けませんでした（結合自体は完了）: {ex.Message}");
        }
    }

    // ---------- ffprobe ----------

    public static async Task<ProbeInfo?> ProbeAsync(string path, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("ffprobe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-v");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-show_streams");
        psi.ArgumentList.Add("-show_format");
        psi.ArgumentList.Add("-of");
        psi.ArgumentList.Add("json");
        psi.ArgumentList.Add(path);

        using var proc = new Process { StartInfo = psi };
        try { proc.Start(); }
        catch { return null; }

        Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        string json = await stdoutTask;
        _ = await stderrTask;
        if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            JsonElement? video = null;
            JsonElement? audio = null;
            if (root.TryGetProperty("streams", out JsonElement streams))
            {
                foreach (JsonElement stream in streams.EnumerateArray())
                {
                    string type = GetString(stream, "codec_type");
                    if (type == "video" && video is null) video = stream;
                    else if (type == "audio" && audio is null) audio = stream;
                }
            }
            if (video is null) return null;
            JsonElement v = video.Value;

            double fps = ParseRate(GetString(v, "avg_frame_rate"));
            if (fps <= 0) fps = ParseRate(GetString(v, "r_frame_rate"));

            int rotation = 0;
            if (v.TryGetProperty("side_data_list", out JsonElement sideData))
            {
                foreach (JsonElement sd in sideData.EnumerateArray())
                {
                    if (sd.TryGetProperty("rotation", out JsonElement rot)
                        && rot.TryGetInt32(out int r))
                    {
                        rotation = r;
                    }
                }
            }

            double duration = 0;
            if (root.TryGetProperty("format", out JsonElement format)
                && format.TryGetProperty("duration", out JsonElement durEl))
            {
                double.TryParse(durEl.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out duration);
            }

            return new ProbeInfo
            {
                Duration = duration,
                Width = GetInt(v, "width"),
                Height = GetInt(v, "height"),
                VideoCodec = GetString(v, "codec_name"),
                PixFmt = GetString(v, "pix_fmt"),
                Fps = fps,
                Rotation = rotation,
                HasAudio = audio is not null,
                AudioCodec = audio is { } a ? GetString(a, "codec_name") : "",
                SampleRate = audio is { } a2 ? GetString(a2, "sample_rate") : "",
                Channels = audio is { } a3 ? GetInt(a3, "channels") : 0,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetString(JsonElement el, string name) =>
        el.TryGetProperty(name, out JsonElement value)
            ? value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : value.ToString()
            : "";

    private static int GetInt(JsonElement el, string name) =>
        el.TryGetProperty(name, out JsonElement value) && value.TryGetInt32(out int n) ? n : 0;

    private static double ParseRate(string rate)
    {
        string[] parts = rate.Split('/');
        if (parts.Length == 2
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
            && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
            && den != 0)
        {
            return num / den;
        }
        return 0;
    }

    // ---------- 実行 ----------

    public sealed record RunSummary(int Done, int Failed, bool GuardStopped, bool Cancelled);

    public Task<RunSummary> RunAsync(
        List<FolderPlan> plans, EncoderKind encoder, bool pilot,
        Action<string> log, Action<ProgressInfo> onProgress, CancellationToken ct) =>
        RunAsync(plans, new MergeOptions { Encoder = encoder }, pilot,
            log, onProgress, ct);

    public async Task<RunSummary> RunAsync(
        List<FolderPlan> plans,
        MergeOptions options,
        bool pilot,
        Action<string> log,
        Action<ProgressInfo> onProgress,
        CancellationToken ct,
        PauseGate? pauseGate = null)
    {
        options.Normalize();
        var targets = plans.Where(p => p.CanProcess && p.Include).ToList();
        if (pilot && targets.Count > 1)
            targets = targets.Take(1).ToList();

        int done = 0, failed = 0;
        var completedFolderSeconds = new List<double>();

        for (int index = 0; index < targets.Count; index++)
        {
            FolderPlan plan = targets[index];
            double overallBase = 100.0 * index / targets.Count;
            double overallSpan = 100.0 / targets.Count;
            var folderWatch = Stopwatch.StartNew();

            try
            {
                FolderOutcome outcome = await ProcessFolderAsync(
                    plan, options, log,
                    (percent, elapsed, eta, speed, outputBytes) =>
                    {
                        double overall = Math.Min(99.0,
                            overallBase + overallSpan * percent / 100.0);
                        TimeSpan? overallEta = null;
                        if (eta is { } folderEta)
                        {
                            int remainingFolders = targets.Count - index - 1;
                            double avgFolderSeconds = completedFolderSeconds.Count > 0
                                ? completedFolderSeconds.Average()
                                : elapsed.TotalSeconds + folderEta.TotalSeconds;
                            overallEta = folderEta + TimeSpan.FromSeconds(
                                remainingFolders * avgFolderSeconds);
                        }
                        onProgress(new ProgressInfo(
                            overall, percent, plan.DisplayName,
                            index + 1, targets.Count,
                            elapsed, eta, overallEta, speed,
                            outputBytes, plan.GuardBytes));
                    },
                    ct);
                completedFolderSeconds.Add(folderWatch.Elapsed.TotalSeconds);

                if (outcome == FolderOutcome.Done)
                {
                    // 検証・配置まで終わったので現在フォルダは100%・残り0で確定する
                    double overallDone = Math.Min(100.0, overallBase + overallSpan);
                    int remaining = targets.Count - index - 1;
                    TimeSpan? overallEtaDone = remaining == 0
                        ? TimeSpan.Zero
                        : completedFolderSeconds.Count > 0
                            ? TimeSpan.FromSeconds(
                                remaining * completedFolderSeconds.Average())
                            : null;
                    onProgress(new ProgressInfo(
                        overallDone, 100.0, plan.DisplayName,
                        index + 1, targets.Count,
                        folderWatch.Elapsed, TimeSpan.Zero, overallEtaDone,
                        0, 0, plan.GuardBytes));
                }

                switch (outcome)
                {
                    case FolderOutcome.Done:
                        done++;
                        break;
                    case FolderOutcome.GuardStopped:
                        failed++;
                        return new RunSummary(done, failed, GuardStopped: true, Cancelled: false);
                    case FolderOutcome.Skipped:
                        break;
                    default:
                        failed++;
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                plan.Status = "停止しました（元ファイルはそのままです）";
                log($"[{plan.DisplayName}] 停止しました。部分ファイルは削除済みで、元ファイルはそのままです。");
                return new RunSummary(done, failed, GuardStopped: false, Cancelled: true);
            }

            if (pauseGate is not null && index < targets.Count - 1)
            {
                try
                {
                    await pauseGate.WaitIfPausedAsync(log, ct);
                }
                catch (OperationCanceledException)
                {
                    return new RunSummary(done, failed, GuardStopped: false, Cancelled: true);
                }
            }
        }

        if (targets.Count > 0 && done > 0)
        {
            FolderPlan last = targets[^1];
            onProgress(new ProgressInfo(
                100.0, 100.0, last.DisplayName,
                targets.Count, targets.Count,
                TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
                0, 0, last.GuardBytes));
        }
        return new RunSummary(done, failed, GuardStopped: false, Cancelled: false);
    }

    private enum FolderOutcome
    {
        Done,
        Failed,
        GuardStopped,
        Skipped,
    }

    private delegate void FolderProgress(
        double percent, TimeSpan elapsed, TimeSpan? eta, double speed, long outputBytes);

    private async Task<FolderOutcome> ProcessFolderAsync(
        FolderPlan plan, MergeOptions options, Action<string> log,
        FolderProgress onProgress, CancellationToken ct)
    {
        // 出力先を用意し、衝突を再確認する（スキャン後の変化に備える）
        try
        {
            Directory.CreateDirectory(plan.OutputDirectory);
        }
        catch (Exception ex)
        {
            plan.Status = "スキップ（出力先を作れません）";
            plan.IsFailed = true;
            log($"[{plan.DisplayName}] 出力先フォルダを作れないためスキップします: {ex.Message}");
            return FolderOutcome.Failed;
        }
        if (File.Exists(plan.OutputPath))
        {
            plan.Status = $"スキップ（出力ファイルが既にあります: {plan.OutputFileName}）";
            log($"[{plan.DisplayName}] 出力ファイル {plan.OutputFileName} が既にあるためスキップします。");
            return FolderOutcome.Skipped;
        }

        // 空き容量チェックは出力先ドライブで見る
        string? root = Path.GetPathRoot(Path.GetFullPath(plan.OutputDirectory));
        if (!string.IsNullOrEmpty(root))
        {
            try
            {
                var drive = new DriveInfo(root);
                if (drive.AvailableFreeSpace < plan.GuardBytes + ReserveBytes)
                {
                    plan.Status = "スキップ（空き容量不足）";
                    log($"[{plan.DisplayName}] 出力先の空き容量が不足しているためスキップします" +
                        $"（必要: ガード上限 {Format.MB(plan.GuardBytes)} + 予備 2 GB）。");
                    return FolderOutcome.Skipped;
                }
            }
            catch
            {
                // ドライブ情報が取れない場合はそのまま進める
            }
        }

        bool copyAllowed = CopyAllowed(plan, options, out string copyReason);
        string method = copyAllowed
            ? "ストリームコピー"
            : $"再エンコード（{copyReason}）";
        plan.Status = "処理中";
        plan.IsFailed = false;
        log($"[{plan.DisplayName}] {plan.FileCount} 本、{Format.MB(plan.SourceBytes)}、" +
            $"合計 {Format.Duration(plan.TotalDuration)} → {method}、" +
            $"出力 {plan.OutputFileName}、ガード上限 {Format.MB(plan.GuardBytes)}");
        if (options.Av1FallsBackToCpu)
        {
            log("    AV1 + NVENC はこの世代の GPU では使えないため、" +
                "libsvtav1（CPU）でエンコードします。");
        }

        CleanupTemp(plan);
        var folderWatch = Stopwatch.StartNew();
        FfmpegResult? result = null;
        bool verified = false;

        try
        {
            if (options.Chapters)
                await WriteChaptersFileAsync(plan, ct);

            if (copyAllowed)
            {
                if (options.Loudnorm)
                    log("    loudnorm はストリームコピーでは適用されません。");
                result = await TryCopyAsync(plan, options, options.Chapters, onProgress, ct);
                verified = result.Verified;
                if (!verified && !result.GuardTripped && options.Chapters)
                {
                    LogAttemptFailure(log, "ストリームコピー（チャプター付き）",
                        result, plan.TotalDuration);
                    log("    チャプターなしでやり直します。");
                    CleanupTemp(plan, keepChapters: true);
                    result = await TryCopyAsync(plan, options, false, onProgress, ct);
                    verified = result.Verified;
                }
                if (!result.GuardTripped && !verified)
                {
                    LogAttemptFailure(log, "ストリームコピー", result, plan.TotalDuration);
                    log("    再エンコードに切り替えます。");
                    CleanupTemp(plan, keepChapters: true);
                    result = null;
                }
            }

            if (!verified && (result is null || !result.GuardTripped))
            {
                result = await ReencodeAsync(plan, options, log, onProgress, ct);
                verified = result.Verified;
            }
        }
        catch (OperationCanceledException)
        {
            CleanupTemp(plan);
            throw;
        }

        if (result is { GuardTripped: true })
        {
            plan.Status = "サイズガードで停止（元ファイルはそのままです）";
            plan.IsFailed = true;
            log($"[{plan.DisplayName}] 出力がガード上限を超えたため停止しました。" +
                "元ファイルはそのままで、全体の処理も止めます。確認してください。");
            log($"    ログは残しています: {result.LogPath}");
            CleanupTemp(plan);
            return FolderOutcome.GuardStopped;
        }

        if (!verified)
        {
            plan.Status = "失敗（元ファイルはそのままです）";
            plan.IsFailed = true;
            if (result is not null)
            {
                LogAttemptFailure(
                    log, $"[{plan.DisplayName}] {result.AttemptLabel}", result,
                    plan.TotalDuration);
            }
            else
            {
                log($"[{plan.DisplayName}] 失敗しました。元ファイルはそのままです。");
            }
            log("    元ファイルはそのままです。");
            CleanupTemp(plan);
            return FolderOutcome.Failed;
        }

        // 配置直前にもう一度衝突を確認する
        if (File.Exists(plan.OutputPath))
        {
            plan.Status = $"スキップ（出力ファイルが既にあります: {plan.OutputFileName}）";
            log($"[{plan.DisplayName}] 出力ファイルが途中で現れたため配置しません。" +
                "元ファイルはそのままです。");
            CleanupTemp(plan);
            return FolderOutcome.Skipped;
        }

        long outputBytes = new FileInfo(plan.TempOutputPath).Length;
        var sources = plan.VideoPaths.Select(v => new ManifestSource
        {
            Name = Path.GetFileName(v),
            Size = new FileInfo(v).Length,
        }).ToList();
        File.Move(plan.TempOutputPath, plan.OutputPath);
        CleanupTemp(plan);

        string sourceDir = Path.Combine(plan.FolderPath, "source");
        Directory.CreateDirectory(sourceDir);
        foreach (string video in plan.VideoPaths)
        {
            string dest = Path.Combine(sourceDir, Path.GetFileName(video));
            int n = 1;
            while (File.Exists(dest))
            {
                dest = Path.Combine(sourceDir,
                    $"{Path.GetFileNameWithoutExtension(video)}_{n}{Path.GetExtension(video)}");
                n++;
            }
            File.Move(video, dest);
        }

        plan.Status = "完了";
        plan.Include = false;
        plan.IsCompleted = true;
        plan.IsFailed = false;
        SaveManifestEntry(plan, options, sources, log);
        log($"[{plan.DisplayName}] 完了（{folderWatch.Elapsed.TotalSeconds:N0} 秒）: " +
            $"{Format.MB(plan.SourceBytes)} → {Format.MB(outputBytes)}" +
            $"（x{(double)outputBytes / plan.SourceBytes:N2}）、" +
            $"出力 {plan.OutputPath}、元ファイルは source へ移動しました。");
        return FolderOutcome.Done;
    }

    private async Task<FfmpegResult> TryCopyAsync(
        FolderPlan plan, MergeOptions options, bool useChapters,
        FolderProgress onProgress, CancellationToken ct)
    {
        var lines = plan.VideoPaths.Select(
            p => "file '" + p.Replace("'", "'\\''") + "'");
        await File.WriteAllTextAsync(
            plan.ListPath, string.Join("\n", lines),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);

        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
            "-f", "concat", "-safe", "0", "-i", plan.ListPath,
        };
        if (useChapters)
        {
            args.Add("-i");
            args.Add(plan.ChaptersPath);
        }
        args.Add("-map");
        args.Add("0:v:0");
        if (plan.Infos[0].HasAudio)
        {
            args.Add("-map");
            args.Add("0:a:0");
        }
        if (useChapters)
        {
            args.Add("-map_chapters");
            args.Add("1");
        }
        args.Add("-metadata");
        args.Add("title=" + Path.GetFileNameWithoutExtension(plan.OutputFileName));
        args.Add("-c");
        args.Add("copy");
        args.Add(plan.TempOutputPath);

        FfmpegResult result = await RunFfmpegGuardedAsync(
            plan, args, "copy", onProgress, ct);
        if (result.Ok)
        {
            var (ok, actual) = await VerifyOutputAsync(plan, ct);
            result = result with { Verified = ok, ActualDuration = actual };
        }
        return result;
    }

    private async Task<FfmpegResult> ReencodeAsync(
        FolderPlan plan, MergeOptions options, Action<string> log,
        FolderProgress onProgress, CancellationToken ct)
    {
        ProbeInfo first = plan.Infos[0];
        int width = first.Width, height = first.Height;
        if (Math.Abs(first.Rotation) % 180 == 90)
            (width, height) = (height, width);
        if (options.MaxHeight > 0 && height > options.MaxHeight)
        {
            width = (int)Math.Round(width * (double)options.MaxHeight / height);
            height = options.MaxHeight;
        }
        width -= width % 2;
        height -= height % 2;
        if (width < 2) width = 2;
        if (height < 2) height = 2;

        double fps = first.Fps;
        if (fps <= 0) fps = 30.0;
        if (fps > options.EffectiveFpsCap) fps = options.EffectiveFpsCap;
        string fpsText = fps.ToString("0.###", CultureInfo.InvariantCulture);
        bool anyAudio = plan.Infos.Any(i => i.HasAudio);

        var filterParts = new List<string>();
        for (int i = 0; i < plan.VideoPaths.Count; i++)
        {
            filterParts.Add(
                $"[{i}:v]scale={width}:{height}:force_original_aspect_ratio=decrease," +
                $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={fpsText},format=yuv420p[v{i}]");
            if (anyAudio)
            {
                if (plan.Infos[i].HasAudio)
                {
                    filterParts.Add(
                        $"[{i}:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[a{i}]");
                }
                else
                {
                    string durText = plan.Infos[i].Duration.ToString(
                        "0.000", CultureInfo.InvariantCulture);
                    filterParts.Add(
                        $"anullsrc=channel_layout=stereo:sample_rate=48000,atrim=0:{durText}[a{i}]");
                }
            }
        }
        string audioOutLabel = "[aout]";
        if (anyAudio)
        {
            string labels = string.Concat(
                Enumerable.Range(0, plan.VideoPaths.Count).Select(i => $"[v{i}][a{i}]"));
            if (options.Loudnorm)
            {
                filterParts.Add($"{labels}concat=n={plan.VideoPaths.Count}:v=1:a=1[vout][aconcat]");
                filterParts.Add(
                    "[aconcat]loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000[aout]");
            }
            else
            {
                filterParts.Add($"{labels}concat=n={plan.VideoPaths.Count}:v=1:a=1[vout][aout]");
            }
        }
        else
        {
            string labels = string.Concat(
                Enumerable.Range(0, plan.VideoPaths.Count).Select(i => $"[v{i}]"));
            filterParts.Add($"{labels}concat=n={plan.VideoPaths.Count}:v=1:a=0[vout]");
        }
        string filter = string.Join(";", filterParts);
        _ = audioOutLabel;

        double aggregateBps = plan.SourceBytes * 8.0 / plan.TotalDuration;
        double videoCapBps = Math.Max(300_000, aggregateBps * 0.92 - 160_000);
        int maxrateK = options.MaxBitrateKbps > 0
            ? options.MaxBitrateKbps
            : (int)(videoCapBps / 1000);
        if (options.BitrateCap || options.MaxBitrateKbps > 0)
        {
            log($"    再エンコード上限: 映像 {maxrateK} kbps" +
                $"（ソース合計 {aggregateBps / 1000:N0} kbps）");
        }
        else
        {
            log("    ビットレート上限なし（品質指定のみ、サイズガードは有効）。");
        }

        // 試行順: NVENC（AV1 のときは最初から CPU）→ CPU フォールバック
        var attempts = new List<EncoderKind>();
        if (options.Encoder == EncoderKind.Nvenc && !options.Av1FallsBackToCpu)
            attempts.Add(EncoderKind.Nvenc);
        attempts.Add(EncoderKind.X264);

        FfmpegResult? result = null;
        foreach (EncoderKind attempt in attempts)
        {
            string encoderName = options.EffectiveVideoEncoder(attempt);
            log($"    エンコーダー: {encoderName}");
            result = await TryReencodeAttemptAsync(
                plan, options, attempt, encoderName, filter, anyAudio,
                maxrateK, options.Chapters, onProgress, ct);
            if (!result.Verified && !result.GuardTripped && options.Chapters)
            {
                LogAttemptFailure(log, $"{encoderName}（チャプター付き）",
                    result, plan.TotalDuration);
                log("    チャプターなしでやり直します。");
                CleanupTemp(plan, keepChapters: true);
                result = await TryReencodeAttemptAsync(
                    plan, options, attempt, encoderName, filter, anyAudio,
                    maxrateK, false, onProgress, ct);
            }
            if (result.Verified || result.GuardTripped)
                return result;
            if (attempt == EncoderKind.Nvenc)
            {
                LogAttemptFailure(log, "NVENC", result, plan.TotalDuration);
                log("    CPU エンコーダーでやり直します。");
                CleanupTemp(plan, keepChapters: true);
            }
        }

        return result!;
    }

    private async Task<FfmpegResult> TryReencodeAttemptAsync(
        FolderPlan plan, MergeOptions options, EncoderKind attempt,
        string encoderName, string filter, bool anyAudio, int maxrateK,
        bool useChapters, FolderProgress onProgress, CancellationToken ct)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
        };
        foreach (string video in plan.VideoPaths)
        {
            args.Add("-i");
            args.Add(video);
        }
        int chaptersIndex = plan.VideoPaths.Count;
        if (useChapters)
        {
            args.Add("-i");
            args.Add(plan.ChaptersPath);
        }
        args.Add("-filter_complex");
        args.Add(filter);
        args.Add("-map");
        args.Add("[vout]");
        if (anyAudio)
        {
            args.Add("-map");
            args.Add("[aout]");
        }
        if (useChapters)
        {
            args.Add("-map_chapters");
            args.Add(chaptersIndex.ToString(CultureInfo.InvariantCulture));
        }
        args.Add("-metadata");
        args.Add("title=" + Path.GetFileNameWithoutExtension(plan.OutputFileName));

        string quality = options.Quality.ToString(CultureInfo.InvariantCulture);
        switch (encoderName)
        {
            case "h264_nvenc":
            case "hevc_nvenc":
                args.AddRange(new[]
                {
                    "-c:v", encoderName,
                    "-preset", options.Preset switch
                    {
                        SpeedPreset.Fast => "p4",
                        SpeedPreset.Quality => "p7",
                        _ => "p6",
                    },
                    "-tune", "hq", "-rc", "vbr", "-cq", quality, "-b:v", "0",
                });
                if (options.BitrateCap || options.MaxBitrateKbps > 0)
                {
                    args.AddRange(new[]
                    {
                        "-maxrate", $"{maxrateK}k",
                        "-bufsize", $"{maxrateK * 2}k",
                    });
                }
                args.AddRange(new[] { "-spatial-aq", "1", "-temporal-aq", "1" });
                break;
            case "libx264":
            case "libx265":
                args.AddRange(new[]
                {
                    "-c:v", encoderName,
                    "-preset", options.Preset switch
                    {
                        SpeedPreset.Fast => "veryfast",
                        SpeedPreset.Quality => "slow",
                        _ => "medium",
                    },
                    "-crf", quality,
                });
                if (options.BitrateCap || options.MaxBitrateKbps > 0)
                {
                    args.AddRange(new[]
                    {
                        "-maxrate", $"{maxrateK}k",
                        "-bufsize", $"{maxrateK * 2}k",
                    });
                }
                args.AddRange(new[] { "-threads", "8" });
                break;
            default: // libsvtav1
                args.AddRange(new[]
                {
                    "-c:v", "libsvtav1",
                    "-preset", options.Preset switch
                    {
                        SpeedPreset.Fast => "8",
                        SpeedPreset.Quality => "4",
                        _ => "6",
                    },
                    "-crf", quality,
                });
                if (options.BitrateCap || options.MaxBitrateKbps > 0)
                {
                    args.AddRange(new[]
                    {
                        "-maxrate", $"{maxrateK}k",
                        "-bufsize", $"{maxrateK * 2}k",
                    });
                }
                break;
        }
        if (options.Codec == VideoCodecKind.Hevc)
            args.AddRange(new[] { "-tag:v", "hvc1" });

        if (anyAudio)
        {
            args.AddRange(new[]
            {
                "-c:a", options.AudioCodec == AudioCodecKind.Opus ? "libopus" : "aac",
                "-b:a", $"{options.AudioBitrateKbps}k",
            });
        }
        args.Add(plan.TempOutputPath);

        string logTag = encoderName switch
        {
            "h264_nvenc" or "hevc_nvenc" => "nvenc",
            "libx265" => "x265",
            "libsvtav1" => "svtav1",
            _ => "x264",
        };
        FfmpegResult result = await RunFfmpegGuardedAsync(
            plan, args, logTag, onProgress, ct);
        if (result.Ok)
        {
            var (ok, actual) = await VerifyOutputAsync(plan, ct);
            result = result with { Verified = ok, ActualDuration = actual };
        }
        return result;
    }

    // ---------- チャプター ----------

    private static async Task WriteChaptersFileAsync(FolderPlan plan, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.AppendLine(";FFMETADATA1");
        sb.AppendLine("title=" + EscapeMetadata(
            Path.GetFileNameWithoutExtension(plan.OutputFileName)));
        double cursor = 0;
        for (int i = 0; i < plan.VideoPaths.Count; i++)
        {
            double duration = i < plan.Infos.Count ? plan.Infos[i].Duration : 0;
            long startMs = (long)Math.Round(cursor * 1000);
            long endMs = (long)Math.Round((cursor + duration) * 1000);
            if (endMs <= startMs) endMs = startMs + 1;
            sb.AppendLine("[CHAPTER]");
            sb.AppendLine("TIMEBASE=1/1000");
            sb.AppendLine($"START={startMs}");
            sb.AppendLine($"END={endMs}");
            sb.AppendLine("title=" + EscapeMetadata(
                Path.GetFileNameWithoutExtension(plan.VideoPaths[i])));
            cursor += duration;
        }
        await File.WriteAllTextAsync(
            plan.ChaptersPath, sb.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
    }

    private static string EscapeMetadata(string value) =>
        value.Replace("\\", "\\\\")
            .Replace("=", "\\=")
            .Replace(";", "\\;")
            .Replace("#", "\\#")
            .Replace("\r", " ")
            .Replace("\n", " ");

    private async Task<(bool Ok, double? ActualDuration)> VerifyOutputAsync(
        FolderPlan plan, CancellationToken ct)
    {
        if (!File.Exists(plan.TempOutputPath)) return (false, null);
        ProbeInfo? info = await ProbeAsync(plan.TempOutputPath, ct);
        if (info is null) return (false, null);
        double tolerance = Math.Max(3.0, plan.TotalDuration * 0.03);
        bool ok = Math.Abs(info.Duration - plan.TotalDuration) <= tolerance;
        return (ok, info.Duration);
    }

    private static void LogAttemptFailure(
        Action<string> log, string label, FfmpegResult result, double expectedDuration)
    {
        if (result.Ok)
        {
            string actualText = result.ActualDuration is { } actual
                ? $"{actual:N1} 秒"
                : "読み取れませんでした";
            log($"    {label} は終了しましたが検証に失敗しました" +
                $"（出力の長さ {actualText}、期待値 {expectedDuration:N1} 秒）。");
        }
        else
        {
            log($"    {label} が失敗しました（終了コード {result.ExitCode}）。");
        }
        if (!string.IsNullOrWhiteSpace(result.StderrTail))
        {
            log($"    {label} ログ（末尾15行、全ログは {result.LogPath} に残しています）:");
            foreach (string line in result.StderrTail.Split('\n'))
                log("    " + line.TrimEnd('\r'));
        }
        else
        {
            log($"    ログは残しています: {result.LogPath}");
        }
    }

    // ---------- ffmpeg 実行（ガード＋進捗） ----------

    private sealed record FfmpegResult(
        bool Ok,
        bool GuardTripped,
        int? ExitCode,
        string StderrTail,
        string LogPath,
        string AttemptLabel,
        bool Verified = false,
        double? ActualDuration = null);

    private async Task<FfmpegResult> RunFfmpegGuardedAsync(
        FolderPlan plan, List<string> args, string logTag,
        FolderProgress onProgress, CancellationToken ct)
    {
        string progressPath = plan.TempOutputPath + ".progress.txt";
        TryDelete(progressPath);
        string logPath = plan.TempOutputPath + "." + logTag + ".log";
        string attemptLabel = logTag switch
        {
            "copy" => "ストリームコピー",
            "nvenc" => "NVENC",
            "x264" => "libx264",
            "x265" => "libx265",
            "svtav1" => "libsvtav1",
            _ => logTag,
        };

        var fullArgs = new List<string>(args);
        fullArgs.Insert(fullArgs.Count - 1, "-progress");
        fullArgs.Insert(fullArgs.Count - 1, progressPath);

        var psi = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in fullArgs)
            psi.ArgumentList.Add(arg);

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        try
        {
            proc.PriorityClass = ProcessPriorityClass.BelowNormal;
        }
        catch
        {
            // 優先度を下げられなくても処理は続ける
        }

        var stderr = new StringBuilder();
        StreamWriter? logWriter = null;
        try
        {
            logWriter = new StreamWriter(
                new FileStream(logPath, FileMode.Create, FileAccess.Write,
                    FileShare.Read),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
            {
                AutoFlush = true,
            };
        }
        catch
        {
            logWriter = null;
        }
        Task stderrTask = Task.Run(async () =>
        {
            string? line;
            while ((line = await proc.StandardError.ReadLineAsync()) is not null)
            {
                lock (stderr)
                {
                    stderr.AppendLine(line);
                    if (stderr.Length > 64 * 1024)
                        stderr.Remove(0, stderr.Length - 64 * 1024);
                    try { logWriter?.WriteLine(line); } catch { /* 書き込み失敗は無視 */ }
                }
            }
        });
        Task stdoutTask = proc.StandardOutput.ReadToEndAsync();

        var watch = Stopwatch.StartNew();
        double smoothSpeed = 0;
        bool guardTripped = false;

        try
        {
            while (!proc.HasExited)
            {
                await Task.Delay(500, ct);

                long size = 0;
                var tempInfo = new FileInfo(plan.TempOutputPath);
                if (tempInfo.Exists)
                {
                    size = tempInfo.Length;
                    if (size > plan.GuardBytes)
                    {
                        guardTripped = true;
                        KillQuietly(proc);
                        break;
                    }
                }

                var (outSeconds, speed) = ReadProgress(progressPath);
                if (speed > 0)
                    smoothSpeed = smoothSpeed <= 0
                        ? speed
                        : 0.7 * smoothSpeed + 0.3 * speed;

                double percent = plan.TotalDuration > 0
                    ? Math.Clamp(100.0 * outSeconds / plan.TotalDuration, 0, 99)
                    : 0;

                TimeSpan? eta = null;
                if (smoothSpeed > 0 && outSeconds > 0 && plan.TotalDuration > outSeconds)
                {
                    eta = TimeSpan.FromSeconds(
                        (plan.TotalDuration - outSeconds) / smoothSpeed);
                }
                else if (percent > 1)
                {
                    eta = TimeSpan.FromSeconds(
                        watch.Elapsed.TotalSeconds * (100 - percent) / percent);
                }

                onProgress(percent, watch.Elapsed, eta, smoothSpeed, size);
            }
        }
        catch (OperationCanceledException)
        {
            KillQuietly(proc);
            try { await proc.WaitForExitAsync(); } catch { /* 終了待ち失敗は無視 */ }
            try { await Task.WhenAll(stderrTask, stdoutTask); } catch { /* 読み取り失敗は無視 */ }
            try { logWriter?.Dispose(); } catch { /* 後始末失敗は無視 */ }
            TryDelete(progressPath);
            throw;
        }

        await proc.WaitForExitAsync();
        try { await Task.WhenAll(stderrTask, stdoutTask); } catch { /* 読み取り失敗は無視 */ }
        try { logWriter?.Dispose(); } catch { /* 後始末失敗は無視 */ }
        TryDelete(progressPath);

        int? exitCode = null;
        try { exitCode = proc.ExitCode; } catch { /* 取得できない場合は null */ }

        string tail;
        lock (stderr)
        {
            string[] lines = stderr.ToString()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            tail = string.Join("\n", lines.TakeLast(15));
        }

        return new FfmpegResult(
            Ok: !guardTripped && exitCode == 0,
            GuardTripped: guardTripped,
            ExitCode: exitCode,
            StderrTail: tail,
            LogPath: logPath,
            AttemptLabel: attemptLabel);
    }

    private static (double OutSeconds, double Speed) ReadProgress(string progressPath)
    {
        double outSeconds = 0, speed = 0;
        try
        {
            using var stream = new FileStream(
                progressPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            string text = reader.ReadToEnd();
            string[] lines = text.Split('\n');
            foreach (string raw in lines.TakeLast(40))
            {
                string line = raw.Trim();
                if (line.StartsWith("out_time_us=", StringComparison.Ordinal)
                    && long.TryParse(line["out_time_us=".Length..],
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out long us))
                {
                    outSeconds = us / 1_000_000.0;
                }
                else if (line.StartsWith("speed=", StringComparison.Ordinal))
                {
                    string value = line["speed=".Length..].Trim().TrimEnd('x');
                    double.TryParse(value, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out speed);
                }
            }
        }
        catch
        {
            // 進捗ファイルがまだ無い／読めない場合は 0 のまま
        }
        return (outSeconds, speed);
    }

    private static void KillQuietly(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // 既に終了している場合などは無視
        }
    }

    private static void CleanupTemp(FolderPlan plan, bool keepChapters = false)
    {
        TryDelete(plan.TempOutputPath);
        TryDelete(plan.ListPath);
        TryDelete(plan.TempOutputPath + ".progress.txt");
        if (!keepChapters)
            TryDelete(plan.ChaptersPath);
        // 試行ごとのログは失敗原因を確認できるよう残す。
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 消せなくても処理は止めない
        }
    }
}
