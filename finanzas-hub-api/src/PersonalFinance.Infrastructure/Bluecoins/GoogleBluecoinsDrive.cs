using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using PersonalFinance.BuildingBlocks.Application.Abstractions;
using PersonalFinance.BuildingBlocks.Domain;
using PersonalFinance.Modules.Integrations.Application.Abstractions;
using PersonalFinance.Modules.Integrations.Domain;

namespace PersonalFinance.Infrastructure.Bluecoins;

/// <summary>
/// The account of Google this installation reads folders with. It sees only what people share with it. Its key is the
/// JSON file Google gives, in base64 so that it fits in one line of an environment file. Without one, the
/// synchronisation with Google Drive is not offered.
/// </summary>
internal sealed class GoogleServiceAccount
{
    public const string ConfigurationKey = "Bluecoins:GoogleServiceAccount";

    private GoogleServiceAccount(string? email, string? privateKey, bool isUsable) => (Email, PrivateKey, IsUsable) = (email, privateKey, isUsable);

    public string? Email { get; }

    public string? PrivateKey { get; }

    /// <summary>False when there is something in the configuration and it is not a key. Having none is fine.</summary>
    public bool IsUsable { get; }

    public static GoogleServiceAccount From(IConfiguration configuration)
    {
        var value = configuration[ConfigurationKey];
        if (string.IsNullOrWhiteSpace(value))
        {
            return new GoogleServiceAccount(null, null, true);
        }

        try
        {
            using var key = JsonDocument.Parse(Convert.FromBase64String(value.Trim()));
            var (email, pem) = (key.RootElement.GetProperty("client_email").GetString(), key.RootElement.GetProperty("private_key").GetString());
            using var rsa = RSA.Create();
            rsa.ImportFromPem(pem);
            return new GoogleServiceAccount(email, pem, !string.IsNullOrWhiteSpace(email));
        }
        catch (Exception exception) when (exception is FormatException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or CryptographicException)
        {
            // What is wrong with it is not said: the message could carry part of the key.
            return new GoogleServiceAccount(null, null, false);
        }
    }
}

/// <summary>The token of the service account, asked for again shortly before it runs out. One for the whole process.</summary>
internal sealed class GoogleAccessTokens(GoogleServiceAccount account, IClock clock) : IDisposable
{
    /// <summary>Fixed, and not in the configuration: what is signed with the key must not go anywhere else.</summary>
    private static readonly Uri TokenAddress = new UriBuilder(Uri.UriSchemeHttps, "oauth2.googleapis.com") { Path = "token" }.Uri;

    /// <summary>To read, and nothing else. It is the one used for everything but leaving a new copy.</summary>
    private const string ReadScope = "https://www.googleapis.com/auth/drive.readonly";

    private const string WriteScope = "https://www.googleapis.com/auth/drive";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, (string Value, DateTimeOffset Until)> _tokens = [];

    public async Task<string> GetAsync(HttpClient http, bool toWrite, CancellationToken cancellationToken)
    {
        var scope = toWrite ? WriteScope : ReadScope;
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_tokens.TryGetValue(scope, out var current) && current.Until > clock.UtcNow)
            {
                return current.Value;
            }

            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer", ["assertion"] = Assertion(scope)
            });
            using var response = await http.PostAsync(TokenAddress, content, cancellationToken);
            response.EnsureSuccessStatusCode();
            var answer = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var token = answer.GetProperty("access_token").GetString()!;
            _tokens[scope] = (token, clock.UtcNow.AddSeconds(answer.GetProperty("expires_in").GetInt32()).AddMinutes(-5));
            return token;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ForgetAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        _tokens.Clear();
        _gate.Release();
    }

    public void Dispose() => _gate.Dispose();

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Security", "S5542", Justification = "It signs, it does not encrypt, and RS256 with this padding is the only signature Google takes here.")]
    private string Assertion(string scope)
    {
        var now = clock.UtcNow.ToUnixTimeSeconds();
        var signed = $"{Encode(new { alg = "RS256", typ = "JWT" })}.{Encode(new { iss = account.Email, scope, aud = TokenAddress.AbsoluteUri, iat = now, exp = now + 3600 })}";
        using var rsa = RSA.Create();
        rsa.ImportFromPem(account.PrivateKey);
        return $"{signed}.{Base64Url.EncodeToString(rsa.SignData(System.Text.Encoding.ASCII.GetBytes(signed), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private static string Encode(object part) => Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(part));
}

