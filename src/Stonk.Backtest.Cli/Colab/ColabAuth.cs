using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Stonk.Backtest.Cli.Colab;

/// <summary>
/// The OAuth login the driver keeps on the research PC, in the <c>authorized_user</c> form gcloud writes for
/// application default credentials: client id and secret of the ops team's OAuth client, the refresh token, and
/// optionally the quota project. It lives outside the repository and is never printed.
/// </summary>
public sealed record ColabCredentials(string ClientId, string ClientSecret, string RefreshToken, string? QuotaProjectId)
{
    public override string ToString() => "ColabCredentials(…)"; // never the secret or the token
}

/// <summary>Where the login comes from, in this order (docs/colab-api.md "로그인").</summary>
public static class ColabCredentialStore
{
    public const string AccessTokenVariable = "STONK_COLAB_ACCESS_TOKEN";
    public const string CredentialsVariable = "STONK_COLAB_CREDENTIALS";
    public const string ProjectVariable = "STONK_COLAB_PROJECT";
    public const string FileName = "colab-credentials.json";
    public const string Scope = "https://www.googleapis.com/auth/colaboratory";

    /// <summary>
    /// Read-only Drive, for the runtime to fetch the search inputs from the private Drive folder (docs/colab-api.md
    /// "데이터 전달"). The runtime only ever gets a short token of this scope alone, never the Colab one.
    /// </summary>
    public const string DriveReadonlyScope = "https://www.googleapis.com/auth/drive.readonly";

    /// <summary>What <c>colab login</c> asks for when <c>--scope</c> is not given.</summary>
    public static readonly IReadOnlyList<string> DefaultScopes = [Scope, DriveReadonlyScope];
    public const string TokenEndpoint = "https://oauth2.googleapis.com/token";

    /// <summary>The credentials file next to the research tool's config file.</summary>
    public static string DefaultPath(string configPath) =>
        Path.Combine(Path.GetDirectoryName(Path.GetFullPath(configPath)) ?? ".", FileName);

