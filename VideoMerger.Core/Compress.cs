using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;

namespace VideoMerger;

/// <summary>圧縮モードの1ファイル分の計画。</summary>
public sealed class CompressPlan : INotifyPropertyChanged
{
    private bool _include;
    private string _status = "";
    private bool _canProcess;
    private string _outputFileName = "";
    private string _outputDirectory = "";
    private bool _outputBlocked;
    private string? _thumbnailPath;
    private string _estimateText = "-";

    public required string FilePath { get; init; }
    public required string RootPath { get; init; }

    /// <summary>ルートからの相対フォルダ（構造保持出力用、""=ルート直下）。</summary>
    public string RelativeDir { get; init; } = "";

    public ProbeInfo? Info { get; init; }
    public long SourceBytes { get; init; }
    public int BatchIndex { get; set; } = 1;
    public bool BaseCanProcess { get; init; }
    public string BaseStatus { get; init; } = "";
    public bool IsCompleted { get; set; }
    public bool IsFailed { get; set; }

    public string FileName => Path.GetFileName(FilePath);
    public string FolderPath => Path.GetDirectoryName(FilePath) ?? "";
    public string FolderName => Path.GetFileName(FolderPath);
    public string DisplayName => RelativeDir.Length > 0
        ? Path.Combine(RelativeDir, FileName)
        : FileName;
    public double Duration => Info?.Duration ?? 0;
    public double GuardBytes => SourceBytes * MergeEngine.MaxOutputRatio + 50.0 * 1024 * 1024;
    public string SizeText => Format.MB(SourceBytes);
    public string DurationText => Duration > 0 ? Format.Duration(Duration) : "-";
    public string ResolutionText => Info is null
        ? "-"
        : $"{Info.Width}x{Info.Height} {Info.Fps:N0}fps {Info.VideoCodec}";

    public bool CanProcess
    {
        get => _canProcess;
        set => SetField(ref _canProcess, value);
    }

    public string OutputFileName
    {
        get => _outputFileName.Length > 0
            ? _outputFileName
            : Path.GetFileNameWithoutExtension(FileName) + ".mp4";
        private set => SetField(ref _outputFileName, value);
    }

    public string OutputDirectory =>
        _outputDirectory.Length > 0 ? _outputDirectory : FolderPath;

    public string OutputPath => Path.Combine(OutputDirectory, OutputFileName);
    public string TempOutputPath => Path.Combine(OutputDirectory, ".compressed_tmp.mp4");

    public string? ThumbnailPath
    {
        get => _thumbnailPath;
        set => SetField(ref _thumbnailPath, value);
    }

    public string EstimateText
    {
        get => _estimateText;
        set => SetField(ref _estimateText, value);
    }

