using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace QatFarm.Mobile.Services;

public sealed record AppRelease(int Build, string Version, long Bytes, string Sha256, bool Encrypted)
{
    internal const string Package = "com.awadsoft.farms";
    internal const string Certificate = "173d628ac1f0ee91c906957aec19eaf7245edbe36bcf547bc5a5c04d53cfcaef";
    internal static AppRelease Read(ReadOnlyMemory<byte> json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
        var root = doc.RootElement;
        var build = root.GetProperty("build").GetInt32();
        var version = root.GetProperty("version").GetString() ?? "";
        var bytes = root.GetProperty("bytes").GetInt64();
        var hash = root.GetProperty("sha256").GetString() ?? "";
        if (root.GetProperty("package").GetString() != Package || build <= 0 ||
            version.Length > 24 || !System.Version.TryParse(version, out var parsed) ||
            parsed.ToString() != version || bytes is <= 0 or > 256 * 1024 * 1024 ||
            hash.Length != 64 || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        var encrypted = root.GetProperty("format").GetString() switch
        {
            "gcm-1" => true,
            "apk" => false,
            _ => throw new InvalidDataException()
        };
        return new(build, version, bytes, hash.ToLowerInvariant(), encrypted);
    }

    internal void CheckIdentity(string? package, long code, string? version, string? signer, long installed)
    {
        if (package != Package || code != Build || version != Version || code <= installed ||
            !string.Equals(signer, Certificate, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("لا يطابق الملف هوية بلس أو توقيعه أو الإصدار المطلوب.");
    }
}

public sealed class UpdateFeed(HttpClient http)
{
    // Neither a URL nor a filename supplied by the server is used for downloads.
    private const string Channel = "https://raw.githubusercontent.com/Aowd777232459/QatFarmMobile/awad-updates/";
    private const int MaxManifest = 4096;
    private readonly SemaphoreSlim gate = new(1, 1);

    private async Task<HttpResponseMessage> OpenAsync(string file, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Channel + file);
        request.Headers.CacheControl = new() { NoCache = true };
        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.OK) return response;
        response.Dispose();
        throw new HttpRequestException();
    }

    public async Task<AppRelease?> CheckAsync(long installed, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        using var response = await OpenAsync("latest.json", timeout.Token);
        if (response.Content.Headers.ContentLength > MaxManifest) throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        var buffer = new byte[MaxManifest + 1];
        var length = await input.ReadAtLeastAsync(buffer, buffer.Length, false, timeout.Token);
        if (length > MaxManifest) throw new InvalidDataException();
        var release = AppRelease.Read(buffer.AsMemory(0, length));
        return release.Build > installed ? release : null;
    }

    internal static async Task<bool> MatchesAsync(string path, AppRelease release, CancellationToken token)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != release.Bytes) return false;
        await using var file = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(file, token);
        return string.Equals(Convert.ToHexString(hash), release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    // Each 1 MiB block has a random 12-byte nonce and a 16-byte authentication tag.
    // The build and position bind blocks to this release and thwart reordering.
    internal const int BlockSize = 1024 * 1024;
    private static AesGcm OpenChannel()
    {
        using var key = typeof(UpdateFeed).Assembly.GetManifestResourceStream("Awad.Channel")
            ?? throw new InvalidDataException();
        Span<byte> buffer = stackalloc byte[32];
        key.ReadExactly(buffer);
        try { return new AesGcm(buffer, 16); }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal static async Task CopyAsync(Stream source, Stream target, AppRelease release,
        AesGcm? cipher, IProgress<int> progress, CancellationToken token)
    {
        if (release.Encrypted != (cipher != null)) throw new InvalidDataException();
        var buffer = new byte[BlockSize + 28];
        var plain = new byte[BlockSize];
        var context = new byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(context, release.Build);
        long total = 0;
        int index = 0;
        while (total < release.Bytes)
        {
            var n = (int)Math.Min(BlockSize, release.Bytes - total);
            await source.ReadExactlyAsync(buffer.AsMemory(0, cipher == null ? n : n + 28), token);
            if (cipher != null)
            {
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(context.AsSpan(4), index++);
                cipher.Decrypt(buffer.AsSpan(0, 12), buffer.AsSpan(12, n),
                    buffer.AsSpan(n + 12, 16), plain.AsSpan(0, n), context);
            }
            await target.WriteAsync((cipher == null ? buffer : plain).AsMemory(0, n), token);
            total += n;
            progress.Report((int)(total * 100 / release.Bytes));
        }
        if (await source.ReadAsync(buffer.AsMemory(0, 1), token) != 0) throw new InvalidDataException();
    }

    public async Task<string> DownloadAsync(AppRelease release, long installed, string directory,
        IProgress<int> progress, CancellationToken token)
    {
        if (release.Build <= installed) throw new InvalidDataException();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(20));
        token = timeout.Token;
        await gate.WaitAsync(token);
        try
        {
            Directory.CreateDirectory(directory);
            var file = $"AwadPlus{release.Build}.apk";
            var output = Path.Combine(directory, file);
            var temp = output + ".part";
            foreach (var item in Directory.EnumerateFiles(directory, "AwadPlus*"))
                if (item != output) File.Delete(item);
            // Allow returning from the system permission screen without downloading twice.
            if (await MatchesAsync(output, release, token)) return output;
            File.Delete(output);
            try
            {
                using var cipher = release.Encrypted ? OpenChannel() : null;
                using var response = await OpenAsync(release.Encrypted ? file + ".enc" : file, token);
                long wireBytes = release.Bytes + (release.Encrypted ? 28 * ((release.Bytes + BlockSize - 1) / BlockSize) : 0);
                if (response.Content.Headers.ContentLength is long size && size != wireBytes)
                    throw new InvalidDataException();
                await using var source = await response.Content.ReadAsStreamAsync(token);
                await using (var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    await CopyAsync(source, target, release, cipher, progress, token);
                }
                if (!await MatchesAsync(temp, release, token)) throw new InvalidDataException();
                token.ThrowIfCancellationRequested();
                File.Move(temp, output);
                return output;
            }
            finally { File.Delete(temp); }
        }
        finally { gate.Release(); }
    }
}
