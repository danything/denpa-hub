using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DenpaHub.Tests;

/// <summary>
/// テストの中で立てる偽の IdP (loopback)。discovery・jwks・authorize・token だけ。
/// authorize は nonce を覚えてすぐ戻り先へ code を返し、token はその nonce と <see cref="Roles"/> を載せた RS256 の ID トークンを返す
/// </summary>
internal sealed class FakeIdp : IAsyncDisposable
{
    readonly WebApplication app;
    readonly RSA key = RSA.Create(2048);
    string nonce = "";

    public string Issuer { get; }
    public string ClientId => "hub-test";
    public string[] Roles { get; set; } = ["admin"];

    /// <summary>署名しない ID トークン (alg: none) を返す</summary>
    public bool Unsigned { get; set; }

    FakeIdp(int port)
    {
        Issuer = $"http://127.0.0.1:{port}";
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls(Issuer);
        builder.Logging.ClearProviders();
        app = builder.Build();
        app.MapGet("/.well-known/openid-configuration", () => Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Issuer,
            ["authorization_endpoint"] = $"{Issuer}/authorize",
            ["token_endpoint"] = $"{Issuer}/token",
            ["jwks_uri"] = $"{Issuer}/jwks",
            ["response_types_supported"] = new[] { "code" },
            ["subject_types_supported"] = new[] { "public" },
            ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
        }));
        app.MapGet("/jwks", () =>
        {
            var p = key.ExportParameters(false);
            return Results.Json(new { keys = new[] { new { kty = "RSA", use = "sig", alg = "RS256", kid = "k1", n = B64(p.Modulus!), e = B64(p.Exponent!) } } });
        });
        app.MapGet("/authorize", (HttpRequest req) =>
        {
            nonce = req.Query["nonce"].ToString();
            return Results.Redirect($"{req.Query["redirect_uri"]}?code=c1&state={Uri.EscapeDataString(req.Query["state"].ToString())}");
        });
        app.MapPost("/token", () => Results.Json(new { access_token = "a", token_type = "Bearer", expires_in = 300, id_token = IdToken() }));
    }

    public static Task<FakeIdp> StartAsync(CancellationToken ct) => OnFreePortAsync(async port =>
    {
        var idp = new FakeIdp(port);
        await StartOrDisposeAsync(idp.app, ct);
        return idp;
    });

    /// <summary>空いたポートで立てる。調べてから立てるまでに、並べて動くほかのテストに取られたら選び直す</summary>
    public static async Task<T> OnFreePortAsync<T>(Func<int, Task<T>> start)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                return await start(FreePort());
            }
            catch (IOException ex) when (i < 4 && ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
            }
        }
    }

    public static async Task StartOrDisposeAsync(WebApplication app, CancellationToken ct)
    {
        try
        {
            await app.StartAsync(ct);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static string B64(object json) => B64(JsonSerializer.SerializeToUtf8Bytes(json));

    string IdToken()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var payload = B64(new Dictionary<string, object>
        {
            ["iss"] = Issuer,
            ["aud"] = ClientId,
            ["sub"] = "user-1",
            ["name"] = "テストの運営者",
            ["roles"] = Roles,
            ["nonce"] = nonce,
            ["iat"] = now,
            ["nbf"] = now,
            ["exp"] = now + 300,
        });
        if (Unsigned) return $"{B64(new { alg = "none", typ = "JWT" })}.{payload}.";
        var input = $"{B64(new { alg = "RS256", typ = "JWT", kid = "k1" })}.{payload}";
        return $"{input}.{B64(key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    /// <summary>空いているポート (取ってすぐ閉じる)</summary>
    public static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        key.Dispose();
    }
}
