using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace VideoMerger;

/// <summary>出力ファイル名の決め方。</summary>
public enum OutputNameMode
{
    /// <summary>フォルダ名（既定、従来動作）。</summary>
    Folder,

    /// <summary>自然順で先頭の動画の名前（拡張子なし）。</summary>
    First,

    /// <summary>フォルダ名 + 区切り + 先頭の動画の名前。</summary>
    FolderFirst,
}

/// <summary>
/// 出力ファイル名の設定。Template が空でなければ Mode / Prefix / Suffix より
/// テンプレートを優先する（Separator もテンプレート内では使わない）。
/// </summary>
public sealed class NamingOptions
{
    public OutputNameMode Mode { get; set; } = OutputNameMode.Folder;
    public string Separator { get; set; } = " - ";
    public string Prefix { get; set; } = "";
    public string Suffix { get; set; } = "";
    public string Template { get; set; } = "";

    public NamingOptions Clone() => new()
    {
        Mode = Mode,
        Separator = Separator,
        Prefix = Prefix,
        Suffix = Suffix,
        Template = Template,
    };

    /// <summary>"folder" / "first" / "folder-first" を解釈する。不正なら null。</summary>
    public static OutputNameMode? ParseMode(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "folder" => OutputNameMode.Folder,
        "first" => OutputNameMode.First,
        "folder-first" => OutputNameMode.FolderFirst,
        _ => null,
    };

    public static string ModeToString(OutputNameMode mode) => mode switch
    {
        OutputNameMode.First => "first",
        OutputNameMode.FolderFirst => "folder-first",
        _ => "folder",
    };
}

/// <summary>
/// 出力ファイル名の計算とサニタイズ。GUI / CLI / エンジンで共通に使う。
/// テンプレートのトークン:
///   {folder} フォルダ名、{first} 先頭動画名（拡張子なし）、
///   {date} yyyyMMdd、{count} 動画の本数、
///   {index} バッチ内のフォルダ順（1始まり、2桁ゼロ埋め）。
/// </summary>
public static class OutputNaming
{
    /// <summary>拡張子を除くベース名の上限文字数。</summary>
    public const int MaxBaseNameLength = 180;

    public const string TokenHelp =
        "{folder}=フォルダ名 {first}=先頭動画名 {date}=日付(yyyyMMdd) " +
        "{count}=本数 {index}=連番(01,02…)";

    // Windows でファイル名に使えない文字（Linux 上でビルド／テストしても
    // 同じ結果になるよう、Path.GetInvalidFileNameChars には頼らない）。
    private static readonly HashSet<char> InvalidChars = new()
    {
        '<', '>', ':', '"', '/', '\\', '|', '?', '*',
    };

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 出力ファイル名（拡張子 .mp4 付き）を計算する。
    /// firstVideoPathOrName は先頭動画のパスでも名前でもよい（拡張子は除く）。
    /// index はバッチ内のフォルダ順（1始まり）。
    /// </summary>
    public static string ComputeFileName(
        NamingOptions options,
        string folderName,
        string? firstVideoPathOrName,
        int count,
        int index,
        DateTime? date = null) =>
        ComputeBaseName(options, folderName, firstVideoPathOrName, count, index, date) + ".mp4";

    public static string ComputeBaseName(
        NamingOptions options,
        string folderName,
        string? firstVideoPathOrName,
        int count,
        int index,
        DateTime? date = null)
    {
        string first = string.IsNullOrEmpty(firstVideoPathOrName)
            ? ""
            : Path.GetFileNameWithoutExtension(firstVideoPathOrName);

        string raw;
        if (!string.IsNullOrWhiteSpace(options.Template))
        {
            raw = ExpandTemplate(options.Template, folderName, first, count, index,
                date ?? DateTime.Now);
        }
        else
        {
            string core = options.Mode switch
            {
                OutputNameMode.First => first.Length > 0 ? first : folderName,
                OutputNameMode.FolderFirst => first.Length > 0
                    ? folderName + (options.Separator ?? "") + first
                    : folderName,
                _ => folderName,
            };
            raw = (options.Prefix ?? "") + core + (options.Suffix ?? "");
        }

        // サニタイズで空になった場合はフォルダ名、それも空なら "output" に落とす。
        string sanitized = SanitizeBaseName(raw, fallback: "");
        if (sanitized.Length == 0)
            sanitized = SanitizeBaseName(folderName, fallback: "output");
        return sanitized;
    }

    private static string ExpandTemplate(
        string template, string folderName, string first, int count, int index, DateTime date)
    {
        string result = template;
        result = ReplaceToken(result, "folder", folderName);
        result = ReplaceToken(result, "first", first);
        result = ReplaceToken(result, "date",
            date.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
        result = ReplaceToken(result, "count",
            count.ToString(CultureInfo.InvariantCulture));
        result = ReplaceToken(result, "index",
            Math.Max(1, index).ToString("D2", CultureInfo.InvariantCulture));
        return result;
    }

    private static string ReplaceToken(string text, string token, string value) =>
        Regex.Replace(text, "\\{" + token + "\\}", _ => value,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// ベース名として安全な形にする:
    /// 使えない文字と制御文字は _ に置換、末尾のドット／空白を除去、
    /// Windows 予約名には _ を追加、長さは 180 文字まで。
    /// 空になった場合は fallback を返す（fallback 自体はサニタイズ済み前提）。
    /// </summary>
    public static string SanitizeBaseName(string? raw, string fallback = "output")
    {
        if (string.IsNullOrEmpty(raw)) return fallback;

        var chars = raw.ToCharArray();
        for (int i = 0; i < chars.Length; i++)
        {
            if (InvalidChars.Contains(chars[i]) || chars[i] < 0x20 || chars[i] == 0x7F)
                chars[i] = '_';
        }
        string name = new string(chars).Trim();

        name = TrimTrailingDotsAndSpaces(name);
        if (name.Length > MaxBaseNameLength)
        {
            name = name[..MaxBaseNameLength];
            // サロゲートペアを途中で切らない
            if (name.Length > 0 && char.IsHighSurrogate(name[^1]))
                name = name[..^1];
            name = TrimTrailingDotsAndSpaces(name);
        }
        if (name.Length == 0) return fallback;

        // "CON" だけでなく "CON.foo" の形も Windows では予約名になる。
        string head = name.Split('.')[0];
        if (ReservedNames.Contains(head))
        {
            if (name.Length >= MaxBaseNameLength)
                name = TrimTrailingDotsAndSpaces(name[..(MaxBaseNameLength - 1)]);
            name += "_";
        }
        return name;
    }

    private static string TrimTrailingDotsAndSpaces(string name)
    {
        int end = name.Length;
        while (end > 0 && (name[end - 1] == '.' || name[end - 1] == ' '))
            end--;
        return end == name.Length ? name : name[..end];
    }
}
