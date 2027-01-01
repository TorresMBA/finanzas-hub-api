using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PersonalFinance.IntegrationTests.Support;

/// <summary>
/// Google as the client sees it: it gives a token to who signs with the key of the service account, asking only to
/// read, and answers about the folders a test declares. Any other folder does not exist, which is what Google says
/// of one that is not shared.
/// </summary>
public sealed partial class FakeGoogleDrive : HttpMessageHandler
{
    private const string Token = "token-of-the-test";
    private const string FolderType = "application/vnd.google-apps.folder";

    private static readonly RSA Key = RSA.Create(2048);

    private readonly ConcurrentDictionary<string, List<Entry>> _folders = new();
    private readonly ConcurrentDictionary<string, bool> _down = new();

    public const string ReaderEmail = "lector@prueba.iam.gserviceaccount.com";

    /// <summary>The key file as the configuration takes it.</summary>
    public static string ServiceAccount { get; } = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(
        new { type = "service_account", client_email = ReaderEmail, private_key = Key.ExportPkcs8PrivateKeyPem() }));

    private int _downloads;

    public int Downloads => _downloads;

    /// <summary>Shares an empty folder and gives its id.</summary>
    public string Share()
    {
        var id = $"carpeta-{Guid.NewGuid():N}";
        _folders[id] = [];
        return id;
    }

    public void Unshare(string folderId) => _folders.TryRemove(folderId, out _);

    /// <summary>Google stops answering about that folder, or answers again.</summary>
    public void Outage(string folderId, bool on) => _down[folderId] = on;

    public void CreateFolder(string folderId, string name) => _folders[folderId].Add(new Entry($"sub-{Guid.NewGuid():N}", name, null, DateTimeOffset.UtcNow));

    /// <summary>What the phone does: the copy it had goes and another takes its place, with another id.</summary>
    public void Upload(string folderId, byte[] copy, DateTimeOffset modifiedAt)
    {
        var sync = _folders[folderId].Find(entry => entry.Name == "QuickSync");
        if (sync is null)
        {
            CreateFolder(folderId, "QuickSync");
            sync = _folders[folderId].Find(entry => entry.Name == "QuickSync")!;
            _folders[sync.Id] = [];

            // The fixed copy next to it, which is never the one to read.
            _folders[folderId].Add(new Entry("fija", "Bluecoins_2026-01-01_00_00_00.fydb", [0], DateTimeOffset.UtcNow));
        }

        _folders[sync.Id] = [new Entry($"copia-{Guid.NewGuid():N}", "bluecoins.fydb", copy, modifiedAt)];
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host == "oauth2.googleapis.com")
        {
            return IsSigned(await request.Content!.ReadAsStringAsync(cancellationToken)) ? Json(new { access_token = Token, expires_in = 3600 }) : new(HttpStatusCode.BadRequest);
        }

        if (request.Method != HttpMethod.Get || request.Headers.Authorization is not { Scheme: "Bearer", Parameter: Token })
        {
            return new(HttpStatusCode.Unauthorized);
        }

        var address = Uri.UnescapeDataString(request.RequestUri.PathAndQuery);
        if (Query().Match(address) is { Success: true } query)
        {
            return Answer(query.Groups["folder"].Value, entries => Json(new { files = entries.Where(entry => entry.Name == query.Groups["name"].Value).Select(Describe) }));
        }

        var id = request.RequestUri.Segments[^1];
        if (address.Contains("alt=media", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _downloads);
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(_folders.Values.SelectMany(entries => entries).Single(entry => entry.Id == id).Content!) };
        }

        return Answer(id, _ => Json(new { id, mimeType = FolderType, modifiedTime = DateTimeOffset.UtcNow }));
    }

    private HttpResponseMessage Answer(string folderId, Func<List<Entry>, HttpResponseMessage> answer)
    {
        if (_down.GetValueOrDefault(folderId))
        {
            return new(HttpStatusCode.ServiceUnavailable);
        }

        return _folders.TryGetValue(folderId, out var entries) ? answer(entries) : new(HttpStatusCode.NotFound);
    }

    private static object Describe(Entry entry) => new
    {
        id = entry.Id, mimeType = entry.Content is null ? FolderType : "application/octet-stream", modifiedTime = entry.ModifiedAt,
        md5Checksum = entry.Content is null ? null : Convert.ToHexStringLower(SHA256.HashData(entry.Content))[..32]
    };

    private static bool IsSigned(string form)
    {
        var parts = Uri.UnescapeDataString(form).Split("assertion=")[^1].Split('&')[0].Split('.');
        var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement;
        return claims.GetProperty("iss").GetString() == ReaderEmail && claims.GetProperty("scope").GetString() == "https://www.googleapis.com/auth/drive.readonly"
            && Key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    [GeneratedRegex("q='(?<folder>[^']+)' in parents and name = '(?<name>[^']+)' and trashed = false", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Query();

    private sealed record Entry(string Id, string Name, byte[]? Content, DateTimeOffset ModifiedAt);
}