    /// <summary>名前・出力先設定から予定出力を再計算する。</summary>
    public void ApplyOutputSettings(CompressOptions options)
    {
        if (IsCompleted) return;
        OutputFileName = options.ComputeFileName(
            Path.GetFileNameWithoutExtension(FileName), FolderName, BatchIndex);
        _outputDirectory = options.OutputMode switch
        {
            CompressOutputMode.Flat => options.OutputDir,
            CompressOutputMode.Structure => RelativeDir.Length > 0
                ? Path.Combine(options.OutputDir, RelativeDir)
                : options.OutputDir,
            _ => Path.Combine(FolderPath, "compressed"),
        };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OutputPath)));

        bool destMissing = options.OutputMode != CompressOutputMode.Subfolder
            && string.IsNullOrWhiteSpace(options.OutputDir);
        if (destMissing)
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = "スキップ（出力先フォルダが未指定です）";
            return;
        }
        if (Path.GetFullPath(OutputPath).Equals(
                Path.GetFullPath(FilePath), StringComparison.OrdinalIgnoreCase))
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = "スキップ（出力先が元ファイルと同じです）";
            return;
        }
        if (File.Exists(OutputPath))
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = $"スキップ（出力ファイルが既にあります: {OutputFileName}）";
            return;
        }
        if (!BaseCanProcess)
        {
            _outputBlocked = false;
            CanProcess = false;
            Include = false;
            Status = BaseStatus;
            return;
        }
        bool wasBlocked = _outputBlocked;
        _outputBlocked = false;
        CanProcess = true;
        if (wasBlocked) Include = true;
        if (Status.StartsWith("スキップ", StringComparison.Ordinal) || wasBlocked)
            Status = "待機中";
    }

    public void BlockAsDuplicateOutput()
    {
        if (IsCompleted || !CanProcess) return;
        _outputBlocked = true;
        CanProcess = false;
        Include = false;
        Status = $"スキップ（出力先が他のファイルと重なっています: {OutputFileName}）";
    }

    public bool Include
    {
        get => _include;
        set => SetField(ref _include, value);
    }

    public string Status
    {
        get => _status;
        set => SetField(ref _status, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed partial class MergeEngine
{
    // ---------- 圧縮スキャン ----------

    public async Task<List<CompressPlan>> ScanCompressAsync(
        IReadOnlyList<string> roots,
        MergeOptions options,
        CompressOptions compress,
        Action<string> log,
        CancellationToken ct)
    {
        options.Normalize();
        compress.Normalize();
        var files = new List<(string Root, string File)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int depth = options.Recursive ? options.ScanDepth : 0;

        foreach (string root in roots)
        {
            if (!Directory.Exists(root)) continue;
            var found = new List<string>();
            CollectVideoFiles(root, depth, compress, found);
            foreach (string file in found
                .OrderBy(f => Path.GetRelativePath(root, f), NaturalSortComparer.Instance))
            {
                if (seen.Add(file))
                    files.Add((root, file));
            }
        }

        var plans = new List<CompressPlan>();
        for (int i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            (string root, string file) = files[i];
            ProbeInfo? info = await ProbeAsync(file, ct);
            bool ok = info is not null && info.Duration > 0;
            if (!ok)
                log($"[{Path.GetFileName(file)}] ffprobeで読めないためスキップします。");
            string relativeDir = Path.GetRelativePath(
                root, Path.GetDirectoryName(file) ?? root);
            if (relativeDir == ".") relativeDir = "";
            var plan = new CompressPlan
            {
                FilePath = file,
                RootPath = root,
                RelativeDir = relativeDir,
                Info = ok ? info : null,
                SourceBytes = new FileInfo(file).Length,
                BatchIndex = i + 1,
                BaseCanProcess = ok,
                BaseStatus = "スキップ（ffprobeで読めないファイルです）",
                Include = ok,
                Status = ok ? "待機中" : "スキップ（ffprobeで読めないファイルです）",
            };
            plan.ApplyOutputSettings(compress);
            plans.Add(plan);
        }

        var seenOutputs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CompressPlan plan in plans)
        {
            if (!plan.CanProcess) continue;
            if (!seenOutputs.Add(plan.OutputPath))
                plan.BlockAsDuplicateOutput();
        }
        return plans;
    }

    private static void CollectVideoFiles(
        string dir, int depth, CompressOptions compress, List<string> result)
    {
        string[] entries;
        try { entries = Directory.GetFiles(dir); }
        catch { return; }
        foreach (string file in entries)
        {
            if (!IsVideoFile(file)) continue;
            string name = Path.GetFileName(file);
            if (name.Equals(".compressed_tmp.mp4", StringComparison.OrdinalIgnoreCase)
                || name.Equals(".merged_tmp.mp4", StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(file);
        }
        if (depth <= 0) return;
        string[] subdirs;
        try { subdirs = Directory.GetDirectories(dir); }
        catch { return; }
        foreach (string sub in subdirs)
        {
            string name = Path.GetFileName(sub);
            if (name.Equals("source", StringComparison.OrdinalIgnoreCase)
                || name.Equals("short", StringComparison.OrdinalIgnoreCase)
                || name.Equals("compressed", StringComparison.OrdinalIgnoreCase))
                continue;
            if (compress.OutputMode != CompressOutputMode.Subfolder
                && compress.OutputDir.Length > 0
                && IsSameOrAncestor(compress.OutputDir, sub))
                continue;
            CollectVideoFiles(sub, depth - 1, compress, result);
        }
    }

    private static bool IsSameOrAncestor(string ancestor, string path)
    {
        string a = Path.GetFullPath(ancestor).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string p = Path.GetFullPath(path).TrimEnd(
            Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return p.Equals(a, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(a + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>圧縮後の粗いサイズ見積もり（バイト）。</summary>
    public static double EstimateCompressBytes(
        CompressPlan plan, MergeOptions options, CompressOptions compress)
    {
        if (!plan.CanProcess || plan.Duration <= 0)
            return 0;
        double audioBps = compress.AudioMode == CompressAudioMode.Copy
            ? 160_000
            : options.AudioBitrateKbps * 1000.0;
        if (options.MaxBitrateKbps > 0)
        {
            return Math.Min(plan.SourceBytes,
                (options.MaxBitrateKbps * 1000.0 + audioBps) * plan.Duration / 8.0);
        }
        double aggregateBps = plan.SourceBytes * 8.0 / plan.Duration;
        if (options.BitrateCap)
        {
            double capBps = Math.Max(300_000, aggregateBps * 0.92 - 160_000);
            return Math.Min(plan.SourceBytes * 0.95,
                (capBps + audioBps) * plan.Duration / 8.0);
        }
        double factor = Math.Pow(2.0, (21 - options.Quality) / 6.0) * 0.6;
        return plan.SourceBytes * Math.Clamp(factor, 0.1, 1.2);
    }

    // ---------- 圧縮実行 ----------

    public async Task<RunSummary> RunCompressAsync(
        List<CompressPlan> plans,
        MergeOptions options,
        CompressOptions compress,
        bool pilot,
        Action<string> log,
        Action<ProgressInfo> onProgress,
        CancellationToken ct,
        PauseGate? pauseGate = null)
    {
        options.Normalize();
        compress.Normalize();
        var targets = plans.Where(p => p.CanProcess && p.Include).ToList();
        if (pilot && targets.Count > 1)
            targets = targets.Take(1).ToList();

        int done = 0, failed = 0, skippedLarger = 0;
        var completedSeconds = new List<double>();

        for (int index = 0; index < targets.Count; index++)
        {
            CompressPlan plan = targets[index];
            double overallBase = 100.0 * index / targets.Count;
            double overallSpan = 100.0 / targets.Count;
            var watch = Stopwatch.StartNew();
            try
            {
                FolderOutcome outcome = await ProcessCompressAsync(
                    plan, options, compress, log,
                    (percent, elapsed, eta, speed, outputBytes) =>
                    {
                        double overall = Math.Min(99.0,
                            overallBase + overallSpan * percent / 100.0);
                        TimeSpan? overallEta = null;
                        if (eta is { } fileEta)
                        {
                            int remaining = targets.Count - index - 1;
                            double avg = completedSeconds.Count > 0
                                ? completedSeconds.Average()
                                : elapsed.TotalSeconds + fileEta.TotalSeconds;
                            overallEta = fileEta + TimeSpan.FromSeconds(remaining * avg);
                        }
                        onProgress(new ProgressInfo(
                            overall, percent, plan.FileName,
                            index + 1, targets.Count,
                            elapsed, eta, overallEta, speed,
                            outputBytes, plan.GuardBytes));
                    },
                    ct);
                completedSeconds.Add(watch.Elapsed.TotalSeconds);

                if (outcome == FolderOutcome.Done)
                {
                    done++;
                    int remaining = targets.Count - index - 1;
                    onProgress(new ProgressInfo(
                        Math.Min(100.0, overallBase + overallSpan), 100.0,
                        plan.FileName, index + 1, targets.Count,
                        watch.Elapsed, TimeSpan.Zero,
                        remaining == 0
                            ? TimeSpan.Zero
                            : completedSeconds.Count > 0
                                ? TimeSpan.FromSeconds(remaining * completedSeconds.Average())
                                : null,
                        0, 0, plan.GuardBytes));
                }
                else if (outcome == FolderOutcome.GuardStopped)
                {
                    failed++;
                    return new RunSummary(done, failed, GuardStopped: true, Cancelled: false);
                }
                else if (outcome == FolderOutcome.Skipped)
                {
                    skippedLarger++;
                }
                else
                {
                    failed++;
                }
            }
            catch (OperationCanceledException)
            {
                plan.Status = "停止しました（元ファイルはそのままです）";
                log($"[{plan.FileName}] 停止しました。部分ファイルは削除済みで、元ファイルはそのままです。");
                return new RunSummary(done, failed, GuardStopped: false, Cancelled: true);
            }

            if (pauseGate is not null && index < targets.Count - 1)
            {
                try { await pauseGate.WaitIfPausedAsync(log, ct); }
                catch (OperationCanceledException)
                {
                    return new RunSummary(done, failed, GuardStopped: false, Cancelled: true);
                }
            }
        }

        if (targets.Count > 0 && done > 0)
        {
            CompressPlan last = targets[^1];
            onProgress(new ProgressInfo(
                100.0, 100.0, last.FileName, targets.Count, targets.Count,
                TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0, 0, last.GuardBytes));
        }
        if (skippedLarger > 0)
            log($"圧縮しても小さくならないためスキップ: {skippedLarger} 件（元ファイルはそのまま）。");
        return new RunSummary(done, failed, GuardStopped: false, Cancelled: false);
    }

    private async Task<FolderOutcome> ProcessCompressAsync(
        CompressPlan plan, MergeOptions options, CompressOptions compress,
        Action<string> log, FolderProgress onProgress, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(plan.OutputDirectory);
        }
        catch (Exception ex)
        {
            plan.Status = "スキップ（出力先を作れません）";
            plan.IsFailed = true;
            log($"[{plan.FileName}] 出力先フォルダを作れないためスキップします: {ex.Message}");
            return FolderOutcome.Failed;
        }
        if (File.Exists(plan.OutputPath))
        {
            plan.Status = $"スキップ（出力ファイルが既にあります: {plan.OutputFileName}）";
            log($"[{plan.FileName}] 出力ファイル {plan.OutputFileName} が既にあるためスキップします。");
            return FolderOutcome.Skipped;
        }

        string? root = Path.GetPathRoot(Path.GetFullPath(plan.OutputDirectory));
        if (!string.IsNullOrEmpty(root))
        {
            try
            {
                var drive = new DriveInfo(root);
                if (drive.AvailableFreeSpace < plan.GuardBytes + ReserveBytes)
                {
                    plan.Status = "スキップ（空き容量不足）";
                    log($"[{plan.FileName}] 出力先の空き容量が不足しているためスキップします" +
                        $"（必要: ガード上限 {Format.MB(plan.GuardBytes)} + 予備 2 GB）。");
                    return FolderOutcome.Skipped;
                }
            }
            catch
            {
                // 取れなければ進める
            }
        }

        plan.Status = "処理中";
        plan.IsFailed = false;
        log($"[{plan.FileName}] {Format.MB(plan.SourceBytes)}、" +
            $"{Format.Duration(plan.Duration)} → {plan.OutputFileName}、" +
            $"ガード上限 {Format.MB(plan.GuardBytes)}");
        if (options.Av1FallsBackToCpu)
        {
            log("    AV1 + NVENC はこの世代の GPU では使えないため、" +
                "libsvtav1（CPU）でエンコードします。");
        }

        TryDelete(plan.TempOutputPath);
        var watch = Stopwatch.StartNew();
        FfmpegResult? result = null;
        bool verified = false;

        var attempts = new List<EncoderKind>();
        if (options.Encoder == EncoderKind.Nvenc && !options.Av1FallsBackToCpu)
            attempts.Add(EncoderKind.Nvenc);
        attempts.Add(EncoderKind.X264);

        try
        {
            foreach (EncoderKind attempt in attempts)
            {
                string encoderName = options.EffectiveVideoEncoder(attempt);
                log($"    エンコーダー: {encoderName}");
                result = await TryCompressAttemptAsync(
                    plan, options, compress, encoderName, options.Chapters,
                    log, onProgress, ct);
                verified = result.Verified;
                if (!verified && !result.GuardTripped && options.Chapters)
                {
                    LogAttemptFailure(log, $"{encoderName}（チャプター付き）",
                        result, plan.Duration);
                    log("    チャプターなしでやり直します。");
                    TryDelete(plan.TempOutputPath);
                    result = await TryCompressAttemptAsync(
                        plan, options, compress, encoderName, false,
                        log, onProgress, ct);
                    verified = result.Verified;
                }
                if (verified || result.GuardTripped)
                    break;
                if (attempt == EncoderKind.Nvenc)
                {
                    LogAttemptFailure(log, "NVENC", result, plan.Duration);
                    log("    CPU エンコーダーでやり直します。");
                    TryDelete(plan.TempOutputPath);
                }
            }
        }
        catch (OperationCanceledException)
        {
            TryDelete(plan.TempOutputPath);
            TryDelete(Path.Combine(plan.OutputDirectory, ".merged_tmp.mp4"));
            throw;
        }

        if (result is { GuardTripped: true })
        {
            plan.Status = "サイズガードで停止（元ファイルはそのままです）";
            plan.IsFailed = true;
            log($"[{plan.FileName}] 出力がガード上限を超えたため停止しました。" +
                "元ファイルはそのままで、全体の処理も止めます。");
            log($"    ログは残しています: {result.LogPath}");
            TryDelete(plan.TempOutputPath);
            return FolderOutcome.GuardStopped;
        }

        if (!verified)
        {
            plan.Status = "失敗（元ファイルはそのままです）";
            plan.IsFailed = true;
            if (result is not null)
                LogAttemptFailure(log, $"[{plan.FileName}] {result.AttemptLabel}",
                    result, plan.Duration);
            TryDelete(plan.TempOutputPath);
            return FolderOutcome.Failed;
        }

        long outputBytes = new FileInfo(plan.TempOutputPath).Length;
        if (compress.SkipIfLarger && outputBytes >= plan.SourceBytes)
        {
            plan.Status = "スキップ（圧縮しても小さくなりません）";
            plan.Include = false;
            log($"[{plan.FileName}] 圧縮結果 {Format.MB(outputBytes)} が元 " +
                $"{Format.MB(plan.SourceBytes)} 以上のため破棄しました（元はそのまま）。");
            TryDelete(plan.TempOutputPath);
            return FolderOutcome.Skipped;
        }

        if (File.Exists(plan.OutputPath))
        {
            plan.Status = $"スキップ（出力ファイルが既にあります: {plan.OutputFileName}）";
            log($"[{plan.FileName}] 出力ファイルが途中で現れたため配置しません。");
            TryDelete(plan.TempOutputPath);
            return FolderOutcome.Skipped;
        }

        File.Move(plan.TempOutputPath, plan.OutputPath);

        if (compress.Original == OriginalHandling.MoveToSource)
        {
            string sourceDir = Path.Combine(plan.FolderPath, "source");
            Directory.CreateDirectory(sourceDir);
            string dest = Path.Combine(sourceDir, plan.FileName);
            int n = 1;
            while (File.Exists(dest))
            {
                dest = Path.Combine(sourceDir,
                    $"{Path.GetFileNameWithoutExtension(plan.FileName)}_{n}" +
                    $"{Path.GetExtension(plan.FileName)}");
                n++;
            }
            File.Move(plan.FilePath, dest);
        }

        plan.Status = "完了";
        plan.Include = false;
        plan.IsCompleted = true;
        plan.IsFailed = false;
        log($"[{plan.FileName}] 完了（{watch.Elapsed.TotalSeconds:N0} 秒）: " +
            $"{Format.MB(plan.SourceBytes)} → {Format.MB(outputBytes)}" +
            $"（x{(double)outputBytes / plan.SourceBytes:N2}）、出力 {plan.OutputPath}" +
            (compress.Original == OriginalHandling.MoveToSource
                ? "、元ファイルは source へ移動しました。"
                : "、元ファイルはそのままです。"));
        return FolderOutcome.Done;
    }

    private async Task<FfmpegResult> TryCompressAttemptAsync(
        CompressPlan plan, MergeOptions options, CompressOptions compress,
        string encoderName, bool useChapters, Action<string> log,
        FolderProgress onProgress, CancellationToken ct)
    {
        ProbeInfo info = plan.Info!;
        int width = info.Width, height = info.Height;
        if (Math.Abs(info.Rotation) % 180 == 90)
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

        double fps = info.Fps;
        if (fps <= 0) fps = 30.0;
        if (fps > options.EffectiveFpsCap) fps = options.EffectiveFpsCap;
        string fpsText = fps.ToString("0.###", CultureInfo.InvariantCulture);

        bool audioReencode = info.HasAudio
            && (compress.AudioMode != CompressAudioMode.Copy || options.Loudnorm);
        if (info.HasAudio && compress.AudioMode == CompressAudioMode.Copy
            && options.Loudnorm)
        {
            log("    loudnorm のため音声は AAC で再エンコードします。");
        }

        string filter =
            $"[0:v]scale={width}:{height}:force_original_aspect_ratio=decrease," +
            $"pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,setsar=1,fps={fpsText},format=yuv420p[vout]";
        if (audioReencode)
        {
            filter += options.Loudnorm
                ? ";[0:a]aresample=48000,loudnorm=I=-16:TP=-1.5:LRA=11,aresample=48000[aout]"
                : ";[0:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[aout]";
        }

        double aggregateBps = plan.Duration > 0
            ? plan.SourceBytes * 8.0 / plan.Duration
            : 0;
        int autoCapK = (int)(Math.Max(300_000, aggregateBps * 0.92 - 160_000) / 1000);
        int maxrateK = options.MaxBitrateKbps > 0 ? options.MaxBitrateKbps : autoCapK;
        bool capApplies = options.BitrateCap || options.MaxBitrateKbps > 0;

        bool cpuTwoPass = compress.TwoPass
            && encoderName is "libx264" or "libx265";
        if (compress.TwoPass && encoderName == "libsvtav1")
            log("    libsvtav1 では2パスを使わず1パスで処理します。");

        string logTag = encoderName switch
        {
            "h264_nvenc" or "hevc_nvenc" => "nvenc",
            "libx265" => "x265",
            "libsvtav1" => "svtav1",
            _ => "x264",
        };

        List<string> BuildArgs(int pass, string passLogPrefix)
        {
            var args = new List<string>
            {
                "-hide_banner", "-nostats", "-loglevel", "warning", "-y",
                "-i", plan.FilePath,
                "-filter_complex", filter,
                "-map", "[vout]",
            };
            if (info.HasAudio)
            {
                args.Add("-map");
                args.Add(audioReencode ? "[aout]" : "0:a:0");
            }
            if (useChapters && pass != 1)
            {
                args.Add("-map_chapters");
                args.Add("0");
            }
            if (pass != 1)
            {
                args.Add("-metadata");
                args.Add("title=" + Path.GetFileNameWithoutExtension(plan.OutputFileName));
            }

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
                    if (compress.TwoPass)
                        args.AddRange(new[] { "-multipass", "fullres" });
                    if (capApplies)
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
                    });
                    if (encoderName == "libx264" && compress.Tune.Length > 0)
                        args.AddRange(new[] { "-tune", compress.Tune });
                    if (cpuTwoPass)
                    {
                        int targetK = capApplies
                            ? maxrateK
                            : Math.Max(300, (int)(aggregateBps * 0.7 / 1000));
                        args.AddRange(new[]
                        {
                            "-b:v", $"{targetK}k",
                            "-maxrate", $"{targetK}k",
                            "-bufsize", $"{targetK * 2}k",
                            "-pass", pass.ToString(CultureInfo.InvariantCulture),
                            "-passlogfile", passLogPrefix,
                        });
                    }
                    else
                    {
                        args.AddRange(new[] { "-crf", quality });
                        if (capApplies)
                        {
                            args.AddRange(new[]
                            {
                                "-maxrate", $"{maxrateK}k",
                                "-bufsize", $"{maxrateK * 2}k",
                            });
                        }
                    }
                    args.AddRange(new[] { "-threads", "8" });
                    break;
                default:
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
                    if (capApplies)
                    {
                        args.AddRange(new[]
                        {
                            "-maxrate", $"{maxrateK}k",
                            "-bufsize", $"{maxrateK * 2}k",
                        });
                    }
                    break;
            }
            if (options.Codec == VideoCodecKind.Hevc && pass != 1)
                args.AddRange(new[] { "-tag:v", "hvc1" });

            if (pass == 1)
            {
                args.AddRange(new[] { "-an", "-f", "null", "-" });
            }
            else
            {
                if (info.HasAudio)
                {
                    if (audioReencode)
                    {
                        bool opus = compress.AudioMode == CompressAudioMode.Opus
                            && !options.Loudnorm;
                        args.AddRange(new[]
                        {
                            "-c:a", opus ? "libopus" : "aac",
                            "-b:a", $"{options.AudioBitrateKbps}k",
                        });
                    }
                    else
                    {
                        args.AddRange(new[] { "-c:a", "copy" });
                    }
                }
                args.Add(plan.TempOutputPath);
            }
            return args;
        }

        // FolderPlan 形式のガード実行を流用するための最小アダプタ
        var adapter = new FolderPlan
        {
            FolderPath = plan.OutputDirectory,
            FolderName = plan.FolderName,
            VideoPaths = new List<string> { plan.FilePath },
            Infos = new List<ProbeInfo> { info },
            SourceBytes = plan.SourceBytes,
            TotalDuration = plan.Duration,
            BaseCanProcess = true,
        };
        // TempOutputPath は出力先/.merged_tmp.mp4 になるため、圧縮用名に合わせる
        // （ガード・進捗・ログはアダプタ側のパスで統一し、後で移動する）
        string adapterTemp = adapter.TempOutputPath;

        FfmpegResult result;
        if (cpuTwoPass)
        {
            log("    2パスで処理します（品質指定はビットレート目標に置き換わります）。");
            string passLogPrefix = Path.Combine(
                Path.GetTempPath(), "VideoMerger",
                "passlog-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(passLogPrefix)!);
            try
            {
                FolderProgress pass1Progress = (percent, elapsed, eta, speed, bytes) =>
                    onProgress(percent / 2, elapsed,
                        eta is { } e ? e + e : null, speed, bytes);
                result = await RunFfmpegGuardedAsync(
                    adapter, BuildArgs(1, passLogPrefix), logTag, pass1Progress, ct);
                if (!result.Ok || result.GuardTripped)
                    return result;
                FolderProgress pass2Progress = (percent, elapsed, eta, speed, bytes) =>
                    onProgress(50 + percent / 2, elapsed, eta, speed, bytes);
                result = await RunCompressFinalPassAsync(
                    adapter, plan, BuildArgs(2, passLogPrefix), logTag,
                    pass2Progress, ct);
            }
            finally
            {
                foreach (string f in Directory.GetFiles(
                    Path.GetDirectoryName(passLogPrefix)!,
                    Path.GetFileName(passLogPrefix) + "*"))
                {
                    TryDelete(f);
                }
            }
        }
        else
        {
            result = await RunCompressFinalPassAsync(
                adapter, plan, BuildArgs(0, ""), logTag, onProgress, ct);
        }
        _ = adapterTemp;
        return result;
    }

    /// <summary>
    /// 最終パスの実行。出力はアダプタの一時名（.merged_tmp.mp4）に出し、
    /// 検証後に圧縮用の一時名（.compressed_tmp.mp4）へ移す。
    /// ログは .compressed_tmp.mp4.{tag}.log に残す。
    /// </summary>
    private async Task<FfmpegResult> RunCompressFinalPassAsync(
        FolderPlan adapter, CompressPlan plan, List<string> args, string logTag,
        FolderProgress onProgress, CancellationToken ct)
    {
        // 最後の引数（出力先）をアダプタの一時パスに差し替える
        args[^1] = adapter.TempOutputPath;
        FfmpegResult result = await RunFfmpegGuardedAsync(
            adapter, args, logTag, onProgress, ct);

        // ログを圧縮用の名前に寄せる
        string compressLog = plan.TempOutputPath + "." + logTag + ".log";
        try
        {
            if (File.Exists(result.LogPath))
                File.Move(result.LogPath, compressLog, overwrite: true);
        }
        catch
        {
            compressLog = result.LogPath;
        }
        result = result with { LogPath = compressLog };

        if (result.Ok && File.Exists(adapter.TempOutputPath))
        {
            ProbeInfo? info = await ProbeAsync(adapter.TempOutputPath, ct);
            bool ok = info is not null
                && Math.Abs(info.Duration - plan.Duration)
                    <= Math.Max(3.0, plan.Duration * 0.03);
            result = result with
            {
                Verified = ok,
                ActualDuration = info?.Duration,
            };
            if (ok)
            {
                TryDelete(plan.TempOutputPath);
                File.Move(adapter.TempOutputPath, plan.TempOutputPath);
            }
            else
            {
                TryDelete(adapter.TempOutputPath);
            }
        }
        return result;
    }
}
