using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;

namespace VideoMerger;

public enum EncoderKind
{
    Nvenc,
    X264,
}

public sealed class ProbeInfo
{
    public double Duration { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public string VideoCodec { get; init; } = "";
    public string PixFmt { get; init; } = "";
    public double Fps { get; init; }
    public int Rotation { get; init; }
    public bool HasAudio { get; init; }
    public string AudioCodec { get; init; } = "";
    public string SampleRate { get; init; } = "";
    public int Channels { get; init; }
}

public sealed class FolderPlan : INotifyPropertyChanged
{
    private bool _include;
    private string _status = "";
    private bool _canProcess;
    private string _outputFileName = "";
    private string _outputDirectory = "";
    private bool _outputBlocked;
    private string? _thumbnailPath;

    public required string FolderPath { get; init; }
    public required string FolderName { get; init; }

    /// <summary>対象ルート（マニフェストの置き場）。</summary>
    public string RootPath { get; init; } = "";

    /// <summary>ルートからの相対パス（表示とマニフェスト照合用）。</summary>
    public string RelativePath { get; init; } = "";

    public string DisplayName => RelativePath.Length > 0 ? RelativePath : FolderName;

    /// <summary>結合順の動画パス（順序編集で並び替え可能）。</summary>
    public List<string> VideoPaths { get; set; } = new();
    public List<ProbeInfo> Infos { get; set; } = new();
    public long SourceBytes { get; init; }
    public double TotalDuration { get; init; }
    public bool Compatible { get; init; }
    public string CompatReason { get; init; } = "";

    /// <summary>バッチ内のフォルダ順（1始まり、{index} トークン用）。</summary>
    public int BatchIndex { get; set; } = 1;

    /// <summary>先頭の動画名（拡張子なし、{first} トークン用）。順序編集で変わる。</summary>
    public string FirstVideoName { get; set; } = "";

    /// <summary>{count} トークン用の本数（候補の本数）。</summary>
    public int NamingCount { get; init; }

    /// <summary>
    /// 名前・出力先の問題を除いた処理可否（本数・ffprobe・マニフェスト）。
    /// 設定変更時はこれを土台に再計算する。
    /// </summary>
    public bool BaseCanProcess { get; init; }

    /// <summary>BaseCanProcess が false のときのスキップ理由。</summary>
    public string BaseStatus { get; init; } = "";

    /// <summary>
    /// スキャン時の予定出力名が旧来名以外で既に存在し、入力から除外された
    /// 場合 true。そのファイルを含め直すには再スキャンが必要。
    /// </summary>
    public bool PlannedExcludedNonLegacy { get; init; }

    /// <summary>スキャン時点の予定出力ファイル名。</summary>
    public string ScanOutputFileName { get; init; } = "";

    /// <summary>マニフェストに処理済みとして記録されている。</summary>
    public bool IsProcessedManifest { get; init; }

    /// <summary>前回の一時ファイルが残っている（未完了）。</summary>
    public bool TempPresent { get; init; }

    /// <summary>結合が完了したフォルダ（設定変更で再処理対象に戻さない）。</summary>
    public bool IsCompleted { get; set; }

    /// <summary>直近の実行で失敗した（失敗のみ再試行の対象）。</summary>
    public bool IsFailed { get; set; }

