using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Media;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace VideoMerger;

public partial class MainWindow : Window
{
    private readonly MergeEngine _engine = new();
    private readonly ObservableCollection<FolderPlan> _plans = new();
    private readonly ObservableCollection<CompressPlan> _compressPlans = new();
    private readonly PauseGate _pauseGate = new();
    private CancellationTokenSource? _cts;
    private bool _running;
    private bool _closeAfterCancel;
    private bool _loading = true;
    private string _lastError = "";

    private static string SettingsPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VideoMerger", "settings.json");

    private static string PresetsDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "VideoMerger", "presets");

    private bool CompressMode => ModeTabs.SelectedIndex == 1;
    private bool English => LanguageComboBox.SelectedIndex == 1;

    public MainWindow()
    {
        InitializeComponent();
        FolderGrid.ItemsSource = _plans;
        CompressGrid.ItemsSource = _compressPlans;
        LoadSettings();
        RefreshPresetList();
        _loading = false;
        UpdatePreview();
        UpdateEstimateLabel();
        UpdateSummaryButton();
        UpdateEmptyLabel();

        if (!MergeEngine.FfmpegAvailable())
        {
            Log("ffmpeg / ffprobe が PATH に見つかりません。" +
                "PowerShell で winget install Gyan.FFmpeg を実行してから、" +
                "アプリを再起動してください。");
        }
        else
        {
            Log($"VideoMerger {AppVersion.Current}。" +
                "対象フォルダを指定して「スキャン」を押してください。" +
                "スキャンだけでは結合・圧縮・移動は行いません。");
        }

        if (AutoUpdateCheckBox.IsChecked == true)
            _ = CheckForUpdateAsync(silent: true);
    }

    // ---------- 設定 ----------

    private void LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsPath)) return;
            var settings = JsonSerializer.Deserialize<AppSettings>(
                File.ReadAllText(SettingsPath));
            if (settings is null) return;
            ApplySettingsToControls(settings);
        }
        catch
        {
            // 設定が壊れていても既定値で起動する
        }
    }

    private void ApplySettingsToControls(AppSettings s)
    {
        _loading = true;
        TargetTextBox.Text = s.TargetFolder;
        PilotCheckBox.IsChecked = s.Pilot;
        ModeTabs.SelectedIndex = s.Mode == "compress" ? 1 : 0;

        MergeOptions o = s.ToMergeOptions();
        EncoderComboBox.SelectedIndex = o.Encoder == EncoderKind.X264 ? 1 : 0;
        CodecComboBox.SelectedIndex = o.Codec switch
        {
            VideoCodecKind.Hevc => 1,
            VideoCodecKind.Av1 => 2,
            _ => 0,
        };
        QualitySlider.Value = o.Quality;
        QualityValueLabel.Text = o.Quality.ToString();
        PresetComboBox.SelectedIndex = o.Preset switch
        {
            SpeedPreset.Fast => 0,
            SpeedPreset.Quality => 2,
            _ => 1,
        };
        ResolutionComboBox.SelectedIndex = o.MaxHeight switch
        {
            1080 => 1,
            720 => 2,
            _ => 0,
        };
        FpsComboBox.SelectedIndex = o.FpsCap switch
        {
            30 => 1,
            60 => 2,
            _ => 0,
        };
        BitrateCapCheckBox.IsChecked = o.BitrateCap;
        MaxBitrateTextBox.Text = o.MaxBitrateKbps > 0
            ? o.MaxBitrateKbps.ToString() : "";
        ChaptersCheckBox.IsChecked = o.Chapters;
        LoudnormCheckBox.IsChecked = o.Loudnorm;
        RecursiveCheckBox.IsChecked = o.Recursive;
        DepthComboBox.SelectedIndex = o.ScanDepth >= 2 ? 1 : 0;

        NameModeComboBox.SelectedIndex = o.Naming.Mode switch
        {
            OutputNameMode.First => 1,
            OutputNameMode.FolderFirst => 2,
            _ => 0,
        };
        SeparatorTextBox.Text = o.Naming.Separator;
        PrefixTextBox.Text = o.Naming.Prefix;
        SuffixTextBox.Text = o.Naming.Suffix;
        TemplateTextBox.Text = o.Naming.Template;
        OutputModeComboBox.SelectedIndex = o.OutputMode switch
        {
            OutputDestinationMode.Flat => 1,
            OutputDestinationMode.Structure => 2,
            _ => 0,
        };
        OutputDirTextBox.Text = o.OutputDir;

        CompressOptions c = s.ToCompressOptions();
        CPrefixTextBox.Text = c.Prefix;
        CSuffixTextBox.Text = c.Suffix;
        CTemplateTextBox.Text = c.Template;
        COutputModeComboBox.SelectedIndex = c.OutputMode switch
        {
            CompressOutputMode.Flat => 1,
            CompressOutputMode.Structure => 2,
            _ => 0,
        };
        COutputDirTextBox.Text = c.OutputDir;
        OriginalComboBox.SelectedIndex =
            c.Original == OriginalHandling.MoveToSource ? 1 : 0;
        SkipLargerCheckBox.IsChecked = c.SkipIfLarger;
        TwoPassCheckBox.IsChecked = c.TwoPass;
        TuneComboBox.SelectedIndex = c.Tune switch
        {
            "film" => 1,
            "animation" => 2,
            "grain" => 3,
            "stillimage" => 4,
            _ => 0,
        };
        AudioComboBox.SelectedIndex = c.AudioMode switch
        {
            CompressAudioMode.Copy => 0,
            CompressAudioMode.Opus => 2,
            _ => 1,
        };
        if (AudioComboBox.SelectedIndex != 0
            && o.AudioCodec == AudioCodecKind.Opus)
            AudioComboBox.SelectedIndex = 2;
        AudioBitrateComboBox.SelectedIndex = o.AudioBitrateKbps switch
        {
            96 => 0,
            128 => 1,
            192 => 3,
            _ => 2,
        };

        DarkCheckBox.IsChecked = s.DarkMode;
        ApplyTheme(s.DarkMode);
        LanguageComboBox.SelectedIndex = s.Language == "en" ? 1 : 0;
        ApplyLanguage();
        SoundCheckBox.IsChecked = s.CompletionSound;
        AutoUpdateCheckBox.IsChecked = s.AutoUpdateCheck;
        _loading = false;
        UpdatePreview();
    }

    private AppSettings CollectSettings()
    {
        var settings = new AppSettings
        {
            TargetFolder = TargetTextBox.Text.Trim(),
            Pilot = PilotCheckBox.IsChecked == true,
            Mode = CompressMode ? "compress" : "merge",
            DarkMode = DarkCheckBox.IsChecked == true,
            Language = English ? "en" : "ja",
            CompletionSound = SoundCheckBox.IsChecked == true,
            AutoUpdateCheck = AutoUpdateCheckBox.IsChecked == true,
        };
        settings.SetMergeOptions(ReadOptions());
        settings.SetCompressOptions(ReadCompressOptions());
        return settings;
    }

    private void SaveSettings()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
            File.WriteAllText(SettingsPath,
                JsonSerializer.Serialize(CollectSettings(),
                    new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 保存できなくても処理は続ける
        }
    }

    private MergeOptions ReadOptions()
    {
        var options = new MergeOptions
        {
            Encoder = EncoderComboBox.SelectedIndex == 1
                ? EncoderKind.X264 : EncoderKind.Nvenc,
            Codec = CodecComboBox.SelectedIndex switch
            {
                1 => VideoCodecKind.Hevc,
                2 => VideoCodecKind.Av1,
                _ => VideoCodecKind.H264,
            },
            Quality = (int)Math.Round(QualitySlider.Value),
            Preset = PresetComboBox.SelectedIndex switch
            {
                0 => SpeedPreset.Fast,
                2 => SpeedPreset.Quality,
                _ => SpeedPreset.Balanced,
            },
            MaxHeight = ResolutionComboBox.SelectedIndex switch
            {
                1 => 1080,
                2 => 720,
                _ => 0,
            },
            FpsCap = FpsComboBox.SelectedIndex switch
            {
                1 => 30,
                2 => 60,
                _ => 0,
            },
            BitrateCap = BitrateCapCheckBox.IsChecked == true,
            MaxBitrateKbps = int.TryParse(MaxBitrateTextBox.Text.Trim(), out int kbps)
                && kbps > 0 ? kbps : 0,
            Chapters = ChaptersCheckBox.IsChecked == true,
            AudioCodec = AudioComboBox.SelectedIndex == 2
                ? AudioCodecKind.Opus : AudioCodecKind.Aac,
            AudioBitrateKbps = AudioBitrateComboBox.SelectedIndex switch
            {
                0 => 96,
                1 => 128,
                3 => 192,
                _ => 160,
            },
            Loudnorm = LoudnormCheckBox.IsChecked == true,
            Naming = new NamingOptions
            {
                Mode = NameModeComboBox.SelectedIndex switch
                {
                    1 => OutputNameMode.First,
                    2 => OutputNameMode.FolderFirst,
                    _ => OutputNameMode.Folder,
                },
                Separator = SeparatorTextBox.Text,
                Prefix = PrefixTextBox.Text,
                Suffix = SuffixTextBox.Text,
                Template = TemplateTextBox.Text,
            },
            OutputMode = OutputModeComboBox.SelectedIndex switch
            {
                1 => OutputDestinationMode.Flat,
                2 => OutputDestinationMode.Structure,
                _ => OutputDestinationMode.SameFolder,
            },
            OutputDir = OutputDirTextBox.Text.Trim(),
            Recursive = RecursiveCheckBox.IsChecked == true,
            ScanDepth = DepthComboBox.SelectedIndex == 1 ? 2 : 1,
        };
        options.Normalize();
        return options;
    }

    private CompressOptions ReadCompressOptions()
    {
        var options = new CompressOptions
        {
            OutputMode = COutputModeComboBox.SelectedIndex switch
            {
                1 => CompressOutputMode.Flat,
                2 => CompressOutputMode.Structure,
                _ => CompressOutputMode.Subfolder,
            },
            OutputDir = COutputDirTextBox.Text.Trim(),
            Prefix = CPrefixTextBox.Text,
            Suffix = CSuffixTextBox.Text,
            Template = CTemplateTextBox.Text,
            AudioMode = AudioComboBox.SelectedIndex switch
            {
                0 => CompressAudioMode.Copy,
                2 => CompressAudioMode.Opus,
                _ => CompressAudioMode.Aac,
            },
            TwoPass = TwoPassCheckBox.IsChecked == true,
            Tune = TuneComboBox.SelectedIndex switch
            {
                1 => "film",
                2 => "animation",
                3 => "grain",
                4 => "stillimage",
                _ => "",
            },
            SkipIfLarger = SkipLargerCheckBox.IsChecked == true,
            Original = OriginalComboBox.SelectedIndex == 1
                ? OriginalHandling.MoveToSource
                : OriginalHandling.Keep,
        };
        options.Normalize();
        return options;
    }

    // ---------- オプション変更 ----------

    private void OptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        QualityValueLabel.Text = ((int)Math.Round(QualitySlider.Value)).ToString();
        UpdateSummaryButton();
        UpdatePreview();
        RecomputePlans();
        UpdateEstimateLabel();
    }

    private void RecomputePlans()
    {
        MergeOptions options = ReadOptions();
        foreach (FolderPlan plan in _plans)
            plan.ApplyOutputSettings(options);
        MergeEngine.MarkDuplicateOutputs(_plans.ToList());

        CompressOptions compress = ReadCompressOptions();
        foreach (CompressPlan plan in _compressPlans)
        {
            plan.ApplyOutputSettings(compress);
            double estimate = MergeEngine.EstimateCompressBytes(plan, options, compress);
            plan.EstimateText = estimate > 0 ? Format.MB(estimate) : "-";
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CompressPlan plan in _compressPlans)
        {
            if (plan.CanProcess && !seen.Add(plan.OutputPath))
                plan.BlockAsDuplicateOutput();
        }
    }

    private void UpdatePreview()
    {
        MergeOptions options = ReadOptions();
        FolderPlan? sample = _plans.FirstOrDefault(p => p.CanProcess);
        string preview = sample is not null
            ? OutputNaming.ComputeFileName(options.Naming, sample.FolderName,
                sample.FirstVideoName, sample.NamingCount, sample.BatchIndex)
            : OutputNaming.ComputeFileName(options.Naming, "フォルダ名",
                "先頭動画", 3, 1);
        PreviewLabel.Text = (English ? "Preview: " : "出力名プレビュー: ")
            + preview + (sample is null ? (English ? " (sample)" : "（サンプル）") : "");

        CompressOptions compress = ReadCompressOptions();
        CompressPlan? cSample = _compressPlans.FirstOrDefault(p => p.CanProcess);
        string cPreview = cSample is not null
            ? compress.ComputeFileName(
                Path.GetFileNameWithoutExtension(cSample.FileName),
                cSample.FolderName, cSample.BatchIndex)
            : compress.ComputeFileName("元の名前", "フォルダ名", 1);
        CPreviewLabel.Text = (English ? "Preview: " : "出力名プレビュー: ")
            + cPreview + (cSample is null ? (English ? " (sample)" : "（サンプル）") : "");
    }

    private void UpdateEstimateLabel()
    {
        UpdateEmptyLabel();
        MergeOptions options = ReadOptions();
        if (CompressMode)
        {
            var targets = _compressPlans.Where(p => p.CanProcess && p.Include).ToList();
            if (targets.Count == 0)
            {
                EstimateLabel.Text = "";
                return;
            }
            double totalDuration = targets.Sum(p => p.Duration);
            double estimate = targets.Sum(p =>
                MergeEngine.EstimateCompressBytes(p, options, ReadCompressOptions()));
            EstimateLabel.Text =
                $"見積もり: {targets.Count} 件、合計 {Format.Duration(totalDuration)}、" +
                $"{Format.MB(targets.Sum(p => (double)p.SourceBytes))} → 約{Format.MB(estimate)}" +
                FreeSpaceText(targets[0].OutputDirectory);
        }
        else
        {
            var targets = _plans.Where(p => p.CanProcess && p.Include).ToList();
            if (targets.Count == 0)
            {
                EstimateLabel.Text = "";
                return;
            }
            double totalDuration = targets.Sum(p => p.TotalDuration);
            double low = targets.Sum(p => MergeEngine.EstimateOutputBytes(p, options).Low);
            double high = targets.Sum(p => MergeEngine.EstimateOutputBytes(p, options).High);
            double seconds = targets.Sum(p => MergeEngine.EstimateSeconds(p, options));
            EstimateLabel.Text =
                $"見積もり: {targets.Count} フォルダ、合計 {Format.Duration(totalDuration)}、" +
                $"出力 {Format.MB(low)}〜{Format.MB(high)}、処理 約{Format.Duration(seconds)}" +
                FreeSpaceText(targets[0].OutputDirectory);
        }
    }

    private static string FreeSpaceText(string directory)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(directory));
            if (string.IsNullOrEmpty(root)) return "";
            var drive = new DriveInfo(root);
            return $"、出力先空き {drive.AvailableFreeSpace / (1024.0 * 1024 * 1024):N1} GB";
        }
        catch
        {
            return "";
        }
    }

    private void ModeTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // セグメント表示を設定値・ドロップ等からの切替にも追従させる
        MergeModeButton.IsChecked = ModeTabs.SelectedIndex != 1;
        CompressModeButton.IsChecked = ModeTabs.SelectedIndex == 1;
        if (_loading) return;
        UpdatePreview();
        UpdateEstimateLabel();
    }

    // ---------- v0.3.0 カードUI ----------

    private void MergeModeButton_Checked(object sender, RoutedEventArgs e)
    {
        if (ModeTabs is not null) ModeTabs.SelectedIndex = 0;
    }

    private void CompressModeButton_Checked(object sender, RoutedEventArgs e)
    {
        if (ModeTabs is not null) ModeTabs.SelectedIndex = 1;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        bool open = SettingsDrawer.Visibility != Visibility.Visible;
        SettingsDrawer.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        SettingsToggle.IsChecked = open;
    }

    private void SettingsCloseButton_Click(object sender, RoutedEventArgs e)
    {
        SettingsDrawer.Visibility = Visibility.Collapsed;
        SettingsToggle.IsChecked = false;
    }

    private void LogToggle_Click(object sender, RoutedEventArgs e)
    {
        LogPanel.Visibility = LogToggle.IsChecked == true
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSummaryButton()
    {
        string encoder = EncoderComboBox.SelectedIndex == 1 ? "CPU" : "NVENC";
        string codec = CodecComboBox.SelectedIndex switch
        {
            1 => "HEVC",
            2 => "AV1",
            _ => "H.264",
        };
        int quality = (int)Math.Round(QualitySlider.Value);
        SummaryButton.Content = $"{encoder} ・ {codec} ・ CQ{quality}";
    }

    private void UpdateEmptyLabel()
    {
        int count = CompressMode ? _compressPlans.Count : _plans.Count;
        EmptyLabel.Visibility = count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---------- フォルダ指定 ----------

    private List<string> TargetRoots() => TargetTextBox.Text
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToList();

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = English ? "Select target folder" : "対象フォルダを選択",
            Multiselect = false,
        };
        List<string> roots = TargetRoots();
        if (roots.Count > 0 && Directory.Exists(roots[^1]))
            dialog.InitialDirectory = roots[^1];
        if (dialog.ShowDialog(this) == true)
        {
            // 既存の指定があれば ; で追加する（複数ルート）
            TargetTextBox.Text = TargetTextBox.Text.Trim().Length == 0
                ? dialog.FolderName
                : TargetTextBox.Text.Trim().TrimEnd(';') + ";" + dialog.FolderName;
        }
    }

    private void OutputBrowseButton_Click(object sender, RoutedEventArgs e) =>
        PickFolderInto(OutputDirTextBox);

    private void COutputBrowseButton_Click(object sender, RoutedEventArgs e) =>
        PickFolderInto(COutputDirTextBox);

    private void PickFolderInto(TextBox box)
    {
        var dialog = new OpenFolderDialog
        {
            Title = English ? "Select output folder" : "出力先フォルダを選択",
            Multiselect = false,
        };
        if (Directory.Exists(box.Text.Trim()))
            dialog.InitialDirectory = box.Text.Trim();
        if (dialog.ShowDialog(this) == true)
            box.Text = dialog.FolderName;
    }

    private void Window_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_running) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths
            || paths.Length == 0)
            return;

        var folders = paths.Where(Directory.Exists).ToList();
        var videoFiles = paths
            .Where(p => File.Exists(p) && MergeEngine.IsVideoFile(p))
            .ToList();

        if (folders.Count > 0)
        {
            string current = TargetTextBox.Text.Trim();
            TargetTextBox.Text = (current.Length == 0
                ? ""
                : current.TrimEnd(';') + ";") + string.Join(";", folders);
            return;
        }

        if (videoFiles.Count > 0)
        {
            // 動画ファイルのドロップはその場限りの結合単位にする
            if (!MergeEngine.FfmpegAvailable())
            {
                Log("ffmpeg / ffprobe が見つかりません。");
                return;
            }
            ModeTabs.SelectedIndex = 0;
            SetRunning(true);
            _cts = new CancellationTokenSource();
            try
            {
                MergeOptions options = ReadOptions();
                var groups = videoFiles
                    .GroupBy(f => Path.GetDirectoryName(f) ?? "")
                    .Where(g => g.Count() >= 2)
                    .ToList();
                if (groups.Count == 0)
                {
                    Log("同じフォルダの動画を2本以上ドロップしてください。");
                    return;
                }
                _plans.Clear();
                int index = 1;
                foreach (var group in groups)
                {
                    FolderPlan plan = await _engine.CreateAdhocPlanAsync(
                        group.ToList(), options, LogFromAnyThread, _cts.Token);
                    plan.BatchIndex = index++;
                    plan.ApplyOutputSettings(options);
                    _plans.Add(plan);
                }
                MergeEngine.MarkDuplicateOutputs(_plans.ToList());
                Log($"ドロップされた動画から {_plans.Count} 単位を作成しました。" +
                    "チェックを確認して「開始」を押してください。");
                UpdatePreview();
                UpdateEstimateLabel();
                _ = LoadThumbnailsAsync();
            }
            catch (OperationCanceledException)
            {
                Log("停止しました。");
            }
            catch (Exception ex)
            {
                Log($"エラーが発生しました: {ex.Message}");
            }
            finally
            {
                _cts.Dispose();
                _cts = null;
                SetRunning(false);
            }
        }
    }

    // ---------- スキャン ----------

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (!MergeEngine.FfmpegAvailable())
        {
            MessageBox.Show(this,
                "ffmpeg / ffprobe が PATH に見つかりません。\n" +
                "PowerShell で winget install Gyan.FFmpeg を実行してから、" +
                "アプリを再起動してください。",
                "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        List<string> roots = TargetRoots();
        if (roots.Count == 0 || roots.Any(r => !Directory.Exists(r)))
        {
            MessageBox.Show(this,
                English ? "Target folder not found." : "対象フォルダが見つかりません。",
                "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        SaveSettings();
        SetRunning(true);
        _cts = new CancellationTokenSource();
        try
        {
            MergeOptions options = ReadOptions();
            if (CompressMode)
            {
                Log($"圧縮スキャン中: {string.Join("; ", roots)}");
                List<CompressPlan> plans = await _engine.ScanCompressAsync(
                    roots, options, ReadCompressOptions(),
                    LogFromAnyThread, _cts.Token);
                _compressPlans.Clear();
                foreach (CompressPlan plan in plans)
                    _compressPlans.Add(plan);
                RecomputePlans();
                int processable = plans.Count(p => p.CanProcess);
                Log($"スキャン完了: 処理可能 {processable} ファイル、" +
                    $"スキップ {plans.Count - processable} ファイル。");
            }
            else
            {
                Log($"スキャン中: {string.Join("; ", roots)}");
                List<FolderPlan> plans = await _engine.ScanAsync(
                    roots, options, LogFromAnyThread, _cts.Token);
                _plans.Clear();
                foreach (FolderPlan plan in plans)
                    _plans.Add(plan);
                int processable = plans.Count(p => p.CanProcess);
                int copyCount = plans.Count(p =>
                    p.CanProcess && MergeEngine.CopyAllowed(p, options, out _));
                Log($"スキャン完了: 処理可能 {processable} フォルダ" +
                    $"（ストリームコピー {copyCount}、再エンコード {processable - copyCount}）、" +
                    $"スキップ {plans.Count - processable} フォルダ。");
            }
            UpdatePreview();
            UpdateEstimateLabel();
            _ = LoadThumbnailsAsync();
        }
        catch (OperationCanceledException)
        {
            Log("スキャンを停止しました。");
        }
        catch (Exception ex)
        {
            Log($"スキャンでエラーが発生しました: {ex.Message}");
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            SetRunning(false);
            if (_closeAfterCancel) Close();
        }
    }

    // ---------- 開始・停止 ----------

    private void StartButton_Click(object sender, RoutedEventArgs e) =>
        _ = StartRunAsync(retryOnly: false);

    private void RetryButton_Click(object sender, RoutedEventArgs e) =>
        _ = StartRunAsync(retryOnly: true);

    private async Task StartRunAsync(bool retryOnly)
    {
        if (_running) return;

        bool compressMode = CompressMode;
        int targetCount = compressMode
            ? _compressPlans.Count(p => p.CanProcess && p.Include
                && (!retryOnly || p.IsFailed))
            : _plans.Count(p => p.CanProcess && p.Include
                && (!retryOnly || p.IsFailed));
        if (targetCount == 0)
        {
            MessageBox.Show(this,
                retryOnly
                    ? "再試行する失敗件がありません。"
                    : "処理する件がありません。先にスキャンして、チェックを入れてください。",
                "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SaveSettings();
        MergeOptions options = ReadOptions();
        bool pilot = PilotCheckBox.IsChecked == true && !retryOnly;
        if (!compressMode && AudioComboBox.SelectedIndex == 0)
            Log("音声コピーは圧縮モードのみのため、結合では AAC で処理します。");

        // 失敗のみ再試行では、対象以外を一時的に外してから戻す
        List<bool>? savedMergeIncludes = null;
        List<bool>? savedCompressIncludes = null;
        if (retryOnly)
        {
            if (compressMode)
            {
                savedCompressIncludes = _compressPlans.Select(p => p.Include).ToList();
                foreach (CompressPlan p in _compressPlans)
                    p.Include = p.CanProcess && p.IsFailed;
            }
            else
            {
                savedMergeIncludes = _plans.Select(p => p.Include).ToList();
                foreach (FolderPlan p in _plans)
                    p.Include = p.CanProcess && p.IsFailed;
            }
        }

        SetRunning(true);
        OverallBar.Value = 0;
        FolderBar.Value = 0;
        _cts = new CancellationTokenSource();
        MergeEngine.RunSummary? summary = null;
        try
        {
            summary = compressMode
                ? await _engine.RunCompressAsync(
                    _compressPlans.ToList(), options, ReadCompressOptions(), pilot,
                    LogFromAnyThread, OnProgress, _cts.Token, _pauseGate)
                : await _engine.RunAsync(
                    _plans.ToList(), options, pilot,
                    LogFromAnyThread, OnProgress, _cts.Token, _pauseGate);

            if (summary.GuardStopped)
            {
                Log("サイズガードにより全体を停止しました。" +
                    "元ファイルはそのままです。対象フォルダを確認してください。");
            }
            else if (summary.Cancelled)
            {
                Log("停止しました。部分ファイルは削除済みで、元ファイルはそのままです。");
            }
            else
            {
                // 完了時はバーを100%・残り00:00で確定させる
                OverallBar.Value = 100;
                FolderBar.Value = 100;
                OverallLabel.Text = English
                    ? "Overall: 100% - remaining 00:00"
                    : "全体: 100% - 残り 00:00";
                FolderLabel.Text = English
                    ? "Current: 100% - remaining 00:00"
                    : "現在の件: 100% - 残り 00:00";
                Log($"完了: {summary.Done} 件処理、{summary.Failed} 件失敗／スキップ。");
                if (pilot && summary.Done > 0)
                    Log("パイロットが終わりました。完成ファイルの再生と長さを確認して、" +
                        "問題なければ「1件だけ試す」を外して残りを処理してください。");
                if (SoundCheckBox.IsChecked == true)
                {
                    try { SystemSounds.Asterisk.Play(); } catch { /* 鳴らなくてもよい */ }
                }
            }
        }
        catch (Exception ex)
        {
            Log($"エラーが発生しました: {ex.Message}");
        }
        finally
        {
            if (savedMergeIncludes is not null)
            {
                for (int i = 0; i < _plans.Count; i++)
                {
                    if (!_plans[i].IsCompleted)
                        _plans[i].Include = savedMergeIncludes[i] && _plans[i].CanProcess;
                }
            }
            if (savedCompressIncludes is not null)
            {
                for (int i = 0; i < _compressPlans.Count; i++)
                {
                    if (!_compressPlans[i].IsCompleted)
                        _compressPlans[i].Include =
                            savedCompressIncludes[i] && _compressPlans[i].CanProcess;
                }
            }
            _cts.Dispose();
            _cts = null;
            SetRunning(false);
            UpdateEstimateLabel();
            if (_closeAfterCancel) Close();
        }

        if (summary is { GuardStopped: false, Cancelled: false, Done: > 0 }
            && ShutdownCheckBox.IsChecked == true)
        {
            ShutdownCheckBox.IsChecked = false;
            StartShutdownCountdown();
        }
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StopButton.IsEnabled = false;
        Log("停止しています。部分ファイルを片付けるまで少し待ってください。");
    }

    private void PauseCheckBox_Changed(object sender, RoutedEventArgs e) =>
        _pauseGate.PauseAfterCurrent = PauseCheckBox.IsChecked == true;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        SaveSettings();
        if (!_running) return;
        MessageBoxResult result = MessageBox.Show(this,
            "処理中です。停止して閉じますか？\n" +
            "部分ファイルは削除され、元ファイルはそのまま残ります。",
            "VideoMerger", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        _closeAfterCancel = true;
        _cts?.Cancel();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control)
        {
            BrowseButton_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.F5)
        {
            ScanButton_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _ = StartRunAsync(retryOnly: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _running)
        {
            StopButton_Click(sender, e);
            e.Handled = true;
        }
    }

    // ---------- 並び替え・順序編集・開く／再生 ----------

    private void UpButton_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void DownButton_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int delta)
    {
        if (_running) return;
        if (CompressMode)
        {
            int index = CompressGrid.SelectedIndex;
            int next = index + delta;
            if (index < 0 || next < 0 || next >= _compressPlans.Count) return;
            _compressPlans.Move(index, next);
            for (int i = 0; i < _compressPlans.Count; i++)
                _compressPlans[i].BatchIndex = i + 1;
            CompressGrid.SelectedIndex = next;
        }
        else
        {
            int index = FolderGrid.SelectedIndex;
            int next = index + delta;
            if (index < 0 || next < 0 || next >= _plans.Count) return;
            _plans.Move(index, next);
            for (int i = 0; i < _plans.Count; i++)
                _plans[i].BatchIndex = i + 1;
            FolderGrid.SelectedIndex = next;
        }
        RecomputePlans();
        UpdatePreview();
    }

    private void OrderButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running || CompressMode) return;
        if (FolderGrid.SelectedItem is not FolderPlan plan || plan.VideoPaths.Count < 2)
        {
            MessageBox.Show(this, "結合フォルダを1つ選択してください。",
                "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var items = plan.VideoPaths
            .Select((path, i) => (Path: path, Info: plan.Infos[i]))
            .ToList();
        var listBox = new ListBox
        {
            ItemsSource = items.Select(x => Path.GetFileName(x.Path)).ToList(),
            Height = 260,
        };
        var up = new Button { Content = "上へ" };
        var down = new Button { Content = "下へ" };
        void Refresh(int selected)
        {
            listBox.ItemsSource = items.Select(x => Path.GetFileName(x.Path)).ToList();
            listBox.SelectedIndex = selected;
        }
        up.Click += (_, _) =>
        {
            int i = listBox.SelectedIndex;
            if (i <= 0) return;
            (items[i - 1], items[i]) = (items[i], items[i - 1]);
            Refresh(i - 1);
        };
        down.Click += (_, _) =>
        {
            int i = listBox.SelectedIndex;
            if (i < 0 || i >= items.Count - 1) return;
            (items[i + 1], items[i]) = (items[i], items[i + 1]);
            Refresh(i + 1);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        var ok = new Button { Content = "OK", IsDefault = true, MinWidth = 80 };
        var cancel = new Button { Content = "キャンセル", IsCancel = true, MinWidth = 80 };
        var dialogButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        dialogButtons.Children.Add(ok);
        dialogButtons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(new TextBlock
        {
            Text = $"「{plan.DisplayName}」の結合順（先頭が出力名・チャプターに影響します）",
            Margin = new Thickness(0, 0, 0, 8),
        });
        panel.Children.Add(listBox);
        panel.Children.Add(buttons);
        panel.Children.Add(dialogButtons);
        var dialog = new Window
        {
            Title = "ファイル順序",
            Content = panel,
            Width = 460,
            Height = 440,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        ok.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return;

        plan.VideoPaths = items.Select(x => x.Path).ToList();
        plan.Infos = items.Select(x => x.Info).ToList();
        plan.FirstVideoName = Path.GetFileNameWithoutExtension(plan.VideoPaths[0]);
        RecomputePlans();
        UpdatePreview();
        Log($"[{plan.DisplayName}] 結合順を変更しました（先頭: {plan.FirstVideoName}）。");
    }

    private (string? OutputPath, string? OutputDir) SelectedOutput()
    {
        if (CompressMode)
        {
            return CompressGrid.SelectedItem is CompressPlan cp
                ? (cp.OutputPath, cp.OutputDirectory)
                : (null, null);
        }
        return FolderGrid.SelectedItem is FolderPlan plan
            ? (plan.OutputPath, plan.OutputDirectory)
            : (null, null);
    }

    private void OpenOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var (_, dir) = SelectedOutput();
        OpenFolder(dir);
    }

    private void PlayOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var (path, _) = SelectedOutput();
        PlayFile(path);
    }

    private void RowOpenButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FolderPlan plan })
            OpenFolder(plan.OutputDirectory);
        else if (sender is Button { DataContext: CompressPlan cp })
            OpenFolder(cp.OutputDirectory);
    }

    private void RowPlayButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: FolderPlan plan })
            PlayFile(plan.OutputPath);
        else if (sender is Button { DataContext: CompressPlan cp })
            PlayFile(cp.OutputPath);
    }

    private void FolderGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var (_, dir) = SelectedOutput();
        OpenFolder(dir);
    }

    private void CompressGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var (_, dir) = SelectedOutput();
        OpenFolder(dir);
    }

    private void OpenFolder(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            Log("出力フォルダがまだありません。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"")
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            Log($"フォルダを開けませんでした: {ex.Message}");
        }
    }

    private void PlayFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            Log("出力ファイルがまだありません。");
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log($"再生できませんでした: {ex.Message}");
        }
    }

    // ---------- プリセット ----------

    private void RefreshPresetList()
    {
        string current = PresetNameComboBox.Text;
        PresetNameComboBox.Items.Clear();
        try
        {
            if (Directory.Exists(PresetsDir))
            {
                foreach (string file in Directory.GetFiles(PresetsDir, "*.json")
                    .OrderBy(f => f, NaturalSortComparer.Instance))
                {
                    PresetNameComboBox.Items.Add(Path.GetFileNameWithoutExtension(file));
                }
            }
        }
        catch
        {
            // 一覧が取れなくても続ける
        }
        PresetNameComboBox.Text = current;
    }

    private string PresetPath(string name) => Path.Combine(
        PresetsDir, OutputNaming.SanitizeBaseName(name, "preset") + ".json");

    private void PresetSaveButton_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetNameComboBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "プリセット名を入力してください。",
                "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Directory.CreateDirectory(PresetsDir);
            File.WriteAllText(PresetPath(name),
                JsonSerializer.Serialize(CollectSettings(),
                    new JsonSerializerOptions { WriteIndented = true }));
            RefreshPresetList();
            PresetNameComboBox.Text = name;
            Log($"プリセット「{name}」を保存しました。");
        }
        catch (Exception ex)
        {
            Log($"プリセットを保存できませんでした: {ex.Message}");
        }
    }

    private void PresetLoadButton_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetNameComboBox.Text.Trim();
        string path = PresetPath(name);
        if (!File.Exists(path))
        {
            Log($"プリセット「{name}」が見つかりません。");
            return;
        }
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
            if (settings is null) return;
            string target = TargetTextBox.Text;
            ApplySettingsToControls(settings);
            TargetTextBox.Text = target; // 対象フォルダは今の指定を保つ
            RecomputePlans();
            UpdatePreview();
            UpdateEstimateLabel();
            Log($"プリセット「{name}」を読み込みました。");
        }
        catch (Exception ex)
        {
            Log($"プリセットを読み込めませんでした: {ex.Message}");
        }
    }

    private void PresetDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        string name = PresetNameComboBox.Text.Trim();
        string path = PresetPath(name);
        if (!File.Exists(path)) return;
        if (MessageBox.Show(this, $"プリセット「{name}」を削除しますか？",
                "VideoMerger", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
            return;
        try
        {
            File.Delete(path);
            RefreshPresetList();
            PresetNameComboBox.Text = "";
            Log($"プリセット「{name}」を削除しました。");
        }
        catch (Exception ex)
        {
            Log($"プリセットを削除できませんでした: {ex.Message}");
        }
    }

    private void PresetExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "プリセットをエクスポート",
            Filter = "JSON (*.json)|*.json",
            FileName = (PresetNameComboBox.Text.Trim().Length > 0
                ? PresetNameComboBox.Text.Trim() : "preset") + ".json",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName,
                JsonSerializer.Serialize(CollectSettings(),
                    new JsonSerializerOptions { WriteIndented = true }));
            Log($"プリセットをエクスポートしました: {dialog.FileName}");
        }
        catch (Exception ex)
        {
            Log($"エクスポートできませんでした: {ex.Message}");
        }
    }

    private void PresetImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "プリセットをインポート",
            Filter = "JSON (*.json)|*.json",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(
                File.ReadAllText(dialog.FileName));
            if (settings is null) return;
            string target = TargetTextBox.Text;
            ApplySettingsToControls(settings);
            TargetTextBox.Text = target;
            RecomputePlans();
            UpdatePreview();
            UpdateEstimateLabel();
            Log($"プリセットをインポートしました: {dialog.FileName}");
        }
        catch (Exception ex)
        {
            Log($"インポートできませんでした: {ex.Message}");
        }
    }

    // ---------- ログ ----------

    private void LogExportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "ログを保存",
            Filter = "テキスト (*.txt)|*.txt",
            FileName = $"VideoMerger-log-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, LogTextBox.Text, Encoding.UTF8);
            Log($"ログを保存しました: {dialog.FileName}");
        }
        catch (Exception ex)
        {
            Log($"ログを保存できませんでした: {ex.Message}");
        }
    }

    private void CopyErrorButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastError.Length == 0)
        {
            Log("コピーするエラーがまだありません。");
            return;
        }
        try
        {
            Clipboard.SetText(_lastError);
            Log("直近のエラーをコピーしました。");
        }
        catch (Exception ex)
        {
            Log($"コピーできませんでした: {ex.Message}");
        }
    }

    // ---------- テーマ・言語 ----------

    private void DarkCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        ApplyTheme(DarkCheckBox.IsChecked == true);
        if (!_loading) SaveSettings();
    }

    private void ApplyTheme(bool dark)
    {
        void Set(string key, string hex) =>
            Resources[key] = new SolidColorBrush(
                (Color)ColorConverter.ConvertFromString(hex));
        if (dark)
        {
            Set("BgBrush", "#191D26");
            Set("SurfaceBrush", "#262B36");
            Set("SurfaceAltBrush", "#2E3442");
            Set("TextBrush", "#F2F4F8");
            Set("MutedBrush", "#A7B0BF");
            Set("BorderBrush", "#3A4152");
            Set("AccentBrush", "#2B88D8");
            Set("AccentHoverBrush", "#3B97E4");
            Set("AccentSoftBrush", "#1E3A56");
            Set("BadgeDoneBrush", "#1E3D26");
            Set("BadgeDoneTextBrush", "#8FD79B");
            Set("BadgeBusyBrush", "#1E3A56");
            Set("BadgeBusyTextBrush", "#9CCBFF");
            Set("BadgeFailBrush", "#4A2226");
            Set("BadgeFailTextBrush", "#FFB3B8");
            Set("BadgeIdleBrush", "#333A48");
            Set("BadgeIdleTextBrush", "#A7B0BF");
            Resources["HeroBrush"] = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#232936"),
                (Color)ColorConverter.ConvertFromString("#1D2A3F"),
                new Point(0, 0), new Point(1, 1));
        }
        else
        {
            Set("BgBrush", "#EDF0F7");
            Set("SurfaceBrush", "#FFFFFF");
            Set("SurfaceAltBrush", "#F5F7FC");
            Set("TextBrush", "#1B1F27");
            Set("MutedBrush", "#5B6472");
            Set("BorderBrush", "#D7DEEB");
            Set("AccentBrush", "#0F6CBD");
            Set("AccentHoverBrush", "#0E5FA6");
            Set("AccentSoftBrush", "#E3EEFA");
            Set("BadgeDoneBrush", "#DFF2E0");
            Set("BadgeDoneTextBrush", "#1E6B2E");
            Set("BadgeBusyBrush", "#DCEBFA");
            Set("BadgeBusyTextBrush", "#0B4F8A");
            Set("BadgeFailBrush", "#FBE3E3");
            Set("BadgeFailTextBrush", "#9B2226");
            Set("BadgeIdleBrush", "#ECEEF2");
            Set("BadgeIdleTextBrush", "#5B6472");
            Resources["HeroBrush"] = new LinearGradientBrush(
                (Color)ColorConverter.ConvertFromString("#F7FAFF"),
                (Color)ColorConverter.ConvertFromString("#EAF1FC"),
                new Point(0, 0), new Point(1, 1));
        }
    }

    private void LanguageComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        ApplyLanguage();
        SaveSettings();
        UpdatePreview();
    }

    private void ApplyLanguage()
    {
        bool en = English;
        TargetLabel.Text = en ? "Target folder:" : "対象フォルダ:";
        BrowseButton.Content = en ? "Select folder..." : "フォルダを選択...";
        ScanButton.Content = en ? "Rescan (F5)" : "再スキャン (F5)";
        TaglineLabel.Text = en
            ? "Drop a folder. Merge or compress, all at once."
            : "フォルダを落とすだけ。結合も圧縮も、まとめてどうぞ。";
        MergeModeButton.Content = en ? "Merge" : "結合";
        CompressModeButton.Content = en ? "Compress" : "圧縮";
        SettingsToggle.Content = en ? "Settings" : "設定";
        LogToggle.Content = en ? "Log" : "ログ";
        EmptyLabel.Text = en
            ? "Pick a target folder and press Rescan; cards will appear here."
            : "対象フォルダを選んで「再スキャン」を押すと、ここにカードが並びます。";
        HintLabel.Text = en
            ? "Drag & drop folders or video files. Multiple roots separated by ;. Scan never merges or moves files."
            : "フォルダ／動画ファイルのドラッグ＆ドロップ可。複数ルートは ; 区切り。スキャンでは結合・移動は行いません。";
        RecursiveCheckBox.Content = en ? "Recursive" : "再帰的に探す";
        DepthLabel.Text = en ? "Depth:" : "深さ:";
        PilotCheckBox.Content = en ? "Pilot (one item)" : "1件だけ試す（パイロット）";
        NameModeLabel.Text = en ? "Output name:" : "出力名:";
        OutputModeLabel.Text = en ? "Destination:" : "出力先:";
        EncoderLabel.Text = en ? "Encoder:" : "エンコーダー:";
        QualityLabel.Text = en ? "Quality:" : "品質:";
        PresetLabel.Text = en ? "Preset:" : "プリセット:";
        StartButton.Content = en ? "▶ Start" : "▶ 開始";
        StopButton.Content = en ? "Stop (Esc)" : "停止 (Esc)";
        RetryButton.Content = en ? "Retry failed" : "失敗のみ再試行";
        PauseCheckBox.Content = en ? "Pause after current" : "現在の件の後で一時停止";
        UpButton.Content = en ? "Up" : "上へ";
        DownButton.Content = en ? "Down" : "下へ";
        OrderButton.Content = en ? "File order..." : "ファイル順序...";
        OpenOutputButton.Content = en ? "Open output folder" : "出力フォルダを開く";
        PlayOutputButton.Content = en ? "Play output" : "出力を再生";
        LogExportButton.Content = en ? "Save log" : "ログ保存";
        CopyErrorButton.Content = en ? "Copy last error" : "直近のエラーをコピー";
        DarkCheckBox.Content = en ? "Dark mode" : "ダークモード";
        SoundCheckBox.Content = en ? "Completion sound" : "完了音";
        ShutdownCheckBox.Content = en
            ? "Shut down after completion (60s, cancelable)"
            : "完了後にシャットダウン（60秒・取消可）";
        AutoUpdateCheckBox.Content = en ? "Check updates on startup" : "起動時に更新確認";
        UpdateButton.Content = en ? "Check for updates" : "更新を確認";
    }

    // ---------- 更新確認 ----------

    private async void UpdateButton_Click(object sender, RoutedEventArgs e) =>
        await CheckForUpdateAsync(silent: false);

    private async Task CheckForUpdateAsync(bool silent)
    {
        const string apiUrl =
            "https://api.github.com/repos/Aoi-Avent/VideoMerger/releases/latest";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                $"VideoMerger/{AppVersion.Current}");
            string json = await http.GetStringAsync(apiUrl);
            using var doc = JsonDocument.Parse(json);
            string tag = doc.RootElement.TryGetProperty("tag_name", out JsonElement tagEl)
                ? tagEl.GetString() ?? "" : "";
            string url = doc.RootElement.TryGetProperty("html_url", out JsonElement urlEl)
                ? urlEl.GetString() ?? "" : "";
            string latestText = tag.TrimStart('v', 'V');
            if (Version.TryParse(latestText, out Version? latest)
                && Version.TryParse(AppVersion.Current, out Version? current)
                && latest > current)
            {
                Log($"新しいバージョン {tag} があります: {url}");
                MessageBoxResult result = MessageBox.Show(this,
                    $"新しいバージョン {tag} があります（現在 {AppVersion.Current}）。\n" +
                    $"{url}\n\nブラウザで開きますか？（自動ダウンロードはしません）",
                    "VideoMerger", MessageBoxButton.YesNo, MessageBoxImage.Information);
                if (result == MessageBoxResult.Yes && url.Length > 0)
                {
                    Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
                }
            }
            else if (!silent)
            {
                Log($"最新版です（現在 {AppVersion.Current}）。");
                MessageBox.Show(this, $"最新版です（現在 {AppVersion.Current}）。",
                    "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            if (!silent)
            {
                Log($"更新確認に失敗しました: {ex.Message}");
                MessageBox.Show(this, $"更新確認に失敗しました: {ex.Message}",
                    "VideoMerger", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    // ---------- シャットダウン ----------

    private void StartShutdownCountdown()
    {
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 60")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex)
        {
            Log($"シャットダウンを開始できませんでした: {ex.Message}");
            return;
        }
        Log("60秒後にシャットダウンします。ダイアログで取り消せます。");

        var label = new TextBlock
        {
            Text = "60秒後にシャットダウンします。",
            Margin = new Thickness(0, 0, 0, 12),
        };
        var cancel = new Button { Content = "シャットダウンを取り消す", MinWidth = 200 };
        var panel = new StackPanel { Margin = new Thickness(16) };
        panel.Children.Add(label);
        panel.Children.Add(cancel);
        var dialog = new Window
        {
            Title = "VideoMerger",
            Content = panel,
            Width = 380,
            Height = 170,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
        };
        int remaining = 60;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            remaining--;
            label.Text = $"{remaining}秒後にシャットダウンします。";
            if (remaining <= 0)
            {
                timer.Stop();
                dialog.Close();
            }
        };
        cancel.Click += (_, _) =>
        {
            try
            {
                Process.Start(new ProcessStartInfo("shutdown.exe", "/a")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });
                Log("シャットダウンを取り消しました。");
            }
            catch (Exception ex)
            {
                Log($"取り消しに失敗しました: {ex.Message}");
            }
            timer.Stop();
            dialog.Close();
        };
        timer.Start();
        dialog.ShowDialog();
        timer.Stop();
    }

    // ---------- サムネイル ----------

    private async Task LoadThumbnailsAsync()
    {
        var jobs = new List<(string Source, Action<string> Set)>();
        foreach (FolderPlan plan in _plans)
        {
            if (plan.VideoPaths.Count > 0 && plan.ThumbnailPath is null)
            {
                FolderPlan captured = plan;
                jobs.Add((plan.VideoPaths[0], path => captured.ThumbnailPath = path));
            }
        }
        foreach (CompressPlan plan in _compressPlans)
        {
            if (plan.ThumbnailPath is null)
            {
                CompressPlan captured = plan;
                jobs.Add((plan.FilePath, path => captured.ThumbnailPath = path));
            }
        }
        if (jobs.Count == 0) return;

        string cacheDir = Path.Combine(Path.GetTempPath(), "VideoMerger", "thumbs");
        try { Directory.CreateDirectory(cacheDir); }
        catch { return; }

        using var semaphore = new SemaphoreSlim(2);
        var tasks = jobs.Select(async job =>
        {
            await semaphore.WaitAsync();
            try
            {
                string? thumb = await MakeThumbnailAsync(job.Source, cacheDir);
                if (thumb is not null)
                    await Dispatcher.InvokeAsync(() => job.Set(thumb));
            }
            catch
            {
                // サムネイルは無くてもよい
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks);
    }

    private static async Task<string?> MakeThumbnailAsync(string source, string cacheDir)
    {
        var info = new FileInfo(source);
        if (!info.Exists) return null;
        string key = $"{source}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        string hash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24].ToLowerInvariant();
        string thumb = Path.Combine(cacheDir, hash + ".jpg");
        if (File.Exists(thumb) && new FileInfo(thumb).Length > 0)
            return thumb;

        var psi = new ProcessStartInfo("ffmpeg")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in new[]
        {
            "-hide_banner", "-loglevel", "error", "-y",
            "-ss", "1", "-i", source,
            "-frames:v", "1", "-vf", "scale=96:-2",
            thumb,
        })
        {
            psi.ArgumentList.Add(arg);
        }
        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch
        {
            return null;
        }
        Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
        Task<string> stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync();
        _ = await stdout;
        _ = await stderr;
        return File.Exists(thumb) && new FileInfo(thumb).Length > 0 ? thumb : null;
    }

    // ---------- 表示まわり ----------

    private void SetRunning(bool running)
    {
        _running = running;
        TargetPanel.IsEnabled = !running;
        ScanOptionsPanel.IsEnabled = !running;
        ModeTabs.IsEnabled = !running;
        EncodePanel.IsEnabled = !running;
        MergeNamePanel.IsEnabled = !running;
        CompressNamePanel.IsEnabled = !running;
        PresetPanel.IsEnabled = !running;
        MiscPanel.IsEnabled = !running;
        StartButton.IsEnabled = !running;
        RetryButton.IsEnabled = !running;
        UpButton.IsEnabled = !running;
        DownButton.IsEnabled = !running;
        OrderButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        // PauseCheckBox は実行中も操作できる（現在の件の後で止まる）
    }

    private void OnProgress(ProgressInfo progress)
    {
        Dispatcher.InvokeAsync(() =>
        {
            OverallBar.Value = progress.OverallPercent;
            FolderBar.Value = progress.FolderPercent;
            OverallLabel.Text =
                $"全体（{progress.FolderIndex} / {progress.FolderTotal} 件）: " +
                $"{progress.OverallPercent:N0}% - 残り {Format.Duration(progress.OverallEta)}";
            string speed = progress.Speed > 0 ? $"{progress.Speed:N2}x" : "--";
            FolderLabel.Text =
                $"現在の件「{progress.FolderLabel}」: {progress.FolderPercent:N0}% - " +
                $"経過 {Format.Duration(progress.Elapsed.TotalSeconds)} - " +
                $"残り {Format.Duration(progress.Eta)} - 速度 {speed} - " +
                $"出力 {Format.MB(progress.OutputBytes)}（ガード上限 {Format.MB(progress.GuardBytes)}）";
        });
    }

    private void LogFromAnyThread(string message) =>
        Dispatcher.InvokeAsync(() => Log(message));

    private void Log(string message)
    {
        if (message.Contains("失敗") || message.Contains("エラー")
            || message.Contains("ガード"))
        {
            _lastError = message;
        }
        LogTextBox.AppendText(message + Environment.NewLine);
        LogTextBox.ScrollToEnd();
    }
}
