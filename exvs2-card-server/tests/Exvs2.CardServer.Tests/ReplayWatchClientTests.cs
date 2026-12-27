using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Exvs2.CardServer.Local.Lm;
using Exvs2.CardServer.Local.Logging;
using Exvs2.CardServer.Local.Update;
using Exvs2LmStandin.Replays;
using Xunit;

namespace Exvs2.CardServer.Tests;

public class ReplayWatchClientTests
{
    static string TempDir(string tag)
    {
        var d = Path.Combine(Path.GetTempPath(), $"exvs2-{tag}-" + Guid.NewGuid().ToString("n")[..10]);
        Directory.CreateDirectory(d);
        return d;
    }

    static ushort FreeUdpPort()
    {
        using var u = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return (ushort)((IPEndPoint)u.Client.LocalEndPoint!).Port;
    }

    static byte[] ReplayJson(string name) => JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
    {
        ["format_version"] = 1,
        ["storage"] = new Dictionary<string, object>
        {
            [".data.m_SaveTimeUTC"] = new { type = 4, value = new[] { 1795546311u, 0u } },
            [".data.m_BattleInfo.m_PlayerInfo.[0].m_Name"] = new { type = 7, value = Convert.ToBase64String(Encoding.UTF8.GetBytes(name + "\0\0")) },
        },
    });

    sealed class ViewerHost : ILmExeHost
    {
        public bool Running, Fail;
        public string? First, Work;
        public IReadOnlyList<int> Find(string exePath) => Running ? new[] { 123 } : Array.Empty<int>();
        public int Start(string exePath, string workDir, string arguments = "")
        {
            Assert.Equal(Path.Combine(workDir, LmSettings.OfficialExeName), exePath);
            Assert.Empty(arguments);
            Work = workDir;
            First = ReplayStoreWriter.ListedFiles(workDir).First();
            if (Fail) throw new InvalidOperationException("test launch failure");
            Running = true;
            return 123;
        }
        public void Stop(int pid) { Assert.Equal(123, pid); Assert.True(Running); Running = false; }
        public bool IsRunning(int pid) => Running && pid == 123;
    }

    static LmModule NewLm(string data, string locks, ViewerHost host) => new(data, new LogFeed())
    {
        ExeHost = host,
        Folders = () => new[] { new LmFolderLan("127.0.0.9", "127.0.0.9") },
        LockDir = locks,
        Discovery = false,
        RelayId = "watch-test",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Watch_selects_the_exact_file_before_launch_and_restores_the_standin(bool userClosed)
    {
        var data = TempDir("watch-data");
        var locks = Path.Combine(data, "locks");
        Directory.CreateDirectory(locks);
        try
        {
            var game = Directory.CreateDirectory(Path.Combine(data, "Second game")).FullName;
            File.WriteAllText(Path.Combine(game, LmSettings.OfficialExeName), "fake");
            var writer = new ReplayStoreWriter(game);
            var a = writer.Save(Svd1.Body(ReplayJson("WATCH-A"))).File!;
            var b = writer.Save(Svd1.Body(ReplayJson("WATCH-B"))).File!;
            var before = File.ReadAllBytes(Path.Combine(writer.StoreDir, ReplayStoreWriter.ListFile));
            var host = new ViewerHost();
            await using var lm = NewLm(data, locks, host);
            var s = new LmSettings { Mode = LmMode.Local, LanIp = "127.0.0.9", DetectMs = 0, DiscoveryPort = FreeUdpPort(), SessionPort = FreeUdpPort() };
            await lm.ApplyAsync(s);
            Assert.Equal(LmState.Running, lm.Status().State);
            Assert.Null(await lm.WatchAsync("Second", game, a));
            Assert.Equal(LmMode.Official, lm.Status().Mode);
            Assert.Equal(game, host.Work);
            Assert.Equal(a, host.First);
            Assert.Equal(new[] { a, b }, ReplayStoreWriter.ListedFiles(game));
            Assert.Equal(before, File.ReadAllBytes(Assert.Single(Directory.GetFiles(Path.Combine(data, "replay-backups")))));
            Assert.NotNull(await lm.WatchAsync("Second", game, b));
            Assert.Null(await lm.StopWatchingAsync(onlyIfExited: true));
            Assert.True(host.Running);
            if (userClosed) host.Running = false;
            Assert.Null(await lm.StopWatchingAsync(onlyIfExited: userClosed));
            Assert.False(host.Running);
            Assert.Null(lm.Viewer);
            Assert.Equal(LmMode.Local, lm.Status().Mode);
            Assert.Equal(LmState.Running, lm.Status().State);
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public async Task Watch_indexes_an_orphan_and_restores_off_on_failure_or_stop()
    {
        var data = TempDir("watch-off");
        try
        {
            var host = new ViewerHost { Fail = true };
            await using var lm = NewLm(data, data, host);
            await lm.ApplyAsync(new LmSettings { Mode = LmMode.Off });
            var dir = Directory.CreateDirectory(Path.Combine(data, ReplayStoreWriter.RelativeDir)).FullName;
            const string file = "20261227_095416_00000000.bin";
            var bytes = Svd1.Wrap(Svd1.Body(ReplayJson("WATCH-B")));
            File.WriteAllBytes(Path.Combine(dir, file), bytes);
            Assert.Contains(LmSettings.OfficialExeName, await lm.WatchAsync("Game", data, file));
            File.WriteAllText(Path.Combine(data, LmSettings.OfficialExeName), "fake");
            Assert.NotNull(await lm.WatchAsync("Game", data, file));
            Assert.Equal(file, host.First);
            Assert.Equal(LmMode.Off, lm.Status().Mode);
            Assert.Null(lm.Viewer);
            host.Fail = false;
            Assert.Null(await lm.WatchAsync("Game", data, file));
            Assert.Equal(file, Assert.Single(ReplayStoreWriter.ListedFiles(data)));
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(dir, file)));
            Assert.Null(await lm.StopWatchingAsync());
            Assert.Equal(LmState.Off, lm.Status().State);
            var list = Path.Combine(dir, ReplayStoreWriter.ListFile);
            File.WriteAllText(list, "damaged");
            Assert.NotNull(await lm.WatchAsync("Game", data, file));
            Assert.Equal("damaged", File.ReadAllText(list));
            Assert.False(host.Running);
        }
        finally { Directory.Delete(data, true); }
    }

    [Fact]
    public async Task Watch_api_refuses_an_existing_official_lm_before_changing_the_list()
    {
        await using var c = await TestClient.Start();
        var game = ParityFixtures.GameFolder(c.Dir, "EXVS2IB_V29");
        await c.Post("api/op/games/add", new { path = game, name = "V29" });
        var writer = new ReplayStoreWriter(game);
        var file = writer.Save(Svd1.Body(ReplayJson("WATCH-A"))).File!;
        var first = writer.Save(Svd1.Body(ReplayJson("WATCH-B"))).File!;
        c.Rt.ProcessScan = () => new[] { new Blocker(BlockerKind.Lm, 123, LmSettings.OfficialExeName, "Other") };
        var response = await c.PostRaw("api/op/replays/watch", new { folder = "V29", file });
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Contains("running official LM", await response.Content.ReadAsStringAsync());
        Assert.Equal(first, ReplayStoreWriter.ListedFiles(game).First());
        Assert.Null((await c.Get("api/op/replays/watch"))["watch"]);
    }

    [Fact]
    public void Replays_page_has_one_watch_button_and_a_plain_next_step()
    {
        var js = File.ReadAllText(Path.Combine(Root(), "src", "Exvs2.CardServer", "Web", "wwwroot", "replays.js"));
        Assert.Contains("/api/op/replays/watch", js);
        Assert.Contains("text: on ? \"Stop watching\" : \"Watch\"", js);
        Assert.DoesNotContain("Start one cab", js);
    }

    static string Root()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Exvs2CardServer.sln"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