    public bool CanProcess
    {
        get => _canProcess;
        set
        {
            SetField(ref _canProcess, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MethodText)));
        }
    }

    /// <summary>予定出力ファイル名（拡張子付き）。</summary>
    public string OutputFileName
    {
        get => _outputFileName.Length > 0 ? _outputFileName : FolderName + ".mp4";
        private set => SetField(ref _outputFileName, value);
    }

    /// <summary>予定出力先フォルダ。</summary>
    public string OutputDirectory =>
        _outputDirectory.Length > 0 ? _outputDirectory : FolderPath;

    public string OutputPath => Path.Combine(OutputDirectory, OutputFileName);

    /// <summary>
    /// 一時ファイルは出力先フォルダ内に作る（同じボリューム内 rename で
    /// 最終配置するため）。名前は従来どおり .merged_tmp.mp4。
    /// </summary>
    public string TempOutputPath => Path.Combine(OutputDirectory, ".merged_tmp.mp4");
    public string ListPath => Path.Combine(FolderPath, ".merge_list.txt");
    public string ChaptersPath => TempOutputPath + ".chapters.txt";
    public double GuardBytes => SourceBytes * MergeEngine.MaxOutputRatio + 50.0 * 1024 * 1024;

    public string? ThumbnailPath
    {
        get => _thumbnailPath;
        set => SetField(ref _thumbnailPath, value);
    }

    /// <summary>
    /// 名前・出力先設定から予定出力を再計算し、衝突で処理可否・状態を更新する。
    /// スキャン時と設定変更時の両方で使う。完了済みには触らない。
    /// </summary>
    public void ApplyOutputSettings(MergeOptions options)
    {
        if (IsCompleted) return;

        string planned = OutputNaming.ComputeFileName(
            options.Naming, FolderName, FirstVideoName, NamingCount, BatchIndex);
        OutputFileName = planned;
        _outputDirectory = options.OutputMode switch
        {
            OutputDestinationMode.Flat => options.OutputDir,
            OutputDestinationMode.Structure => Path.Combine(
                options.OutputDir,
                OutputNaming.SanitizeBaseName(FolderName, "output")),
            _ => FolderPath,
        };
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OutputPath)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(OutputDirectory)));

        bool destMissing = options.OutputMode != OutputDestinationMode.SameFolder
            && string.IsNullOrWhiteSpace(options.OutputDir);
        if (destMissing)
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = "スキップ（出力先フォルダが未指定です）";
            return;
        }

        if (PlannedExcludedNonLegacy
            && options.OutputMode == OutputDestinationMode.SameFolder
            && !planned.Equals(ScanOutputFileName, StringComparison.OrdinalIgnoreCase))
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = "スキップ（名前変更後は再スキャンしてください）";
            return;
        }

        if (IsProcessedManifest)
        {
            _outputBlocked = false;
            CanProcess = false;
            Include = false;
            Status = BaseStatus;
            return;
        }

        if (File.Exists(OutputPath))
        {
            _outputBlocked = true;
            CanProcess = false;
            Include = false;
            Status = $"スキップ（出力ファイルが既にあります: {planned}）";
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
            Status = TempPresent
                ? "未完了（前回の一時ファイルあり、作り直します）"
                : "待機中";
    }

    /// <summary>他フォルダと予定出力先が重なった場合にブロックする。</summary>
    public void BlockAsDuplicateOutput()
    {
        if (IsCompleted || !CanProcess) return;
        _outputBlocked = true;
        CanProcess = false;
        Include = false;
        Status = $"スキップ（出力先が他のフォルダと重なっています: {OutputFileName}）";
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

    public int FileCount => VideoPaths.Count;
    public string SizeText => Format.MB(SourceBytes);
    public string DurationText => TotalDuration > 0 ? Format.Duration(TotalDuration) : "-";
    public string MethodText => !CanProcess
        ? "-"
        : Compatible
            ? "ストリームコピー"
            : $"再エンコード（{CompatReason}）";

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

public sealed record ProgressInfo(
    double OverallPercent,
    double FolderPercent,
    string FolderLabel,
    int FolderIndex,
    int FolderTotal,
    TimeSpan Elapsed,
    TimeSpan? Eta,
    TimeSpan? OverallEta,
    double Speed,
    long OutputBytes,
    double GuardBytes);

/// <summary>settings.json とプリセット JSON の共通形。</summary>
public class AppSettings
{
    public string TargetFolder { get; set; } = "";
    public string Encoder { get; set; } = "nvenc";
    public bool Pilot { get; set; } = true;

    // 出力ファイル名
    public string NameMode { get; set; } = "folder";
    public string NameSeparator { get; set; } = " - ";
    public string NamePrefix { get; set; } = "";
    public string NameSuffix { get; set; } = "";
    public string NameTemplate { get; set; } = "";

    // 出力先
    public string OutputMode { get; set; } = "same";
    public string OutputDir { get; set; } = "";

    // エンコード
    public string Codec { get; set; } = "h264";
    public int Quality { get; set; } = 21;
    public string Preset { get; set; } = "balanced";
    public int MaxHeight { get; set; }
    public int FpsCap { get; set; }
    public bool BitrateCap { get; set; } = true;
    public bool Chapters { get; set; } = true;
    public string AudioCodec { get; set; } = "aac";
    public int AudioBitrateKbps { get; set; } = 160;
    public bool Loudnorm { get; set; }

    // スキャン
    public bool Recursive { get; set; }
    public int ScanDepth { get; set; } = 1;

    // 圧縮モード
    public string Mode { get; set; } = "merge";
    public string CompressOutputMode { get; set; } = "subfolder";
    public string CompressOutputDir { get; set; } = "";
    public string CompressPrefix { get; set; } = "";
    public string CompressSuffix { get; set; } = "";
    public string CompressTemplate { get; set; } = "";
    public string CompressAudioMode { get; set; } = "copy";
    public bool TwoPass { get; set; }
    public string Tune { get; set; } = "";
    public bool SkipIfLarger { get; set; } = true;
    public string OriginalHandling { get; set; } = "keep";
    public int MaxBitrateKbps { get; set; }

    // 表示・その他（プリセットには含めない運用でも害はない）
    public bool DarkMode { get; set; }
    public string Language { get; set; } = "ja";
    public bool CompletionSound { get; set; } = true;
    public bool AutoUpdateCheck { get; set; }

    public MergeOptions ToMergeOptions()
    {
        var options = new MergeOptions
        {
            Encoder = Encoder == "x264" ? EncoderKind.X264 : EncoderKind.Nvenc,
            Codec = Codec?.ToLowerInvariant() switch
            {
                "hevc" => VideoCodecKind.Hevc,
                "av1" => VideoCodecKind.Av1,
                _ => VideoCodecKind.H264,
            },
            Quality = Quality,
            Preset = Preset?.ToLowerInvariant() switch
            {
                "fast" => SpeedPreset.Fast,
                "quality" => SpeedPreset.Quality,
                _ => SpeedPreset.Balanced,
            },
            MaxHeight = MaxHeight,
            FpsCap = FpsCap,
            BitrateCap = BitrateCap,
            Chapters = Chapters,
            AudioCodec = AudioCodec == "opus" ? AudioCodecKind.Opus : AudioCodecKind.Aac,
            AudioBitrateKbps = AudioBitrateKbps,
            Loudnorm = Loudnorm,
            MaxBitrateKbps = MaxBitrateKbps,
            Naming = new NamingOptions
            {
                Mode = NamingOptions.ParseMode(NameMode) ?? OutputNameMode.Folder,
                Separator = NameSeparator ?? " - ",
                Prefix = NamePrefix ?? "",
                Suffix = NameSuffix ?? "",
                Template = NameTemplate ?? "",
            },
            OutputMode = OutputMode?.ToLowerInvariant() switch
            {
                "flat" => OutputDestinationMode.Flat,
                "structure" => OutputDestinationMode.Structure,
                _ => OutputDestinationMode.SameFolder,
            },
            OutputDir = OutputDir ?? "",
            Recursive = Recursive,
            ScanDepth = ScanDepth,
        };
        options.Normalize();
        return options;
    }

    public void SetMergeOptions(MergeOptions o)
    {
        Encoder = o.Encoder == EncoderKind.X264 ? "x264" : "nvenc";
        Codec = o.Codec switch
        {
            VideoCodecKind.Hevc => "hevc",
            VideoCodecKind.Av1 => "av1",
            _ => "h264",
        };
        Quality = o.Quality;
        Preset = o.Preset switch
        {
            SpeedPreset.Fast => "fast",
            SpeedPreset.Quality => "quality",
            _ => "balanced",
        };
        MaxHeight = o.MaxHeight;
        FpsCap = o.FpsCap;
        BitrateCap = o.BitrateCap;
        Chapters = o.Chapters;
        AudioCodec = o.AudioCodec == AudioCodecKind.Opus ? "opus" : "aac";
        AudioBitrateKbps = o.AudioBitrateKbps;
        Loudnorm = o.Loudnorm;
        MaxBitrateKbps = o.MaxBitrateKbps;
        NameMode = NamingOptions.ModeToString(o.Naming.Mode);
        NameSeparator = o.Naming.Separator;
        NamePrefix = o.Naming.Prefix;
        NameSuffix = o.Naming.Suffix;
        NameTemplate = o.Naming.Template;
        OutputMode = o.OutputMode switch
        {
            OutputDestinationMode.Flat => "flat",
            OutputDestinationMode.Structure => "structure",
            _ => "same",
        };
        OutputDir = o.OutputDir;
        Recursive = o.Recursive;
        ScanDepth = o.ScanDepth;
    }
    public CompressOptions ToCompressOptions()
    {
        var options = new CompressOptions
        {
            OutputMode = CompressOutputMode?.ToLowerInvariant() switch
            {
                "flat" => VideoMerger.CompressOutputMode.Flat,
                "structure" => VideoMerger.CompressOutputMode.Structure,
                _ => VideoMerger.CompressOutputMode.Subfolder,
            },
            OutputDir = CompressOutputDir ?? "",
            Prefix = CompressPrefix ?? "",
            Suffix = CompressSuffix ?? "",
            Template = CompressTemplate ?? "",
            AudioMode = CompressAudioMode?.ToLowerInvariant() switch
            {
                "aac" => VideoMerger.CompressAudioMode.Aac,
                "opus" => VideoMerger.CompressAudioMode.Opus,
                _ => VideoMerger.CompressAudioMode.Copy,
            },
            TwoPass = TwoPass,
            Tune = Tune ?? "",
            SkipIfLarger = SkipIfLarger,
            Original = OriginalHandling == "move"
                ? VideoMerger.OriginalHandling.MoveToSource
                : VideoMerger.OriginalHandling.Keep,
        };
        options.Normalize();
        return options;
    }

    public void SetCompressOptions(CompressOptions o)
    {
        CompressOutputMode = o.OutputMode switch
        {
            VideoMerger.CompressOutputMode.Flat => "flat",
            VideoMerger.CompressOutputMode.Structure => "structure",
            _ => "subfolder",
        };
        CompressOutputDir = o.OutputDir;
        CompressPrefix = o.Prefix;
        CompressSuffix = o.Suffix;
        CompressTemplate = o.Template;
        CompressAudioMode = o.AudioMode switch
        {
            VideoMerger.CompressAudioMode.Aac => "aac",
            VideoMerger.CompressAudioMode.Opus => "opus",
            _ => "copy",
        };
        TwoPass = o.TwoPass;
        Tune = o.Tune;
        SkipIfLarger = o.SkipIfLarger;
        OriginalHandling = o.Original == VideoMerger.OriginalHandling.MoveToSource
            ? "move" : "keep";
    }
}

public static class Format
{
    public static string MB(double bytes) => $"{bytes / (1024.0 * 1024.0):N1} MB";

    public static string Duration(double seconds)
    {
        if (seconds < 0) seconds = 0;
        var t = TimeSpan.FromSeconds(Math.Round(seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";
    }

    public static string Duration(TimeSpan? span) =>
        span.HasValue ? "~" + Duration(span.Value.TotalSeconds) : "推定中";
}

/// <summary>1, 2, 10 のような自然順で文字列を比較する。</summary>
public sealed class NaturalSortComparer : IComparer<string>
{
    public static readonly NaturalSortComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;

        int ix = 0, iy = 0;
        while (ix < x.Length && iy < y.Length)
        {
            if (char.IsDigit(x[ix]) && char.IsDigit(y[iy]))
            {
                int startX = ix, startY = iy;
                while (ix < x.Length && char.IsDigit(x[ix])) ix++;
                while (iy < y.Length && char.IsDigit(y[iy])) iy++;
                string numX = x[startX..ix].TrimStart('0');
                string numY = y[startY..iy].TrimStart('0');
                if (numX.Length != numY.Length)
                    return numX.Length.CompareTo(numY.Length);
                int byNum = string.CompareOrdinal(numX, numY);
                if (byNum != 0) return byNum;
            }
            else
            {
                int byChar = char.ToUpperInvariant(x[ix]).CompareTo(char.ToUpperInvariant(y[iy]));
                if (byChar != 0) return byChar;
                ix++;
                iy++;
            }
        }
        return (x.Length - ix).CompareTo(y.Length - iy);
    }
}