/// <summary>
/// Reads the folders of Google Drive shared with the service account, and leaves a new copy in the ones shared to edit.
/// Every failure is either that the folder is not
/// shared or that Google did not answer; what is inside a folder never reaches the logs.
/// </summary>
internal sealed class GoogleBluecoinsDrive(HttpClient http, GoogleServiceAccount account, GoogleAccessTokens tokens, ILogger<GoogleBluecoinsDrive> logger) : IBluecoinsDrive
{
    private const string FolderType = "application/vnd.google-apps.folder";

    /// <summary>Where Bluecoins keeps the copy it synchronises. The ones with a date in their name are fixed copies.</summary>
    private const string SyncFolder = "QuickSync";

    private const string CopyName = "bluecoins.fydb";

    private const string TrackerName = "tracker_file";

    private const string FileFields = "id,mimeType,modifiedTime,md5Checksum,capabilities(canModifyContent)";

    public string? ReaderEmail => account.Email;

    public static void Configure(HttpClient client)
    {
        client.BaseAddress = new UriBuilder(Uri.UriSchemeHttps, "www.googleapis.com") { Path = "drive/v3/" }.Uri;
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = BluecoinsBackup.MaxBytes;
    }

    public async Task<Result<bool>> HasFolderAsync(string folderId, string name, CancellationToken cancellationToken)
    {
        var shared = await OpenAsync(folderId, cancellationToken);
        if (shared.IsFailure)
        {
            return shared.Error;
        }

        var folders = await ListAsync(folderId, name, cancellationToken);
        return folders.IsFailure ? folders.Error : folders.Value.Exists(file => file.MimeType == FolderType);
    }

    public async Task<Result<BluecoinsDriveFile?>> FindCopyAsync(string folderId, CancellationToken cancellationToken)
    {
        var found = await FindAsync(folderId, CopyName, cancellationToken);
        if (found.IsFailure)
        {
            return found.Error;
        }

        return found.Value is { } copy ? Describe(copy) : (BluecoinsDriveFile?)null;
    }

    public async Task<Result<BluecoinsDriveTarget?>> FindTargetAsync(string folderId, CancellationToken cancellationToken)
    {
        var copy = await FindAsync(folderId, CopyName, cancellationToken);
        var tracker = copy.IsFailure ? copy : await FindAsync(folderId, TrackerName, cancellationToken);
        if (tracker.IsFailure)
        {
            return tracker.Error;
        }

        return copy.Value is { } content && tracker.Value is { } mark
            ? new BluecoinsDriveTarget(Describe(content), Describe(mark), content.Capabilities.CanModifyContent && mark.Capabilities.CanModifyContent)
            : (BluecoinsDriveTarget?)null;
    }

    public async Task<Result<BluecoinsDriveFile>> ReplaceAsync(
        BluecoinsDriveTarget target, string folderId, byte[] content, byte[] tracker, CancellationToken cancellationToken)
    {
        // Google cannot be told to write only if nobody did: looking right before and right after leaves the smallest gap there can be.
        var now = await FindTargetAsync(folderId, cancellationToken);
        if (now.IsFailure)
        {
            return now.Error;
        }

        if (now.Value is not { } current || current.Copy.Id != target.Copy.Id || current.Copy.Hash != target.Copy.Hash || current.Tracker.Hash != target.Tracker.Hash)
        {
            return IBluecoinsDrive.Changed;
        }

        // In the order of the app. Until the tracker changes, no phone looks at the copy.
        var left = await OverwriteAsync(target.Copy.Id, content, cancellationToken);
        if (left.IsFailure)
        {
            return left.Error;
        }

        var marked = await OverwriteAsync(target.Tracker.Id, tracker, cancellationToken);
        if (marked.IsFailure)
        {
            return marked.Error;
        }

        now = await FindTargetAsync(folderId, cancellationToken);
        if (now.IsFailure)
        {
            return now.Error;
        }

        return now.Value is { } end && end.Copy.Hash == left.Value.Md5Checksum && end.Tracker.Hash == marked.Value.Md5Checksum ? end.Copy : IBluecoinsDrive.Changed;
    }

