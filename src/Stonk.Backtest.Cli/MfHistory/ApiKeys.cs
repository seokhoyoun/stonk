namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>The two outside APIs whose keys the research PC holds (docs/magic-formula-history.md, 6).</summary>
public enum MfApi
{
    Dart,
    DataGo
}

/// <summary>Where a key was found. The key itself is never shown; only this is.</summary>
public enum KeySource
{
    None,
    EnvironmentVariable,
    KeyFile
}

/// <summary>
/// One API key as read for this run. <see cref="ToString"/> never shows the value, so a key that
/// ends up in a message by mistake prints as its source only.
/// </summary>
public sealed class ApiKey
{
    private ApiKey(MfApi api, KeySource source, string? value, string? problem)
    {
        Api = api;
        Source = source;
        Value = value;
        Problem = problem;
    }

    public MfApi Api { get; }

    public KeySource Source { get; }

    /// <summary>The key, or null when none was found or it could not be used. Pass it only to the HTTP request.</summary>
    public string? Value { get; }

    /// <summary>Why a key that is there cannot be used (never contains the key).</summary>
    public string? Problem { get; }

    public bool IsUsable => Value is not null;

    public static ApiKey Missing(MfApi api) => new(api, KeySource.None, null, null);

    public static ApiKey Found(MfApi api, KeySource source, string value) => new(api, source, value, null);

    public static ApiKey Refused(MfApi api, KeySource source, string problem) => new(api, source, null, problem);

    public override string ToString() => $"{Api} key ({Source})";
}

/// <summary>
/// Reads the DART and data.go.kr (공공데이터포털) keys: first the environment variable, then the key file next to the
/// research tool's config file (<c>%APPDATA%\stonk-research\dart-api-key</c>, Linux
/// <c>~/.config/stonk-research/dart-api-key</c>). Never from the command line and never from
/// <c>config.json</c>. On Linux a key file that the group or others may read is refused.
/// </summary>
public static class ApiKeys
{
    public const string DartVariable = "STONK_DART_API_KEY";
    public const string DataGoVariable = "STONK_DATAGO_API_KEY";
    public const string DartFileName = "dart-api-key";
    public const string DataGoFileName = "datago-api-key";

    /// <summary>Longer than any real key; a bigger file is not a key file.</summary>
    private const int MaxKeyFileBytes = 4096;

    public static string VariableName(MfApi api) => api == MfApi.Dart ? DartVariable : DataGoVariable;

    public static string FileName(MfApi api) => api == MfApi.Dart ? DartFileName : DataGoFileName;

    public static ApiKey Read(MfApi api, string keyDirectory, Func<string, string?> getEnvironmentVariable)
    {
        var fromEnvironment = getEnvironmentVariable(VariableName(api));
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return Check(api, KeySource.EnvironmentVariable, fromEnvironment, $"환경 변수 {VariableName(api)}");
        }

        var path = Path.Combine(keyDirectory, FileName(api));
        if (!File.Exists(path))
        {
            return ApiKey.Missing(api);
        }

        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode groupOrOthers =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & groupOrOthers) != 0)
            {
                return ApiKey.Refused(
                    api,
                    KeySource.KeyFile,
                    $"키 파일 '{path}'을 다른 사용자도 읽을 수 있어 읽지 않았습니다. 'chmod 600 {path}' 뒤 다시 하십시오.");
            }
        }

        if (new FileInfo(path).Length > MaxKeyFileBytes)
        {
            return ApiKey.Refused(api, KeySource.KeyFile, $"키 파일 '{path}'이 너무 큽니다. 키 한 줄만 담으십시오.");
        }

        return Check(api, KeySource.KeyFile, File.ReadAllText(path), $"키 파일 '{path}'");
    }

    /// <summary>One line of printable characters without spaces, after trimming. The message never quotes the key.</summary>
    private static ApiKey Check(MfApi api, KeySource source, string text, string where)
    {
        var key = text.Trim().TrimStart('﻿');
        if (key.Length == 0)
        {
            return ApiKey.Refused(api, source, $"{where}이 비어 있습니다.");
        }

        if (key.Any(c => c < '!' || c > '~'))
        {
            return ApiKey.Refused(api, source, $"{where}에 키 한 줄만 담으십시오 (빈칸, 여러 줄, 영숫자 밖의 글자가 있음).");
        }

        return ApiKey.Found(api, source, key);
    }
}
