namespace VideoMerger;

public static class AppVersion
{
    public const string Current = "0.2.0";
}

public enum VideoCodecKind
{
    H264,
    Hevc,
    Av1,
}

public enum SpeedPreset
{
    Fast,
    Balanced,
    Quality,
}

public enum AudioCodecKind
{
    Aac,
    Opus,
}

/// <summary>出力先の決め方。</summary>
public enum OutputDestinationMode
{
    /// <summary>元のフォルダ内（既定、従来動作）。</summary>
    SameFolder,

    /// <summary>指定フォルダ直下にフラットに出力。</summary>
    Flat,

    /// <summary>指定フォルダ / フォルダ名 / 出力名.mp4 と1階層保つ。</summary>
    Structure,
}

/// <summary>
/// 結合処理のオプション一式。GUI / CLI / プリセットで共通。
/// 既定値は従来動作（NVENC・H.264・チャプターあり・ビットレート上限あり）。
/// </summary>
public sealed class MergeOptions
{
    public EncoderKind Encoder { get; set; } = EncoderKind.Nvenc;
    public VideoCodecKind Codec { get; set; } = VideoCodecKind.H264;

    /// <summary>品質（NVENC CQ / x264・x265・SVT-AV1 CRF）。16〜32、既定21。</summary>
    public int Quality { get; set; } = 21;

    public SpeedPreset Preset { get; set; } = SpeedPreset.Balanced;

    /// <summary>解像度上限の高さ（0=元のまま、1080、720）。縮小のみ。</summary>
    public int MaxHeight { get; set; }

    /// <summary>fps 上限（0=元のまま最大60、30、60）。</summary>
    public int FpsCap { get; set; }

    /// <summary>ソース合計ビットレートに基づく上限を付ける（既定ON）。</summary>
    public bool BitrateCap { get; set; } = true;

    /// <summary>明示的な映像ビットレート上限 kbps（0=自動計算）。</summary>
    public int MaxBitrateKbps { get; set; }

    /// <summary>元ファイル境界にチャプターを付ける（既定ON）。</summary>
    public bool Chapters { get; set; } = true;

    public AudioCodecKind AudioCodec { get; set; } = AudioCodecKind.Aac;
    public int AudioBitrateKbps { get; set; } = 160;

    /// <summary>loudnorm（再エンコード時のみ）。</summary>
    public bool Loudnorm { get; set; }

    public NamingOptions Naming { get; set; } = new();
    public OutputDestinationMode OutputMode { get; set; } = OutputDestinationMode.SameFolder;
    public string OutputDir { get; set; } = "";

    /// <summary>サブフォルダを再帰的に探すか。</summary>
    public bool Recursive { get; set; }

    /// <summary>探索の深さ（1=直下のみ、2=孫フォルダまで）。</summary>
    public int ScanDepth { get; set; } = 1;

    public MergeOptions Clone() => new()
    {
        Encoder = Encoder,
        Codec = Codec,
        Quality = Quality,
        Preset = Preset,
        MaxHeight = MaxHeight,
        FpsCap = FpsCap,
        BitrateCap = BitrateCap,
        MaxBitrateKbps = MaxBitrateKbps,
        Chapters = Chapters,
        AudioCodec = AudioCodec,
        AudioBitrateKbps = AudioBitrateKbps,
        Loudnorm = Loudnorm,
        Naming = Naming.Clone(),
        OutputMode = OutputMode,
        OutputDir = OutputDir,
        Recursive = Recursive,
        ScanDepth = ScanDepth,
    };

    /// <summary>範囲外の値を安全側に丸める。</summary>
    public void Normalize()
    {
        Quality = Math.Clamp(Quality, 16, 32);
        if (MaxHeight is not (0 or 1080 or 720)) MaxHeight = 0;
        if (FpsCap is not (0 or 30 or 60)) FpsCap = 0;
        if (AudioBitrateKbps is not (96 or 128 or 160 or 192)) AudioBitrateKbps = 160;
        ScanDepth = Math.Clamp(ScanDepth, 1, 2);
        MaxBitrateKbps = Math.Clamp(MaxBitrateKbps, 0, 200_000);
        Naming ??= new NamingOptions();
        OutputDir ??= "";
    }

    /// <summary>実効 fps 上限（元のまま指定でも 60 を上限とする）。</summary>
    public double EffectiveFpsCap => FpsCap > 0 ? FpsCap : 60.0;

    /// <summary>選択コーデックに対応する ffprobe の codec_name。</summary>
    public string ProbeCodecName => Codec switch
    {
        VideoCodecKind.Hevc => "hevc",
        VideoCodecKind.Av1 => "av1",
        _ => "h264",
    };

    public string AudioProbeCodecName => AudioCodec == AudioCodecKind.Opus ? "opus" : "aac";

