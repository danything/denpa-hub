using DenpaHub;
using DenpaHub.Features.Niconico;

namespace DenpaHub.Tests;

[TestClass]
public sealed class ReturnTargetTests
{
    static readonly HashSet<string> Allowed = new(StringComparer.OrdinalIgnoreCase) { "denpa.example.jp" };
    const string P = ReturnTarget.Path;

    [TestMethod]
    [DataRow("http://192.168.1.20:3000" + P, "private")]
    [DataRow("http://10.0.0.5" + P, "private")]
    [DataRow("https://172.20.1.1:8443" + P, "private")]
    [DataRow("http://100.101.102.103:3000" + P, "private")]
    [DataRow("http://127.0.0.1:3000" + P, "loopback")]
    [DataRow("http://localhost:3000" + P, "loopback")]
    [DataRow("http://[::1]:3000" + P, "loopback")]
    [DataRow("http://[fd12:3456::1]:3000" + P, "private")]
    [DataRow("http://[::ffff:192.168.0.1]" + P, "private")]
    [DataRow("http://denpa.local:3000" + P, "local-name")]
    [DataRow("http://denpa.home.arpa" + P, "local-name")]
    [DataRow("https://denpa.example.jp" + P, "allowed-host")]
    [DataRow("https://DENPA.example.jp" + P, "allowed-host")]
    public async Task 通す(string url, string kind)
    {
        var result = ReturnTarget.Check(url, Allowed);
        Assert.IsNull(result.Error);
        Assert.AreEqual(kind, result.Kind);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("/settings/integrations/niconico/return")]
    [DataRow("https://evil.example" + P)]
    [DataRow("http://denpa.example.jp" + P)] // 名前で届くホストは https だけ
    [DataRow("http://8.8.8.8" + P)]
    [DataRow("http://172.32.0.1" + P)]
    [DataRow("http://169.254.169.254" + P)]
    [DataRow("http://[fe80::1%25eth0]" + P)]
    [DataRow("http://[2001:db8::1]" + P)]
    [DataRow("http://192.168.1.1.nip.io" + P)]
    [DataRow("http://local" + P)]
    [DataRow("http://.local" + P)]
    [DataRow("javascript://192.168.1.1" + P)]
    [DataRow("ftp://192.168.1.1" + P)]
    [DataRow("http://192.168.1.1/")]
    [DataRow("http://192.168.1.1/other")]
    [DataRow("http://192.168.1.1" + P + "/")]
    [DataRow("http://192.168.1.1" + P + "?next=https://evil.example")]
    [DataRow("http://192.168.1.1" + P + "#x")]
    [DataRow("http://user@192.168.1.1" + P)]
    [DataRow("http://evil.example\\@192.168.1.1" + P)]
    [DataRow("http://192.168.1.1 " + P)]
    public async Task 断る(string? url)
    {
        var result = ReturnTarget.Check(url, Allowed);
        Assert.IsNull(result.Url);
        Assert.IsNotNull(result.Error);
    }

    [TestMethod]
    public async Task 組み直した形を使う()
    {
        var result = ReturnTarget.Check("HTTP://0x7f.0.0.1:80/settings/integrations/niconico/./return", Allowed);
        Assert.AreEqual("http://127.0.0.1" + P, result.Url);
    }
}

[TestClass]
public sealed class SettingsTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task シークレットはファイルからも読める()
    {
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, "from-file\n", TestContext.CancellationToken);
            var env = Harness.Env(new() { ["NICONICO_CLIENT_SECRET"] = null, ["NICONICO_CLIENT_SECRET_FILE"] = file });
            var (_, settings) = Harness.Load(env);
            Assert.AreEqual("from-file", settings.ClientSecret);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [TestMethod]
    public async Task リダイレクト_URI_は公開の_origin_から決まる()
    {
        var env = Harness.Env(new() { ["PUBLIC_ORIGIN"] = "https://hub.example.jp/" });
        var (_, settings) = Harness.Load(env);
        Assert.AreEqual("https://hub.example.jp/niconico/callback", settings.RedirectUri);
    }

    [TestMethod]
    [DataRow("PUBLIC_ORIGIN", "http://auth.example.jp")]
    [DataRow("PUBLIC_ORIGIN", "https://auth.example.jp/base")]
    [DataRow("NICONICO_STATE_KEY", "c2hvcnQ=")]
    [DataRow("NICONICO_TOKEN_URL", "http://provider.example/token")]
    [DataRow("NICONICO_TOKEN_AUTH", "private_key_jwt")]
    [DataRow("NICONICO_CLIENT_SECRET", null)]
    [DataRow("TRUSTED_PROXIES", "10.0.0.1/99")]
    [DataRow("NICONICO_LIVE_CHANNELS", null)]
    [DataRow("NICONICO_LIVE_CHANNELS", "jk1")]
    [DataRow("NICONICO_LIVE_CHANNELS", "jk1=ch-a,jk1=ch-b")]
    [DataRow("NICONICO_LIVE_CHANNELS", "jk1=ch/a")]
    [DataRow("NICONICO_LIVE_PROGRAM_URL", "https://provider.example/program")]
    [DataRow("NICONICO_LIVE_WATCH_URL", "http://provider.example/w?p={program}&u={user}")]
    [DataRow("NICONICO_LIVE_PROGRAM_FIELD", "result")]
    [DataRow("NICONICO_USER_AGENT", "denpa\u0001hub")]
    public async Task 誤った設定は名前だけを言って止める(string name, string? value)
    {
        var env = Harness.Env(new() { [name] = value });
        var error = Assert.Throws<SettingsException>(() => Harness.Load(env));
        Assert.Contains(name, error!.Message);
        Assert.DoesNotContain(FakeProvider.ClientSecret, error.Message);
        if (value is not null) Assert.DoesNotContain(value, error.Message);
    }
}