    private static BluecoinsDriveFile Describe(DriveFile file) => new(file.Id, file.Md5Checksum!, file.ModifiedTime);

    private async Task<Result<DriveFile?>> FindAsync(string folderId, string name, CancellationToken cancellationToken)
    {
        var shared = await OpenAsync(folderId, cancellationToken);
        if (shared.IsFailure)
        {
            return shared.Error;
        }

        // Either the folder of Bluecoins was shared, or directly the one inside it.
        var inside = await ListAsync(folderId, SyncFolder, cancellationToken);
        if (inside.IsFailure)
        {
            return inside.Error;
        }

        var copies = new List<DriveFile>();
        foreach (var folder in inside.Value.Where(file => file.MimeType == FolderType).Select(file => file.Id).Append(folderId))
        {
            var files = await ListAsync(folder, name, cancellationToken);
            if (files.IsFailure)
            {
                return files.Error;
            }

            copies.AddRange(files.Value.Where(file => file.Md5Checksum is not null));
        }

        return copies.MaxBy(file => file.ModifiedTime);
    }

    public async Task<Result<byte[]>> DownloadAsync(BluecoinsDriveFile file, CancellationToken cancellationToken) =>
        await SendAsync($"files/{Uri.EscapeDataString(file.Id)}?alt=media&supportsAllDrives=true", content => content.ReadAsByteArrayAsync(cancellationToken), cancellationToken);

    /// <summary>Asks for the folder itself: a list of what is inside one that is not shared may just come empty.</summary>
    private Task<Result<DriveFile>> OpenAsync(string folderId, CancellationToken cancellationToken) => SendAsync(
        $"files/{Uri.EscapeDataString(folderId)}?supportsAllDrives=true&fields=id,mimeType,modifiedTime",
        async content => (await content.ReadFromJsonAsync<DriveFile>(cancellationToken))!, cancellationToken);

    /// <param name="name">Written by this application, never by a person: it goes inside the query.</param>
    private async Task<Result<List<DriveFile>>> ListAsync(string folderId, string name, CancellationToken cancellationToken)
    {
        var query = Uri.EscapeDataString($"'{folderId}' in parents and name = '{name}' and trashed = false");
        return await SendAsync(
            $"files?q={query}&pageSize=100&supportsAllDrives=true&includeItemsFromAllDrives=true&fields=files({FileFields})",
            async content => (await content.ReadFromJsonAsync<DriveFiles>(cancellationToken))!.Files, cancellationToken);
    }

    private Task<Result<DriveFile>> OverwriteAsync(string fileId, byte[] content, CancellationToken cancellationToken) => SendAsync(
        $"/upload/drive/v3/files/{Uri.EscapeDataString(fileId)}?uploadType=media&supportsAllDrives=true&fields={FileFields}",
        async answer => (await answer.ReadFromJsonAsync<DriveFile>(cancellationToken))!, cancellationToken, content);

    /// <param name="upload">What to leave in the file; null only reads.</param>
    private async Task<Result<T>> SendAsync<T>(string path, Func<HttpContent, Task<T>> read, CancellationToken cancellationToken, byte[]? upload = null)
    {
        try
        {
            using var request = new HttpRequestMessage(upload is null ? HttpMethod.Get : HttpMethod.Patch, path);
            if (upload is not null)
            {
                request.Content = new ByteArrayContent(upload) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetAsync(http, upload is not null, cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                return await read(response.Content);
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return IBluecoinsDrive.NoAccess;
            }

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                await tokens.ForgetAsync(cancellationToken);
            }

            // 403 is not "not shared", which Google answers as 404: it is the quota, or the API turned off in the project.
            logger.LogWarning("Google Drive answered {StatusCode}", (int)response.StatusCode);
            return IBluecoinsDrive.Unavailable;
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            logger.LogWarning(exception, "Google Drive did not answer");
            return IBluecoinsDrive.Unavailable;
        }
    }

    private sealed record DriveFiles(List<DriveFile> Files);

    private sealed record DriveFile(string Id, string MimeType, DateTimeOffset ModifiedTime, string? Md5Checksum)
    {
        public DriveCapabilities Capabilities { get; init; } = new(false);
    }

    private sealed record DriveCapabilities(bool CanModifyContent);
}