    /// <summary>gcloud's application default credentials file (written by <c>gcloud auth application-default login</c>).</summary>
    public static string? GcloudAdcPath(Func<string, string?> env)
    {
        if (OperatingSystem.IsWindows())
        {
            var appData = env("APPDATA");
            return string.IsNullOrEmpty(appData) ? null : Path.Combine(appData, "gcloud", "application_default_credentials.json");
        }

        var home = env("HOME");
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".config", "gcloud", "application_default_credentials.json");
    }

    /// <summary>
    /// The token source: an access token in <see cref="AccessTokenVariable"/>; else the file in
    /// <see cref="CredentialsVariable"/> or <paramref name="explicitPath"/>; else <see cref="DefaultPath"/>; else
    /// gcloud's application default credentials. Says where it came from (never the value).
    /// </summary>
    public static (IAccessTokenSource Source, string Where, string? QuotaProject) Resolve(
        string? explicitPath,
        string configPath,
        Func<string, string?> env,
        HttpClient http,
        TimeProvider time)
    {
        var (source, where, project, _) = ResolveLogin(explicitPath, configPath, env, http, time);
        return (source, where, project);
    }

    /// <summary>
    /// <see cref="Resolve"/>, and the login itself when it is a refresh token (null for a bare access token), from
    /// which a Drive-only token can be had (<see cref="RefreshTokenSource"/> with <see cref="DriveReadonlyScope"/>).
    /// </summary>
    public static (IAccessTokenSource Source, string Where, string? QuotaProject, ColabCredentials? Credentials) ResolveLogin(
        string? explicitPath,
        string configPath,
        Func<string, string?> env,
        HttpClient http,
        TimeProvider time)
    {
        var token = env(AccessTokenVariable);
        if (!string.IsNullOrWhiteSpace(token))
        {
            return (new StaticTokenSource(token.Trim()), $"환경 변수 {AccessTokenVariable}", null, null);
        }

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            candidates.Add(explicitPath);
        }
        else if (env(CredentialsVariable) is { Length: > 0 } fromEnv)
        {
            candidates.Add(fromEnv);
        }
        else
        {
            candidates.Add(DefaultPath(configPath));
            if (GcloudAdcPath(env) is { } adc)
            {
                candidates.Add(adc);
            }
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                var credentials = Load(path);
                return (new RefreshTokenSource(credentials, http, time), $"파일 {path}", credentials.QuotaProjectId, credentials);
            }
        }

        if (!string.IsNullOrWhiteSpace(explicitPath) || env(CredentialsVariable) is { Length: > 0 })
        {
            throw new InvalidOperationException($"로그인 파일 '{candidates[0]}'이 없습니다.");
        }

        throw new InvalidOperationException(
            $"Colab 로그인이 없습니다. 'stonk-research colab login --client <OAuth 클라이언트 JSON>'으로 만들거나, " +
            $"{CredentialsVariable}에 authorized_user 파일 경로를, 또는 {AccessTokenVariable}에 액세스 토큰을 두십시오 (docs/colab-api.md).");
    }

    public static ColabCredentials Load(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode groupOrOthers =
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if ((mode & groupOrOthers) != 0)
            {
                throw new InvalidOperationException($"로그인 파일 '{path}'을 다른 사용자도 읽을 수 있어 읽지 않았습니다. 'chmod 600 {path}' 뒤 다시 하십시오.");
            }
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var type = RuntimeSpec.Text(root, "type");
            if (type.Length > 0 && type != "authorized_user")
            {
                throw new InvalidOperationException($"로그인 파일 '{path}'의 type이 authorized_user가 아닙니다 ({type}).");
            }

            var id = RuntimeSpec.Text(root, "client_id");
            var secret = RuntimeSpec.Text(root, "client_secret");
            var refresh = RuntimeSpec.Text(root, "refresh_token");
            if (id.Length == 0 || secret.Length == 0 || refresh.Length == 0)
            {
                throw new InvalidOperationException($"로그인 파일 '{path}'에 client_id, client_secret, refresh_token이 다 있어야 합니다.");
            }

            var project = RuntimeSpec.Text(root, "quota_project_id");
            return new ColabCredentials(id, secret, refresh, project.Length == 0 ? null : project);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException($"로그인 파일 '{path}'이 JSON이 아닙니다.");
        }
    }

    public static void Save(string path, ColabCredentials credentials)
    {
        var json = new JsonObject
        {
            ["type"] = "authorized_user",
            ["client_id"] = credentials.ClientId,
            ["client_secret"] = credentials.ClientSecret,
            ["refresh_token"] = credentials.RefreshToken
        };
        if (credentials.QuotaProjectId is { } project)
        {
            json["quota_project_id"] = project;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + ".tmp";
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(temporary, json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        else
        {
            using (var stream = new FileStream(temporary, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }))
            using (var writer = new StreamWriter(stream))
            {
                writer.Write(json.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            }

            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temporary, path, overwrite: true);
    }
}

public sealed class StaticTokenSource(string token) : IAccessTokenSource
{
    public Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken) => Task.FromResult(token);
}

/// <summary>
/// Trades the refresh token for an access token, and again a minute before it runs out. With
/// <paramref name="scope"/> it asks Google for a token of that one scope (a subset of the login's) and refuses an
/// answer that carries any other scope: such a token is the one handed to the runtime.
/// </summary>
public sealed class RefreshTokenSource(ColabCredentials credentials, HttpClient http, TimeProvider time, string? scope = null) : IAccessTokenSource
{
    private string? _token;
    private DateTimeOffset _expires;

    public async Task<string> GetAccessTokenAsync(bool forceRefresh, CancellationToken cancellationToken)
    {
        if (!forceRefresh && _token is not null && _expires - time.GetUtcNow() > TimeSpan.FromMinutes(1))
        {
            return _token;
        }

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = credentials.ClientId,
            ["client_secret"] = credentials.ClientSecret,
            ["refresh_token"] = credentials.RefreshToken
        };
        if (scope is not null)
        {
            form["scope"] = scope;
        }

        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(ColabCredentialStore.TokenEndpoint, content, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var error = OAuthError(body);
            if (scope is not null && error is ("invalid_scope" or "access_denied"))
            {
                throw new InvalidOperationException(
                    $"로그인에 {scope} 권한이 없습니다 ({error}). 'stonk-research colab login --client <OAuth 클라이언트 JSON>'을 다시 하십시오 " +
                    "(이제 colaboratory와 drive.readonly를 함께 묻습니다, docs/colab-api.md).");
            }

            throw new InvalidOperationException(
                $"Google 로그인 토큰을 새로 받지 못했습니다 (HTTP {(int)response.StatusCode} {error}). " +
                "로그인이 취소되었거나 만료되었으면 'stonk-research colab login'을 다시 하십시오.");
        }