    /// <summary>
    /// 実際に使うエンコーダー名。AV1 + NVENC は GTX 1650 SUPER 世代では
    /// 使えないため libsvtav1（CPU）に落とす。
    /// </summary>
    public string EffectiveVideoEncoder(EncoderKind attempt) => (attempt, Codec) switch
    {
        (EncoderKind.Nvenc, VideoCodecKind.H264) => "h264_nvenc",
        (EncoderKind.Nvenc, VideoCodecKind.Hevc) => "hevc_nvenc",
        (_, VideoCodecKind.Av1) => "libsvtav1",
        (_, VideoCodecKind.Hevc) => "libx265",
        _ => "libx264",
    };

    public bool Av1FallsBackToCpu =>
        Encoder == EncoderKind.Nvenc && Codec == VideoCodecKind.Av1;
}

/// <summary>
/// 「現在のフォルダが終わったら一時停止」の共有フラグ。
/// ffmpeg 自体は止めず、フォルダの境目で待つ。
/// </summary>
public sealed class PauseGate
{
    private volatile bool _pauseAfterCurrent;

    public bool PauseAfterCurrent
    {
        get => _pauseAfterCurrent;
        set => _pauseAfterCurrent = value;
    }

    public async Task WaitIfPausedAsync(Action<string> log, CancellationToken ct)
    {
        if (!_pauseAfterCurrent) return;
        log("一時停止中です（「現在のフォルダの後で一時停止」を外すと再開します）。");
        while (_pauseAfterCurrent)
            await Task.Delay(250, ct);
        log("再開します。");
    }
}

/// <summary>圧縮モードの出力先。</summary>
public enum CompressOutputMode
{
    /// <summary>元ファイルのフォルダ内の compressed サブフォルダ（既定）。</summary>
    Subfolder,

    /// <summary>指定フォルダ直下にフラット。</summary>
    Flat,

    /// <summary>指定フォルダ + ルートからの相対構造を保つ。</summary>
    Structure,
}

public enum CompressAudioMode
{
    Copy,
    Aac,
    Opus,
}

public enum OriginalHandling
{
    Keep,
    MoveToSource,
}

/// <summary>
/// 圧縮モード固有のオプション。エンコーダー／コーデック／品質などは
/// MergeOptions を共有する。
/// </summary>
public sealed class CompressOptions
{
    public CompressOutputMode OutputMode { get; set; } = CompressOutputMode.Subfolder;
    public string OutputDir { get; set; } = "";

    // 出力名（既定は元の名前そのまま。テンプレート指定時は接頭辞／接尾辞より優先）
    public string Prefix { get; set; } = "";
    public string Suffix { get; set; } = "";
    public string Template { get; set; } = "";

    public CompressAudioMode AudioMode { get; set; } = CompressAudioMode.Copy;

    /// <summary>2パス（CPU x264/x265。NVENC は multipass fullres）。</summary>
    public bool TwoPass { get; set; }

    /// <summary>x264 tune（"" / film / animation / grain / stillimage）。</summary>
    public string Tune { get; set; } = "";

    /// <summary>圧縮結果が元以上なら破棄してスキップ（既定ON）。</summary>
    public bool SkipIfLarger { get; set; } = true;

    public OriginalHandling Original { get; set; } = OriginalHandling.Keep;

    public CompressOptions Clone() => (CompressOptions)MemberwiseClone();

    public void Normalize()
    {
        OutputDir ??= "";
        Prefix ??= "";
        Suffix ??= "";
        Template ??= "";
        if (Tune is not ("" or "film" or "animation" or "grain" or "stillimage"))
            Tune = "";
    }

    /// <summary>
    /// 圧縮の出力ファイル名。トークン: {name} 元の名前（拡張子なし）
    /// {folder} フォルダ名 {date} yyyyMMdd {index} 連番（01,02…）。
    /// </summary>
    public string ComputeFileName(
        string fileNameWithoutExtension, string folderName, int index, DateTime? date = null)
    {
        string raw;
        if (!string.IsNullOrWhiteSpace(Template))
        {
            raw = Template
                .Replace("{name}", fileNameWithoutExtension, StringComparison.OrdinalIgnoreCase)
                .Replace("{folder}", folderName, StringComparison.OrdinalIgnoreCase)
                .Replace("{date}", (date ?? DateTime.Now).ToString(
                    "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase)
                .Replace("{index}", Math.Max(1, index).ToString(
                    "D2", System.Globalization.CultureInfo.InvariantCulture),
                    StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            raw = Prefix + fileNameWithoutExtension + Suffix;
        }
        string sanitized = OutputNaming.SanitizeBaseName(raw, fallback: "");
        if (sanitized.Length == 0)
            sanitized = OutputNaming.SanitizeBaseName(fileNameWithoutExtension, "output");
        return sanitized + ".mp4";
    }
}
