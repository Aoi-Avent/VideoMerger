using System.Text;
using VideoMerger;

namespace VideoMerger.Cli;

/// <summary>
/// VideoMerger のコマンドライン版。GUI と同じ Core エンジンを使う。
/// 終了コード: 0=成功、1=失敗／キャンセル、2=使い方の誤り・ffmpeg なし。
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;

        var targets = new List<string>();
        var options = new MergeOptions();
        var compress = new CompressOptions();
        string appMode = "merge";
        string? outputDirArg = null;
        string? outputModeArg = null;
        string? prefixArg = null;
        string? suffixArg = null;
        string? templateArg = null;
        bool pilot = false;
        bool scanOnly = false;

        string? NextValue(int i, string flag) =>
            i + 1 < args.Length ? args[i + 1] : null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            string? value;
            switch (arg)
            {
                case "--help":
                case "-h":
                    PrintHelp();
                    return 0;
                case "--version":
                    Console.WriteLine($"VideoMerger.Cli {{AppVersion.Current}}");
                    return 0;
                case "--target":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--target にはフォルダが必要です。");
                    targets.Add(value);
                    i++;
                    break;
                case "--encoder":
                    value = NextValue(i, arg);
                    if (value is "nvenc") options.Encoder = EncoderKind.Nvenc;
                    else if (value is "x264") options.Encoder = EncoderKind.X264;
                    else return UsageError("--encoder は nvenc か x264 です。");
                    i++;
                    break;
                case "--pilot":
                    pilot = true;
                    break;
                case "--scan-only":
                    scanOnly = true;
                    break;
                case "--name-mode":
                    value = NextValue(i, arg);
                    OutputNameMode? mode = NamingOptions.ParseMode(value);
                    if (mode is null)
                        return UsageError("--name-mode は folder / first / folder-first です。");
                    options.Naming.Mode = mode.Value;
                    i++;
                    break;
                case "--separator":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--separator には文字列が必要です。");
                    options.Naming.Separator = value;
                    i++;
                    break;
                case "--prefix":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--prefix には文字列が必要です。");
                    prefixArg = value;
                    i++;
                    break;
                case "--suffix":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--suffix には文字列が必要です。");
                    suffixArg = value;
                    i++;
                    break;
                case "--template":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--template には文字列が必要です。");
                    templateArg = value;
                    i++;
                    break;
                case "--output-dir":
                    value = NextValue(i, arg);
                    if (value is null) return UsageError("--output-dir にはフォルダが必要です。");
                    outputDirArg = value;
                    i++;
                    break;
                case "--output-mode":
                    value = NextValue(i, arg);
                    if (value is "same" or "subfolder" or "flat" or "structure")
                        outputModeArg = value;
                    else return UsageError(
                        "--output-mode は same / flat / structure（圧縮時は subfolder / flat / structure）です。");
                    i++;
                    break;
                case "--codec":
                    value = NextValue(i, arg);
                    if (value is "h264") options.Codec = VideoCodecKind.H264;
                    else if (value is "hevc") options.Codec = VideoCodecKind.Hevc;
                    else if (value is "av1") options.Codec = VideoCodecKind.Av1;
                    else return UsageError("--codec は h264 / hevc / av1 です。");
                    i++;
                    break;
                case "--quality":
                    value = NextValue(i, arg);
                    if (!int.TryParse(value, out int quality) || quality is < 16 or > 32)
                        return UsageError("--quality は 16〜32 の整数です。");
                    options.Quality = quality;
                    i++;
                    break;
                case "--preset":
                    value = NextValue(i, arg);
                    if (value is "fast") options.Preset = SpeedPreset.Fast;
                    else if (value is "balanced") options.Preset = SpeedPreset.Balanced;
                    else if (value is "quality") options.Preset = SpeedPreset.Quality;
                    else return UsageError("--preset は fast / balanced / quality です。");
                    i++;
                    break;
                case "--max-height":
                    value = NextValue(i, arg);
                    if (value is "0" or "original") options.MaxHeight = 0;
                    else if (value is "1080" or "1080p") options.MaxHeight = 1080;
                    else if (value is "720" or "720p") options.MaxHeight = 720;
                    else return UsageError("--max-height は original / 1080 / 720 です。");
                    i++;
                    break;
                case "--fps-cap":
                    value = NextValue(i, arg);
                    if (value is "0" or "original") options.FpsCap = 0;
                    else if (value is "30") options.FpsCap = 30;
                    else if (value is "60") options.FpsCap = 60;
                    else return UsageError("--fps-cap は original / 30 / 60 です。");
                    i++;
                    break;
                case "--audio-codec":
                    value = NextValue(i, arg);
                    if (value is "aac")
                    {
                        options.AudioCodec = AudioCodecKind.Aac;
                        compress.AudioMode = CompressAudioMode.Aac;
                    }
                    else if (value is "opus")
                    {
                        options.AudioCodec = AudioCodecKind.Opus;
                        compress.AudioMode = CompressAudioMode.Opus;
                    }
                    else if (value is "copy")
                    {
                        compress.AudioMode = CompressAudioMode.Copy;
                    }
                    else return UsageError("--audio-codec は aac / opus / copy（圧縮時）です。");
                    i++;
                    break;
                case "--audio-bitrate":
                    value = NextValue(i, arg);
                    string bitrateText = (value ?? "").TrimEnd('k', 'K');
                    if (!int.TryParse(bitrateText, out int bitrate)
                        || bitrate is not (96 or 128 or 160 or 192))
                        return UsageError("--audio-bitrate は 96 / 128 / 160 / 192 です。");
                    options.AudioBitrateKbps = bitrate;
                    i++;
                    break;
                case "--loudnorm":
                    options.Loudnorm = true;
                    break;
                case "--chapters":
                    options.Chapters = true;
                    break;
                case "--no-chapters":
                    options.Chapters = false;
                    break;
                case "--no-bitrate-cap":
                    options.BitrateCap = false;
                    break;
                case "--recursive":
                    options.Recursive = true;
                    if (options.ScanDepth < 2) options.ScanDepth = 2;
                    break;
                case "--depth":
                    value = NextValue(i, arg);
                    if (value is "1") options.ScanDepth = 1;
                    else if (value is "2") options.ScanDepth = 2;
                    else return UsageError("--depth は 1 / 2 です。");
                    options.Recursive = true;
                    i++;
                    break;
                case "--mode":
                    value = NextValue(i, arg);
                    if (value is "merge" or "compress") appMode = value;
                    else return UsageError("--mode は merge / compress です。");
                    i++;
                    break;
                case "--audio-copy":
                    compress.AudioMode = CompressAudioMode.Copy;
                    break;
                case "--two-pass":
                    compress.TwoPass = true;
                    break;
                case "--keep-if-larger":
                    compress.SkipIfLarger = true;
                    break;
                case "--allow-larger":
                    compress.SkipIfLarger = false;
                    break;
                case "--original":
                    value = NextValue(i, arg);
                    if (value is "keep") compress.Original = OriginalHandling.Keep;
                    else if (value is "move") compress.Original = OriginalHandling.MoveToSource;
                    else return UsageError("--original は keep / move です。");
                    i++;
                    break;
                case "--max-bitrate":
                    value = NextValue(i, arg);
                    string maxText = (value ?? "").TrimEnd('k', 'K');
                    if (!int.TryParse(maxText, out int maxKbps) || maxKbps <= 0)
                        return UsageError("--max-bitrate は正の整数 kbps です。");
                    options.MaxBitrateKbps = maxKbps;
                    i++;
                    break;
                case "--tune":
                    value = NextValue(i, arg);
                    if (value is "none") compress.Tune = "";
                    else if (value is "film" or "animation" or "grain" or "stillimage")
                        compress.Tune = value;
                    else return UsageError(
                        "--tune は none / film / animation / grain / stillimage です。");
                    i++;
                    break;
                default:
                    return UsageError($"不明な引数です: {arg}");
            }
        }

        if (targets.Count == 0)
            return UsageError("--target <フォルダ> が必要です。");
        foreach (string target in targets)
        {
            if (!Directory.Exists(target))
                return UsageError($"対象フォルダが見つかりません: {target}");
        }
        bool compressMode = appMode == "compress";
        if (compressMode)
        {
            if (prefixArg is not null) compress.Prefix = prefixArg;
            if (suffixArg is not null) compress.Suffix = suffixArg;
            if (templateArg is not null) compress.Template = templateArg;
            if (outputDirArg is not null) compress.OutputDir = outputDirArg;
            if (outputModeArg is not null)
            {
                compress.OutputMode = outputModeArg switch
                {
                    "subfolder" => CompressOutputMode.Subfolder,
                    "flat" => CompressOutputMode.Flat,
                    "structure" => CompressOutputMode.Structure,
                    _ => CompressOutputMode.Subfolder,
                };
                if (outputModeArg == "same")
                    return UsageError("圧縮モードの --output-mode は subfolder / flat / structure です。");
            }
            else if (outputDirArg is not null)
            {
                compress.OutputMode = CompressOutputMode.Flat;
            }
            if (compress.OutputMode != CompressOutputMode.Subfolder
                && string.IsNullOrWhiteSpace(compress.OutputDir))
                return UsageError("--output-mode flat/structure には --output-dir が必要です。");
        }
        else
        {
            if (prefixArg is not null) options.Naming.Prefix = prefixArg;
            if (suffixArg is not null) options.Naming.Suffix = suffixArg;
            if (templateArg is not null) options.Naming.Template = templateArg;
            if (outputDirArg is not null) options.OutputDir = outputDirArg;
            if (outputModeArg is not null)
            {
                if (outputModeArg == "subfolder")
                    return UsageError("結合モードの --output-mode は same / flat / structure です。");
                options.OutputMode = outputModeArg switch
                {
                    "flat" => OutputDestinationMode.Flat,
                    "structure" => OutputDestinationMode.Structure,
                    _ => OutputDestinationMode.SameFolder,
                };
            }
            else if (outputDirArg is not null)
            {
                options.OutputMode = OutputDestinationMode.Flat;
            }
            if (options.OutputMode != OutputDestinationMode.SameFolder
                && string.IsNullOrWhiteSpace(options.OutputDir))
                return UsageError("--output-mode flat/structure には --output-dir が必要です。");
        }

        if (!MergeEngine.FfmpegAvailable())
        {
            Console.Error.WriteLine(
                "ffmpeg / ffprobe が PATH に見つかりません。" +
                "PowerShell で winget install Gyan.FFmpeg を実行してください。");
            return 2;
        }

        options.Normalize();
        using var cts = new CancellationTokenSource();
        bool cancelRequested = false;
        Console.CancelKeyPress += (_, e) =>
        {
            if (cancelRequested)
            {
                // 2回目の Ctrl+C は即時終了を許可する
                e.Cancel = false;
                return;
            }
            cancelRequested = true;
            e.Cancel = true;
            Console.WriteLine("停止しています。部分ファイルを片付けます…");
            cts.Cancel();
        };

        var engine = new MergeEngine();

        string lastFolder = "";
        int lastPercent = -1;
        void OnProgress(ProgressInfo progress)
        {
            int percent = (int)progress.FolderPercent;
            if (progress.FolderLabel == lastFolder && percent == lastPercent)
                return;
            lastFolder = progress.FolderLabel;
            lastPercent = percent;
            string speed = progress.Speed > 0 ? $"{progress.Speed:N2}x" : "--";
            Console.WriteLine(
                $"[{progress.FolderIndex}/{progress.FolderTotal}] {progress.FolderLabel}: " +
                $"{percent}% 経過 {Format.Duration(progress.Elapsed.TotalSeconds)} " +
                $"残り {Format.Duration(progress.Eta)} 速度 {speed} " +
                $"出力 {Format.MB(progress.OutputBytes)}");
        }

        if (compressMode)
        {
            compress.Normalize();
            List<CompressPlan> compressPlans;
            try
            {
                compressPlans = await engine.ScanCompressAsync(
                    targets, options, compress, Console.WriteLine, cts.Token);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("スキャンを停止しました。");
                return 1;
            }
            Console.WriteLine($"圧縮計画（{compressPlans.Count} ファイル）:");
            foreach (CompressPlan plan in compressPlans)
            {
                double estimate = MergeEngine.EstimateCompressBytes(plan, options, compress);
                Console.WriteLine(
                    $"  [{plan.BatchIndex}] {plan.DisplayName}: {plan.SizeText} " +
                    $"{plan.DurationText} {plan.ResolutionText} " +
                    $"→ {plan.OutputFileName}（見積もり {Format.MB(estimate)}）[{plan.Status}]");
            }
            int compressable = compressPlans.Count(pl => pl.CanProcess && pl.Include);
            if (scanOnly)
            {
                Console.WriteLine(
                    $"スキャンのみ: 処理可能 {compressable} ファイル、" +
                    $"スキップ {compressPlans.Count - compressable} ファイル。");
                return 0;
            }
            if (compressable == 0)
            {
                Console.WriteLine("処理するファイルがありません。");
                return 0;
            }
            MergeEngine.RunSummary compressSummary = await engine.RunCompressAsync(
                compressPlans, options, compress, pilot,
                Console.WriteLine, OnProgress, cts.Token);
            if (compressSummary.GuardStopped)
            {
                Console.WriteLine(
                    $"サイズガードで停止: 完了 {compressSummary.Done}、失敗 {compressSummary.Failed}。" +
                    "元ファイルはそのままです。");
                return 1;
            }
            if (compressSummary.Cancelled)
            {
                Console.WriteLine(
                    $"停止しました: 完了 {compressSummary.Done}。部分ファイルは削除済みで、" +
                    "元ファイルはそのままです。");
                return 1;
            }
            Console.WriteLine(
                $"完了: {compressSummary.Done} ファイル圧縮、{compressSummary.Failed} ファイル失敗。");
            return compressSummary.Failed > 0 ? 1 : 0;
        }

        List<FolderPlan> plans;
        try
        {
            plans = await engine.ScanAsync(
                targets, options, Console.WriteLine, cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("スキャンを停止しました。");
            return 1;
        }

        PrintPlan(plans, options);

        int processable = plans.Count(p => p.CanProcess && p.Include);
        if (scanOnly)
        {
            Console.WriteLine(
                $"スキャンのみ: 処理可能 {processable} フォルダ、" +
                $"スキップ {plans.Count - processable} フォルダ。");
            return 0;
        }
        if (processable == 0)
        {
            Console.WriteLine("処理するフォルダがありません。");
            return 0;
        }

        MergeEngine.RunSummary summary = await engine.RunAsync(
            plans, options, pilot, Console.WriteLine, OnProgress, cts.Token);

        if (summary.GuardStopped)
        {
            Console.WriteLine(
                $"サイズガードで停止: 完了 {summary.Done}、失敗 {summary.Failed}。" +
                "元ファイルはそのままです。");
            return 1;
        }
        if (summary.Cancelled)
        {
            Console.WriteLine(
                $"停止しました: 完了 {summary.Done}。部分ファイルは削除済みで、" +
                "元ファイルはそのままです。");
            return 1;
        }
        Console.WriteLine(
            $"完了: {summary.Done} フォルダ結合、{summary.Failed} フォルダ失敗／スキップ。");
        return summary.Failed > 0 ? 1 : 0;
    }

    private static void PrintPlan(List<FolderPlan> plans, MergeOptions options)
    {
        Console.WriteLine($"計画（{plans.Count} フォルダ）:");
        foreach (FolderPlan plan in plans)
        {
            string method = !plan.CanProcess
                ? "-"
                : MergeEngine.CopyAllowed(plan, options, out string reason)
                    ? "ストリームコピー"
                    : $"再エンコード（{reason}）";
            Console.WriteLine(
                $"  [{plan.BatchIndex}] {plan.DisplayName}: {plan.FileCount} 本 " +
                $"{plan.SizeText} {plan.DurationText} {method} " +
                $"→ {plan.OutputFileName} [{plan.Status}]");
        }

        var targets = plans.Where(p => p.CanProcess && p.Include).ToList();
        if (targets.Count > 0)
        {
            double totalDuration = targets.Sum(p => p.TotalDuration);
            double low = targets.Sum(p => MergeEngine.EstimateOutputBytes(p, options).Low);
            double high = targets.Sum(p => MergeEngine.EstimateOutputBytes(p, options).High);
            double seconds = targets.Sum(p => MergeEngine.EstimateSeconds(p, options));
            Console.WriteLine(
                $"見積もり: 合計時間 {Format.Duration(totalDuration)}、" +
                $"出力 {Format.MB(low)}〜{Format.MB(high)}、" +
                $"処理時間 約{Format.Duration(seconds)}（粗い目安）");
        }
    }

    private static int UsageError(string message)
    {
        Console.Error.WriteLine(message);
        Console.Error.WriteLine("使い方: VideoMerger.Cli --help");
        return 2;
    }

    private static void PrintHelp()
    {
        Console.WriteLine($$"""
            VideoMerger.Cli {{AppVersion.Current}} - フォルダごとの動画結合（ffmpeg 使用）

            使い方:
              VideoMerger.Cli --target <フォルダ> [オプション]

            必須:
              --target <dir>        対象フォルダ（複数回指定で複数ルート）

            基本:
              --mode merge|compress 結合／圧縮（既定 merge）
              --encoder nvenc|x264  エンコーダー（既定 nvenc、失敗時は CPU へ自動切替）
              --pilot               1フォルダだけ試す
              --scan-only           スキャンと計画表示のみ（結合・移動なし）
              --recursive           孫フォルダまで再帰的に探す（深さ2）
              --depth 1|2           探索の深さ
              --help                このヘルプ
              --version             バージョン表示

            出力名:
              --name-mode folder|first|folder-first
                                    folder=フォルダ名（既定）
                                    first=先頭動画名（拡張子なし）
                                    folder-first=フォルダ名+区切り+先頭動画名
              --separator <文字列>  folder-first の区切り（既定 " - "）
              --prefix <文字列>     接頭辞
              --suffix <文字列>     接尾辞
              --template <文字列>   テンプレート（指定時は上記より優先）
                                    {{OutputNaming.TokenHelp}}

            出力先:
              --output-dir <dir>    出力先フォルダ（指定時は既定で flat）
              --output-mode same|flat|structure
                                    same=元のフォルダ（既定）
                                    flat=出力先直下
                                    structure=出力先/フォルダ名/出力名.mp4

            エンコード:
              --codec h264|hevc|av1
                                    映像コーデック（既定 h264。
                                    AV1+NVENC は libsvtav1 に自動切替）
              --quality 16-32       品質 CQ/CRF（既定 21、小さいほど高画質）
              --preset fast|balanced|quality
                                    速度プリセット（既定 balanced）
              --max-height original|1080|720
                                    解像度上限（縮小のみ）
              --fps-cap original|30|60
                                    fps 上限（original は最大60）
              --no-bitrate-cap      ビットレート上限を付けない（ガードは有効）
              --chapters / --no-chapters
                                    チャプター付与（既定あり）
              --audio-codec aac|opus|copy
                                    copy は圧縮時のみ（既定 copy）
              --audio-bitrate 96|128|160|192
              --loudnorm            音量正規化（再エンコード時のみ）
              --max-bitrate <kbps>  映像ビットレート上限を明示指定

            圧縮モード（--mode compress）:
              対象フォルダ内の動画を1本ずつ圧縮します。--recursive でサブフォルダも対象。
              --output-mode subfolder|flat|structure
                                    subfolder=compressed サブフォルダ（既定）
                                    flat/structure は --output-dir 必須
              --prefix / --suffix / --template
                                    出力名（既定は元の名前。
                                    テンプレート: {name} {folder} {date} {index}）
              --audio-copy          音声コピー（既定）
              --two-pass            2パス（CPU x264/x265。NVENC は multipass fullres）
              --tune none|film|animation|grain|stillimage
                                    x264 tune
              --keep-if-larger      結果が元以上なら破棄してスキップ（既定）
              --allow-larger        元以上でも出力する
              --original keep|move  元ファイル保持（既定）／source へ移動

            終了コード: 0=成功、1=失敗／キャンセル、2=使い方の誤り・ffmpeg なし
            Ctrl+C で安全に停止します（部分ファイル削除、元ファイルはそのまま）。
            """);
    }
}