        using var document = JsonDocument.Parse(body);
        var token = RuntimeSpec.Text(document.RootElement, "access_token");
        if (scope is not null)
        {
            var granted = RuntimeSpec.Text(document.RootElement, "scope").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (granted.Length == 0 || granted.Any(g => g != scope))
            {
                throw new InvalidOperationException(
                    $"Google이 {scope} 하나만 든 토큰을 주지 않았습니다 (받은 범위 {granted.Length}개). 런타임에 넘기지 않습니다.");
            }
        }

        var seconds = document.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        _token = token;
        _expires = time.GetUtcNow().AddSeconds(seconds);
        return _token.Length > 0 ? _token : throw new InvalidOperationException("Google이 액세스 토큰을 주지 않았습니다.");
    }

    /// <summary>The OAuth error code only (e.g. invalid_grant), never the body.</summary>
    internal static string OAuthError(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return RuntimeSpec.Text(document.RootElement, "error");
        }
        catch (JsonException)
        {
            return "";
        }
    }
}

/// <summary>
/// <c>colab login</c>: the installed-app OAuth flow with PKCE and a loopback redirect. Prints the address to open in
/// any browser; the answer comes either to the loopback listener on this PC or, on a PC without a browser, as the
/// whole address the browser ended on pasted into the console.
/// </summary>
public static class ColabLogin
{
    public sealed record OAuthClient(string ClientId, string ClientSecret, string AuthUri, string TokenUri);

    public static OAuthClient ReadClient(string path)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        var section = root.TryGetProperty("installed", out var installed) ? installed
            : root.TryGetProperty("web", out var web) ? web
            : root;
        var id = RuntimeSpec.Text(section, "client_id");
        var secret = RuntimeSpec.Text(section, "client_secret");
        if (id.Length == 0 || secret.Length == 0)
        {
            throw new InvalidOperationException($"'{path}'이 OAuth 클라이언트 JSON(데스크톱 앱)이 아닙니다: client_id, client_secret이 없습니다.");
        }

        var auth = RuntimeSpec.Text(section, "auth_uri");
        var token = RuntimeSpec.Text(section, "token_uri");
        return new OAuthClient(
            id,
            secret,
            auth.Length > 0 ? auth : "https://accounts.google.com/o/oauth2/auth",
            token.Length > 0 ? token : ColabCredentialStore.TokenEndpoint);
    }

    public static string CodeChallenge(string verifier) =>
        Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string AuthorizationUrl(OAuthClient client, string redirectUri, string state, string verifier, IEnumerable<string> scopes) =>
        client.AuthUri +
        "?response_type=code" +
        "&client_id=" + Uri.EscapeDataString(client.ClientId) +
        "&redirect_uri=" + Uri.EscapeDataString(redirectUri) +
        "&scope=" + Uri.EscapeDataString(string.Join(' ', scopes)) +
        "&state=" + Uri.EscapeDataString(state) +
        "&code_challenge=" + CodeChallenge(verifier) +
        "&code_challenge_method=S256" +
        "&access_type=offline&prompt=consent";

    /// <summary>The code from a redirect address or request target (<c>/?state=…&amp;code=…</c>). Checks the state.</summary>
    public static string ParseRedirect(string addressOrTarget, string expectedState)
    {
        var query = addressOrTarget;
        var mark = query.IndexOf('?');
        query = mark < 0 ? query : query[(mark + 1)..];
        var hash = query.IndexOf('#');
        if (hash >= 0)
        {
            query = query[..hash];
        }

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            var key = Uri.UnescapeDataString(eq < 0 ? part : part[..eq]);
            var value = eq < 0 ? "" : Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            values[key] = value;
        }

        if (values.TryGetValue("error", out var error))
        {
            throw new InvalidOperationException($"Google 로그인이 거절되었습니다: {error}");
        }

        if (!values.TryGetValue("state", out var state) || state != expectedState)
        {
            throw new InvalidOperationException("로그인 답의 state가 맞지 않습니다. 이번 login이 보여 준 주소로 다시 하십시오.");
        }

        return values.TryGetValue("code", out var code) && code.Length > 0
            ? code
            : throw new InvalidOperationException("로그인 답에 code가 없습니다.");
    }

    public static async Task<ColabCredentials> RunAsync(
        OAuthClient client,
        IReadOnlyList<string> scopes,
        string? quotaProject,
        TextReader input,
        TextWriter output,
        HttpClient http,
        CancellationToken cancellationToken)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var redirect = $"http://127.0.0.1:{port}/";
            var state = Base64Url(RandomNumberGenerator.GetBytes(16));
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
            output.WriteLine("아래 주소를 브라우저에서 열고 Colab Pro 계정으로 허용하십시오:");
            output.WriteLine();
            output.WriteLine(AuthorizationUrl(client, redirect, state, verifier, scopes));
            output.WriteLine();
            output.WriteLine($"이 PC의 브라우저면 저절로 끝납니다. 다른 PC의 브라우저에서 열었으면 끝에 열리지 않는 주소({redirect}?state=…)를 통째로 복사해 여기에 붙이고 Enter를 누르십시오.");

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stop.CancelAfter(TimeSpan.FromMinutes(15));
            var fromListener = AcceptRedirectAsync(listener, state, stop.Token);
            var fromConsole = Task.Run(async () =>
            {
                while (true)
                {
                    var line = await input.ReadLineAsync(stop.Token).ConfigureAwait(false);
                    if (line is null)
                    {
                        await Task.Delay(Timeout.Infinite, stop.Token).ConfigureAwait(false);
                    }
                    else if (line.Contains("code=", StringComparison.Ordinal))
                    {
                        return ParseRedirect(line.Trim(), state);
                    }
                }
            }, stop.Token);
            var first = await Task.WhenAny(fromListener, fromConsole).ConfigureAwait(false);
            var code = await first.ConfigureAwait(false);
            await stop.CancelAsync().ConfigureAwait(false);

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["code"] = code,
                ["client_id"] = client.ClientId,
                ["client_secret"] = client.ClientSecret,
                ["redirect_uri"] = redirect,
                ["code_verifier"] = verifier
            });
            using var response = await http.PostAsync(client.TokenUri, content, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"로그인 코드를 토큰으로 바꾸지 못했습니다 (HTTP {(int)response.StatusCode} {RefreshTokenSource.OAuthError(body)}).");
            }

            using var document = JsonDocument.Parse(body);
            var refresh = RuntimeSpec.Text(document.RootElement, "refresh_token");
            if (refresh.Length == 0)
            {
                throw new InvalidOperationException("Google이 refresh_token을 주지 않았습니다. 계정의 앱 권한에서 이 클라이언트를 지우고 다시 login 하십시오.");
            }

            return new ColabCredentials(client.ClientId, client.ClientSecret, refresh, quotaProject);
        }
        finally
        {
            listener.Stop();
        }
    }

    private static async Task<string> AcceptRedirectAsync(TcpListener listener, string state, CancellationToken cancellationToken)
    {
        while (true)
        {
            using var socket = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) ?? "";
            var parts = requestLine.Split(' ');
            var target = parts.Length >= 2 ? parts[1] : "";
            string? code = null;
            string message;
            try
            {
                code = ParseRedirect(target, state);
                message = "로그인했습니다. 이 창을 닫아도 됩니다.";
            }
            catch (InvalidOperationException ex)
            {
                message = ex.Message;
            }

            var html = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><p>{WebUtility.HtmlEncode(message)}</p>");
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {html.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(html, cancellationToken).ConfigureAwait(false);
            if (code is not null)
            {
                return code;
            }
        }
    }
}
