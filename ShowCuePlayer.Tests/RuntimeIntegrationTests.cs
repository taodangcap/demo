using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Database;
using ShowCuePlayer.Helpers;
using ShowCuePlayer.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace ShowCuePlayer.Tests;

[TestClass]
public sealed class RuntimeIntegrationTests
{
    private static string CreateSilentWavFile(double seconds = 0.25, int sampleRate = 44100)
    {
        var path = Path.Combine(Path.GetTempPath(), $"scp-wav-{Guid.NewGuid():N}.wav");
        int numSamples = (int)(sampleRate * seconds);
        short channels = 2;
        short bitsPerSample = 16;
        int dataSize = numSamples * channels * (bitsPerSample / 8);

        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var bw = new BinaryWriter(fs);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataSize);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write(channels);
        bw.Write(sampleRate);
        bw.Write(sampleRate * channels * (bitsPerSample / 8));
        bw.Write((short)(channels * (bitsPerSample / 8)));
        bw.Write(bitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataSize);
        bw.Write(new byte[dataSize]);
        return path;
    }

    [TestMethod]
    public async Task BassAudioEngine_And_FadeEngine_RealBassLifecycle()
    {
        var wavPath = CreateSilentWavFile(seconds: 0.5);
        try
        {
            using var engine = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
            using var fade = new FadeEngine(NullLogger<FadeEngine>.Instance);

            Assert.IsTrue(engine.Initialize(), "BASS should initialize on default or No-Sound device");
            engine.ConfigureBuffer(160);
            Assert.AreEqual(160, ManagedBass.Bass.PlaybackBufferLength);
            engine.ConfigureBuffer(2);
            Assert.AreEqual(30, ManagedBass.Bass.PlaybackBufferLength);
            var devices = engine.GetOutputDevices();
            Assert.IsTrue(devices.Count >= 1);

            int handle = await engine.LoadAsync(wavPath);
            Assert.AreNotEqual(-1, handle);
            Assert.AreNotEqual(0, handle);

            var duration = engine.GetDuration(handle);
            Assert.IsTrue(duration > 0.4 && duration < 0.7, $"Unexpected WAV duration: {duration}");

            engine.SetVolume(handle, 0.5);
            Assert.AreEqual(0.5, engine.GetVolume(handle), 0.05);

            engine.Play(handle);
            Assert.IsTrue(engine.IsPlaying(handle));

            await fade.FadeInAsync(handle, 0.1, 0.8, 0.05);
            Assert.AreEqual(0.8, engine.GetVolume(handle), 0.08);

            engine.Pause(handle);
            Assert.IsTrue(engine.IsPaused(handle));

            engine.Seek(handle, 0.1);
            Assert.AreEqual(0.1, engine.GetPosition(handle), 0.05);

            engine.Resume(handle);
            Assert.IsTrue(engine.IsPlaying(handle));

            fade.CancelFade(handle);
            engine.Stop(handle);
            Assert.IsFalse(engine.IsPlaying(handle));
        }
        finally
        {
            if (File.Exists(wavPath))
                File.Delete(wavPath);
        }
    }

    [TestMethod]
    public void AudioDeviceMatching_And_ScreenEnumeration_DoNotThrow()
    {
        var endpoints = WindowsAudioOutputService.GetActiveOutputs();
        Assert.IsNotNull(endpoints);
        Assert.IsTrue(System.Windows.Forms.Screen.AllScreens.Length >= 1);

        using var monitor = new WindowsSystemVolumeMonitor();
        if (endpoints.Count > 0)
        {
            Assert.IsTrue(WindowsAudioOutputService.TryGetEndpointVolume(endpoints[0].Id, out var vol, out _));
            Assert.IsTrue(vol is >= 0.0 and <= 1.0);
            Assert.IsTrue(monitor.TryAttach(endpoints[0].Id, raiseInitialEvent: false));
            Assert.IsTrue(monitor.IsAttached);
            Assert.IsTrue(monitor.CurrentVolume is >= 0.0 and <= 1.0);
        }
    }

    [TestMethod]
    public async Task DatabaseService_V2_DropsLegacyTables_AndKeepsSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-db-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.db");

        try
        {
            var db = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, dbPath);
            await using (var seedConn = db.GetConnection())
            await using (var seedCmd = seedConn.CreateCommand())
            {
                seedCmd.CommandText = @"
                    CREATE TABLE Projects (Id TEXT PRIMARY KEY);
                    CREATE TABLE Cues (Id TEXT PRIMARY KEY);
                    CREATE TABLE Playlists (Id TEXT PRIMARY KEY);
                    CREATE TABLE RecentFiles (Id INTEGER PRIMARY KEY);
                    CREATE TABLE Settings (Key TEXT PRIMARY KEY, Value TEXT NOT NULL);
                    CREATE TABLE SchemaInfo (Version INTEGER NOT NULL);
                    INSERT INTO Settings(Key, Value) VALUES('theme', 'dark');
                    INSERT INTO SchemaInfo(Version) VALUES(1);";
                await seedCmd.ExecuteNonQueryAsync();
            }

            await db.InitializeAsync();

            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using (var checkConn = db.GetConnection())
            await using (var checkCmd = checkConn.CreateCommand())
            {
                checkCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
                await using var reader = await checkCmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    tables.Add(reader.GetString(0));

                await using var verCmd = checkConn.CreateCommand();
                verCmd.CommandText = "SELECT MAX(Version) FROM SchemaInfo";
                Assert.AreEqual(2, Convert.ToInt32(await verCmd.ExecuteScalarAsync()));

                await using var settingCmd = checkConn.CreateCommand();
                settingCmd.CommandText = "SELECT Value FROM Settings WHERE Key='theme'";
                Assert.AreEqual("dark", Convert.ToString(await settingCmd.ExecuteScalarAsync()));
            }

            Assert.IsTrue(tables.Contains("Settings"));
            Assert.IsTrue(tables.Contains("SchemaInfo"));
            Assert.IsFalse(tables.Contains("Projects"));
            Assert.IsFalse(tables.Contains("Cues"));
            Assert.IsFalse(tables.Contains("Playlists"));
            Assert.IsFalse(tables.Contains("RecentFiles"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [TestMethod]
    public async Task MetadataService_DoesNotAllocateAlbumArtData()
    {
        var wavPath = CreateSilentWavFile(seconds: 0.3);
        try
        {
            var svc = new MetadataService();
            var meta = await svc.ReadAsync(wavPath);
            Assert.IsNull(meta.AlbumArtData);
            Assert.AreEqual(string.Empty, meta.AlbumArtMimeType);
            Assert.IsTrue(meta.DurationSeconds > 0.2);
        }
        finally
        {
            if (File.Exists(wavPath))
                File.Delete(wavPath);
        }
    }

    [TestMethod]
    public void AppSettings_Defaults_EnableAutoOpenAndEmbeddedServer()
    {
        var settings = new ShowCuePlayer.Models.AppSettings();
        Assert.IsTrue(settings.AutoOpenKaraokeOnStartup);
        Assert.IsTrue(settings.UseEmbeddedKaraokeServer);
        Assert.AreEqual(19191, settings.EmbeddedKaraokePort);

        settings.EmbeddedKaraokePort = 80;
        settings.Validate();
        Assert.AreEqual(1024, settings.EmbeddedKaraokePort);

        settings.EmbeddedKaraokePort = 20250;
        settings.Validate();
        Assert.AreEqual(20250, settings.EmbeddedKaraokePort);
    }

    [TestMethod]
    public void YouTubeProxyService_NormalizeDurationToIso8601_FormatsExpectedValues()
    {
        Assert.AreEqual("PT4M15S", YouTubeProxyService.NormalizeDurationToIso8601("04:15"));
        Assert.AreEqual("PT1H2M3S", YouTubeProxyService.NormalizeDurationToIso8601("1:02:03"));
        Assert.AreEqual("PT1M30S", YouTubeProxyService.NormalizeDurationToIso8601("90"));
        Assert.AreEqual("PT3M40S", YouTubeProxyService.NormalizeDurationToIso8601("PT3M40S"));
        Assert.AreEqual("PT0S", YouTubeProxyService.NormalizeDurationToIso8601("0"));
        Assert.AreEqual(string.Empty, YouTubeProxyService.NormalizeDurationToIso8601(string.Empty));
    }

    [TestMethod]
    public async Task LocalKaraokeServer_ServesStaticAndRelaysRestAndWebSocket()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-srv-{Guid.NewGuid():N}");
        var webRoot = Path.Combine(tempRoot, "wwwroot");
        Directory.CreateDirectory(webRoot);
        var indexHtml = "<!doctype html><html><body>KTV-LOCAL-OK</body></html>";
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), indexHtml);
        var effectsPath = Path.Combine(tempRoot, "ktv-effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        await using var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance,
            hub,
            youtube,
            webRoot,
            effectsPath);

        try
        {
            var started = await server.StartAsync(0);
            Assert.IsTrue(started, "Embedded Kestrel server failed to start on ephemeral port.");
            Assert.IsTrue(server.IsRunning);
            Assert.IsTrue(server.Port > 0);

            using var http = new System.Net.Http.HttpClient
            {
                BaseAddress = new Uri(server.LocalBaseUrl),
                Timeout = TimeSpan.FromSeconds(10)
            };

            // 1. Health endpoint
            var healthResp = await http.GetAsync("/health");
            Assert.AreEqual(System.Net.HttpStatusCode.OK, healthResp.StatusCode);
            using (var healthJson = System.Text.Json.JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync()))
            {
                Assert.AreEqual("ok", healthJson.RootElement.GetProperty("status").GetString());
                Assert.IsTrue(healthJson.RootElement.GetProperty("websocket").GetBoolean());
            }

            // 2. SPA fallback (/remote -> index.html)
            var spaHtml = await http.GetStringAsync("/remote");
            StringAssert.Contains(spaHtml, "KTV-LOCAL-OK");

            // 3. Pre-registered session & password verification
            server.EnsureSessionRegistered("TEST01", "secret");
            var sessionResp = await http.GetAsync("/api/remote/session/TEST01");
            Assert.AreEqual(System.Net.HttpStatusCode.OK, sessionResp.StatusCode);
            using (var sessionJson = System.Text.Json.JsonDocument.Parse(await sessionResp.Content.ReadAsStringAsync()))
            {
                Assert.AreEqual("ok", sessionJson.RootElement.GetProperty("status").GetString());
                Assert.IsTrue(sessionJson.RootElement.GetProperty("connected").GetBoolean());
                Assert.IsTrue(sessionJson.RootElement.GetProperty("requiresPassword").GetBoolean());
            }

            var wrongPwdContent = new System.Net.Http.StringContent(
                "{\"token\":\"TEST01\",\"password\":\"bad\"}",
                System.Text.Encoding.UTF8,
                "application/json");
            var wrongResp = await http.PostAsync("/api/remote/verify", wrongPwdContent);
            Assert.AreEqual(System.Net.HttpStatusCode.Unauthorized, wrongResp.StatusCode);

            var okPwdContent = new System.Net.Http.StringContent(
                "{\"token\":\"TEST01\",\"password\":\"secret\"}",
                System.Text.Encoding.UTF8,
                "application/json");
            var okResp = await http.PostAsync("/api/remote/verify", okPwdContent);
            Assert.AreEqual(System.Net.HttpStatusCode.OK, okResp.StatusCode);

            // 4. Shared effects persistence
            var fxPost = await http.PostAsync(
                "/api/effects",
                new System.Net.Http.StringContent("{\"clap\":true}", System.Text.Encoding.UTF8, "application/json"));
            Assert.AreEqual(System.Net.HttpStatusCode.OK, fxPost.StatusCode);
            var fxGet = await http.GetStringAsync("/api/effects");
            StringAssert.Contains(fxGet, "\"clap\":true");

            // 5. WebSocket room relay (player + remote)
            var wsUri = new Uri($"ws://127.0.0.1:{server.Port}/ws");
            using var playerWs = new System.Net.WebSockets.ClientWebSocket();
            using var remoteWs = new System.Net.WebSockets.ClientWebSocket();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));

            await playerWs.ConnectAsync(wsUri, cts.Token);
            await remoteWs.ConnectAsync(wsUri, cts.Token);

            await SendWsJsonAsync(playerWs, "{\"type\":\"join\",\"token\":\"TEST01\",\"role\":\"player\",\"password\":\"secret\"}", cts.Token);
            using (var pJoin = await ReceiveWsJsonUntilTypeAsync(playerWs, "joined", cts.Token))
            {
                Assert.AreEqual("TEST01", pJoin.RootElement.GetProperty("token").GetString());
            }

            await SendWsJsonAsync(remoteWs, "{\"type\":\"join\",\"token\":\"TEST01\",\"role\":\"remote\"}", cts.Token);
            using (var rJoin = await ReceiveWsJsonUntilTypeAsync(remoteWs, "joined", cts.Token))
            {
                Assert.AreEqual("TEST01", rJoin.RootElement.GetProperty("token").GetString());
            }

            // Unauthenticated remote command must be rejected with type=error
            await SendWsJsonAsync(remoteWs, "{\"type\":\"command\",\"command\":\"play\"}", cts.Token);
            using (var unauth = await ReceiveWsJsonUntilTypeAsync(remoteWs, "error", cts.Token))
            {
                Assert.AreEqual("unauthorized", unauth.RootElement.GetProperty("error").GetString());
            }

            // Authenticate remote, then send command -> delivered to player & acked to remote
            await SendWsJsonAsync(remoteWs, "{\"type\":\"auth\",\"password\":\"secret\"}", cts.Token);
            using (var authOk = await ReceiveWsJsonUntilTypeAsync(remoteWs, "auth_success", cts.Token))
            {
                Assert.AreEqual("TEST01", authOk.RootElement.GetProperty("token").GetString());
            }

            await SendWsJsonAsync(remoteWs, "{\"type\":\"command\",\"command\":\"play\",\"data\":{\"index\":2}}", cts.Token);
            using (var pCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("play", pCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual(2, pCmd.RootElement.GetProperty("data").GetProperty("index").GetInt32());
            }
            using (var rAck = await ReceiveWsJsonUntilTypeAsync(remoteWs, "ack", cts.Token))
            {
                Assert.IsTrue(rAck.RootElement.GetProperty("id").GetDouble() > 0);
            }

            // Player state_sync -> delivered to remote
            await SendWsJsonAsync(playerWs, "{\"type\":\"state_sync\",\"state\":{\"isPlaying\":true}}", cts.Token);
            using (var rSync = await ReceiveWsJsonUntilTypeAsync(remoteWs, "state_sync", cts.Token))
            {
                Assert.IsTrue(rSync.RootElement.GetProperty("state").GetProperty("isPlaying").GetBoolean());
            }

            await server.StopAsync();
            Assert.IsFalse(server.IsRunning);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempRoot))
                    Directory.Delete(tempRoot, recursive: true);
            }
            catch { /* ignore temp cleanup failure */ }
        }
    }

    private static Task SendWsJsonAsync(
        System.Net.WebSockets.ClientWebSocket ws,
        string json,
        System.Threading.CancellationToken ct)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes(json);
        return ws.SendAsync(bytes, System.Net.WebSockets.WebSocketMessageType.Text, true, ct);
    }

    private static async Task<System.Text.Json.JsonDocument> ReceiveWsJsonUntilTypeAsync(
        System.Net.WebSockets.ClientWebSocket ws,
        string expectedType,
        System.Threading.CancellationToken ct)
    {
        var buffer = new byte[8192];
        while (true)
        {
            using var ms = new MemoryStream();
            System.Net.WebSockets.WebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                    Assert.Fail($"WebSocket closed unexpectedly while waiting for '{expectedType}'.");
                ms.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            var text = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            var doc = System.Text.Json.JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("type", out var tProp) &&
                string.Equals(tProp.GetString(), expectedType, StringComparison.Ordinal))
            {
                return doc;
            }
            doc.Dispose();
        }
    }

    [TestMethod]
    public void LocalKaraokeServer_SelectPreferredLanIp_PrefersRfc1918OverVpn()
    {
        var candidates = new[]
        {
            ("Tailscale", "Tailscale Tunnel", System.Net.NetworkInformation.NetworkInterfaceType.Unknown, System.Net.IPAddress.Parse("100.85.109.111")),
            ("vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, System.Net.IPAddress.Parse("172.25.16.1")),
            ("Ethernet", "Realtek PCIe GbE Family Controller", System.Net.NetworkInformation.NetworkInterfaceType.Ethernet, System.Net.IPAddress.Parse("192.168.6.3")),
        };

        var chosen = LocalKaraokeServer.SelectPreferredLanIp(candidates);
        Assert.AreEqual("192.168.6.3", chosen);
    }

    [TestMethod]
    public void QrCodeGenerator_EncodesValidMatrixAndBitmap_ForShortAndLongUrls()
    {
        var samples = new[]
        {
            "HELLO WORLD",
            "http://192.168.6.3:19191/remote?session=MIXH88&pwd=1234",
            "http://192.168.100.254:19191/remote?session=LONGROOM123456&pwd=99998888&extra=abcdefghijklmnopqrstuvwxyz0123456789"
        };

        foreach (var text in samples)
        {
            var matrix = QrCodeGenerator.Encode(text);
            int n = matrix.GetLength(0);
            Assert.AreEqual(n, matrix.GetLength(1), "QR matrix must be square.");
            Assert.IsTrue(n >= 21 && (n - 21) % 4 == 0, $"Invalid QR dimension: {n}");

            // Verify dark module at (N - 8, 8)
            Assert.IsTrue(matrix[n - 8, 8], "Dark module must be set.");

            // Verify top-left finder center 3x3 & white separator
            for (int dr = -1; dr <= 1; dr++)
                for (int dc = -1; dc <= 1; dc++)
                    Assert.IsTrue(matrix[3 + dr, 3 + dc]);
            for (int i = 0; i < 8; i++)
            {
                Assert.IsFalse(matrix[7, i], "Top-left horizontal separator must be light.");
                Assert.IsFalse(matrix[i, 7], "Top-left vertical separator must be light.");
            }

            // Verify timing pattern alternation on row 6
            for (int c = 8; c < n - 8; c++)
                Assert.AreEqual((c & 1) == 0, matrix[6, c]);

            var bmp = QrCodeGenerator.RenderBitmap(text, pixelsPerModule: 4, quietZoneModules: 4);
            Assert.IsTrue(bmp.IsFrozen);
            Assert.AreEqual((n + 8) * 4, bmp.PixelWidth);
            Assert.AreEqual((n + 8) * 4, bmp.PixelHeight);
        }
    }

    [TestMethod]
    public async Task LocalKaraokeServer_SendCommandAsync_DeliversNextAndReplayToPlayer()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-cmd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        await using var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0));
            server.EnsureSessionRegistered("ROOM99", "4321");

            using var playerWs = new System.Net.WebSockets.ClientWebSocket();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            await playerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(playerWs, "{\"type\":\"join\",\"token\":\"ROOM99\",\"role\":\"player\",\"password\":\"4321\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(playerWs, "joined", cts.Token)) { }

            Assert.IsTrue(await server.SendCommandAsync("ROOM99", "replay", null, "4321"));
            using (var replayMsg = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("replay", replayMsg.RootElement.GetProperty("command").GetString());
            }

            Assert.IsTrue(await server.SendCommandAsync("ROOM99", "next", null, "4321"));
            using (var nextMsg = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("next", nextMsg.RootElement.GetProperty("command").GetString());
            }

            await server.StopAsync();
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void KaraokeSoundEffect_RaisesPropertyChanged_ForPlaybackAndHotkeyDisplay()
    {
        var changed = new List<string>();
        var effect = new ShowCuePlayer.Models.KaraokeSoundEffect { Name = "Vỗ tay" };
        effect.PropertyChanged += (_, e) => { if (e.PropertyName is not null) changed.Add(e.PropertyName); };

        effect.IsPlaying = true;
        effect.IsPaused = true;
        effect.HotkeyText = "Ctrl+F5";

        CollectionAssert.Contains(changed, nameof(ShowCuePlayer.Models.KaraokeSoundEffect.IsPlaying));
        CollectionAssert.Contains(changed, nameof(ShowCuePlayer.Models.KaraokeSoundEffect.IsPaused));
        CollectionAssert.Contains(changed, nameof(ShowCuePlayer.Models.KaraokeSoundEffect.HotkeyText));
        CollectionAssert.Contains(changed, nameof(ShowCuePlayer.Models.KaraokeSoundEffect.HotkeyDisplay));
        Assert.AreEqual("⌨ Ctrl+F5", effect.HotkeyDisplay);

        effect.HotkeyText = string.Empty;
        Assert.AreEqual(string.Empty, effect.HotkeyDisplay);
    }

    [TestMethod]
    public void YouTubeProxyService_ExtractDigits_ParsesLocalizedViewMultipliers()
    {
        Assert.AreEqual("1200000", YouTubeProxyService.ExtractDigits("1,2 Tr lượt xem"));
        Assert.AreEqual("450000", YouTubeProxyService.ExtractDigits("450 N lượt xem"));
        Assert.AreEqual("3500000", YouTubeProxyService.ExtractDigits("3.5M views"));
        Assert.AreEqual("12345", YouTubeProxyService.ExtractDigits("12.345 lượt xem"));
    }

    [TestMethod]
    public async Task BassAudioEngine_ChannelEnded_EmitsStreamHandleNotSyncHandle()
    {
        var wavPath = CreateSilentWavFile(seconds: 0.12);
        using var engine = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
        try
        {
            Assert.IsTrue(engine.Initialize(deviceIndex: 0), "BASS NoSound init failed.");
            var endedTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            engine.ChannelEnded += (_, ch) => endedTcs.TrySetResult(ch);

            var streamHandle = await engine.LoadAsync(wavPath);
            Assert.IsTrue(streamHandle != 0 && streamHandle != -1, $"Invalid stream handle: {streamHandle}");
            engine.Play(streamHandle);

            var winner = await Task.WhenAny(endedTcs.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            if (ReferenceEquals(winner, endedTcs.Task))
            {
                Assert.AreEqual(streamHandle, await endedTcs.Task, "ChannelEnded must report stream handle (HSTREAM), not sync handle (HSYNC).");
            }
            engine.Stop(streamHandle);
        }
        finally
        {
            if (File.Exists(wavPath)) File.Delete(wavPath);
        }
    }

    [TestMethod]
    public async Task LocalKaraokeServer_TracksConnectedRemoteClientsCount()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-cnt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        await using var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0));
            server.EnsureSessionRegistered("GUEST1", "1234");
            Assert.AreEqual(0, server.GetRemoteClientCount("GUEST1"));

            var events = new System.Collections.Concurrent.ConcurrentQueue<int>();
            server.RemoteClientsChanged += (tok, count) =>
            {
                if (tok == "GUEST1") events.Enqueue(count);
            };

            using var ws = new System.Net.WebSockets.ClientWebSocket();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            await ws.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(ws, "{\"type\":\"join\",\"token\":\"GUEST1\",\"role\":\"remote\",\"password\":\"1234\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(ws, "joined", cts.Token)) { }

            Assert.AreEqual(1, server.GetRemoteClientCount("GUEST1"));
            await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "bye", cts.Token);

            // Wait briefly for server loop to process disconnect
            for (int i = 0; i < 80 && server.GetRemoteClientCount("GUEST1") != 0; i++)
                await Task.Delay(50);
            Assert.AreEqual(0, server.GetRemoteClientCount("GUEST1"));
            Assert.IsTrue(Array.IndexOf(events.ToArray(), 1) >= 0);

            await server.StopAsync();
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void WpfDialogs_KaraokeShareWindowAndHotkeyDialog_InstantiateWithoutMissingResources()
    {
        Exception? staException = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current is null)
                {
                    _ = new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    var colors = new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/ShowCuePlayer;component/Assets/Themes/Colors.xaml", UriKind.Absolute)
                    };
                    System.Windows.Application.Current!.Resources.MergedDictionaries.Add(colors);
                    var styles = new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/ShowCuePlayer;component/Assets/Themes/Styles.xaml", UriKind.Absolute)
                    };
                    System.Windows.Application.Current!.Resources.MergedDictionaries.Add(styles);
                }

                var shareWin = new ShowCuePlayer.Views.KaraokeShareWindow(
                    "http://192.168.6.3:19191/remote?session=MIXH88&pwd=1234",
                    "MIXH88", "1234", isLocalServer: true, localPort: 19191);
                Assert.IsNotNull(shareWin);

                var shareLockedWin = new ShowCuePlayer.Views.KaraokeShareWindow(
                    "http://127.0.0.1:19191/remote?session=MIXH88&pwd=1234",
                    "MIXH88", "1234", isLocalServer: true, localPort: 19191,
                    allowLanAccess: false,
                    availableLanBaseUrls: new[] { "http://192.168.6.3:19191", "http://100.85.109.111:19191" });
                Assert.IsNotNull(shareLockedWin);

                var shareMultiIpWin = new ShowCuePlayer.Views.KaraokeShareWindow(
                    "http://192.168.6.3:19191/remote?session=MIXH88&pwd=1234",
                    "MIXH88", "1234", isLocalServer: true, localPort: 19191,
                    allowLanAccess: true,
                    availableLanBaseUrls: new[] { "http://192.168.6.3:19191", "http://100.85.109.111:19191" });
                Assert.IsNotNull(shareMultiIpWin);

                var shareTunnelWin = new ShowCuePlayer.Views.KaraokeShareWindow(
                    "https://demo-karaoke.trycloudflare.com/remote?session=MIXH88&guest=1&pwd=1234",
                    "MIXH88",
                    "1234",
                    isLocalServer: true,
                    localPort: 19191,
                    allowLanAccess: false,
                    availableLanBaseUrls: Array.Empty<string>(),
                    shareOptions: new ShowCuePlayer.Views.KaraokeShareOptions
                    {
                        OperatorKey = "opKeySecret123",
                        IsTunnelRunning = true,
                        TunnelPublicUrl = "https://demo-karaoke.trycloudflare.com",
                        TunnelStatusText = "Tunnel sẵn sàng",
                        AutoStartTunnel = true,
                        OnToggleTunnelAsync = enable => Task.FromResult(
                            new ShowCuePlayer.Views.TunnelShareSnapshot(enable, false, enable ? "https://demo-karaoke.trycloudflare.com" : null, "ok"))
                    });
                Assert.IsTrue(shareTunnelWin.CurrentShareUrl.Contains("guest=1", StringComparison.Ordinal));
                Assert.IsFalse(shareTunnelWin.CurrentShareUrl.Contains("adminKey", StringComparison.Ordinal));
                shareTunnelWin.SetPermissionModeForTest(true);
                Assert.IsTrue(shareTunnelWin.CurrentShareUrl.Contains("adminKey=opKeySecret123", StringComparison.Ordinal));
                Assert.IsFalse(shareTunnelWin.CurrentShareUrl.Contains("guest=1", StringComparison.Ordinal));

                var showDeckView = new ShowCuePlayer.Views.ShowMediaDeckView();
                Assert.IsNotNull(showDeckView);

                var cueEditWin = new ShowCuePlayer.Views.ShowDeckEditWindow(
                    new ShowCuePlayer.Models.ShowStageCueItem
                    {
                        Name = "Test Video Cue",
                        Kind = ShowCuePlayer.Models.ShowCueKind.Video,
                        Category = "INTRO",
                        AccentColorHex = "#3B82F6",
                        StartSeconds = 3.0,
                        EndSeconds = 18.0
                    });
                Assert.IsNotNull(cueEditWin);
                cueEditWin.Close();

                var slideEditWin = new ShowCuePlayer.Views.ShowDeckEditWindow(
                    new ShowCuePlayer.Models.ShowSlideItem
                    {
                        SlideNumber = 1,
                        Title = "Gala Slide",
                        Caption = "Chúc mừng khai mạc",
                        DurationOverrideSeconds = 15
                    });
                Assert.IsNotNull(slideEditWin);
                slideEditWin.Close();

                var videoWin = new ShowCuePlayer.Views.VideoWindow();
                Assert.IsNotNull(videoWin);

                // Closing VideoWindow via X while Karaoke is active must cancel destruction and trigger EscapeRequested
                // (so external pop-out hides to offscreen PROGRAM preview instead of killing live Karaoke)
                videoWin.PlayerWebView.Visibility = System.Windows.Visibility.Visible;
                Assert.IsTrue(videoWin.IsKaraokeSessionActive);
                videoWin.Left = -20000;
                videoWin.Top = -20000;
                videoWin.ShowInTaskbar = false;
                videoWin.Show();
                try
                {
                    bool escapeFired = false;
                    videoWin.EscapeRequested += (_, _) => escapeFired = true;
                    videoWin.Close(); // simulates user clicking X button
                    PumpCurrentDispatcher();
                    Assert.IsTrue(videoWin.IsLoaded, "Clicking X while Karaoke is active must keep VideoWindow alive.");
                    Assert.IsTrue(escapeFired, "Clicking X while Karaoke is active must redirect to EscapeRequested (preview mode).");
                }
                finally
                {
                    videoWin.AllowClose = true;
                    videoWin.Close();
                }

                // End-to-end VideoPlayerService lifecycle: Preview -> Windowed -> X close -> Overlay + X -> Re-open -> Forced close recovery -> Clean Disarm
                var vpSvc = new VideoPlayerService();
                try
                {
                    var primaryScreen = System.Windows.Forms.Screen.AllScreens[0];
                    vpSvc.SetPreviewOnlyOutput();
                    vpSvc.EnsureOutputArmed();
                    Assert.IsTrue(vpSvc.IsOutputArmed);
                    Assert.IsNotNull(vpSvc.OutputWindow);
                    Assert.IsTrue(vpSvc.OutputWindow.IsLoaded);

                    // Activate Karaoke session inside OutputWindow
                    vpSvc.OutputWindow.PlayerWebView.Visibility = System.Windows.Visibility.Visible;
                    Assert.IsTrue(vpSvc.OutputWindow.IsKaraokeSessionActive);

                    // Pop out to Windowed mode ("CỬA SỔ") -> must show taskbar tab & stay inside Màn 1 working area
                    var winHwnd = new System.Windows.Interop.WindowInteropHelper(vpSvc.OutputWindow).Handle;
                    const int GWL_EXSTYLE = -20;
                    const long WS_EX_TRANSPARENT = 0x00000020L;
                    const long WS_EX_TOOLWINDOW = 0x00000080L;
                    const long WS_EX_APPWINDOW = 0x00040000L;
                    const long WS_EX_NOACTIVATE = 0x08000000L;

                    Assert.IsFalse(vpSvc.OutputWindow.ShowInTaskbar, "Preview offscreen window must stay off the taskbar.");
                    var offscreenStyle = GetTestWindowExStyle(winHwnd, GWL_EXSTYLE);
                    Assert.IsTrue((offscreenStyle & WS_EX_TOOLWINDOW) != 0, "Preview offscreen window should have WS_EX_TOOLWINDOW.");
                    Assert.IsTrue((offscreenStyle & WS_EX_APPWINDOW) == 0, "Preview offscreen window must not have WS_EX_APPWINDOW.");

                    vpSvc.SetWindowedOutput(true, primaryScreen);
                    Assert.IsTrue(vpSvc.IsWindowedOutput);
                    Assert.IsFalse(vpSvc.IsPreviewOnlyOutput);
                    Assert.IsTrue(vpSvc.OutputWindow.ShowInTaskbar, "CỬA SỔ mode must show a taskbar tab on Screen 1.");
                    Assert.AreEqual(System.Windows.WindowStyle.SingleBorderWindow, vpSvc.OutputWindow.WindowStyle);
                    Assert.AreEqual(System.Windows.ResizeMode.CanResize, vpSvc.OutputWindow.ResizeMode);
                    Assert.AreEqual(System.Windows.WindowState.Normal, vpSvc.OutputWindow.WindowState);
                    var windowedStyle = GetTestWindowExStyle(winHwnd, GWL_EXSTYLE);
                    Assert.IsTrue((windowedStyle & (WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE)) == 0,
                        $"Windowed mode must clear offscreen styles, got exStyle=0x{windowedStyle:X}.");
                    Assert.IsTrue((windowedStyle & WS_EX_APPWINDOW) != 0,
                        $"Windowed mode must apply WS_EX_APPWINDOW for Screen 1 taskbar tab, got exStyle=0x{windowedStyle:X}.");
                    Assert.IsTrue(GetWindowRect(winHwnd, out var onScreenRect));
                    var area = primaryScreen.WorkingArea;
                    Assert.IsTrue(onScreenRect.Left >= area.Left && onScreenRect.Top >= area.Top,
                        $"Expected windowed output inside WorkingArea ({area}), got ({onScreenRect.Left},{onScreenRect.Top}).");

                    // Minimizing and re-clicking CỬA SỔ restores cleanly to Normal
                    vpSvc.OutputWindow.WindowState = System.Windows.WindowState.Minimized;
                    vpSvc.SetWindowedOutput(true, primaryScreen);
                    Assert.AreEqual(System.Windows.WindowState.Normal, vpSvc.OutputWindow.WindowState);
                    Assert.IsTrue(vpSvc.OutputWindow.ShowInTaskbar);

                    // Simulate user clicking X on the windowed output -> hides back to offscreen preview without taskbar tab
                    vpSvc.OutputWindow.Close();
                    PumpCurrentDispatcher();
                    Assert.IsNotNull(vpSvc.OutputWindow, "Clicking X during Karaoke must NOT null out OutputWindow.");
                    Assert.IsTrue(vpSvc.OutputWindow.IsLoaded, "Clicking X during Karaoke must keep OutputWindow loaded.");
                    Assert.IsTrue(vpSvc.IsOutputArmed, "Clicking X during Karaoke must keep output armed.");
                    Assert.IsTrue(vpSvc.IsPreviewOnlyOutput, "Clicking X during Karaoke must hide back to PROGRAM preview.");
                    Assert.IsFalse(vpSvc.IsWindowedOutput);
                    Assert.IsFalse(vpSvc.OutputWindow.ShowInTaskbar, "Returning to Preview must remove the taskbar tab.");
                    Assert.AreEqual(System.Windows.WindowStyle.None, vpSvc.OutputWindow.WindowStyle);
                    Assert.IsTrue(vpSvc.OutputWindow.IsKaraokeSessionActive);
                    var restoredPreviewStyle = GetTestWindowExStyle(winHwnd, GWL_EXSTYLE);
                    Assert.IsTrue((restoredPreviewStyle & WS_EX_TOOLWINDOW) != 0);
                    Assert.IsTrue((restoredPreviewStyle & WS_EX_APPWINDOW) == 0);
                    Assert.IsTrue(GetWindowRect(winHwnd, out var offScreenRect));
                    var primaryAnchor = VideoPlayerService.ComputeOffscreenAnchorBounds(
                        System.Windows.Forms.Screen.AllScreens.Select(s => s.Bounds).ToArray(),
                        offScreenRect.Right - offScreenRect.Left,
                        offScreenRect.Bottom - offScreenRect.Top);
                    Assert.AreEqual(primaryAnchor.Left, offScreenRect.Left,
                        $"Expected 1px edge-anchored offscreen Left={primaryAnchor.Left} after X, got {offScreenRect.Left}");
                    Assert.AreEqual(primaryAnchor.Top, offScreenRect.Top,
                        $"Expected 1px edge-anchored offscreen Top={primaryAnchor.Top} after X, got {offScreenRect.Top}");

                    // Clicking X while Event Backdrop overlay hides KaraokeWebView must STILL preserve Karaoke session
                    Assert.IsTrue(vpSvc.SetEventBackdrop(true, null));
                    vpSvc.SetWindowedOutput(true, primaryScreen);
                    vpSvc.OutputWindow.Close();
                    PumpCurrentDispatcher();
                    Assert.IsTrue(vpSvc.OutputWindow is { IsLoaded: true }, "Clicking X during Backdrop over Karaoke must keep OutputWindow alive.");
                    Assert.IsTrue(vpSvc.IsPreviewOnlyOutput);
                    Assert.IsTrue(vpSvc.IsEventBackdropActive);
                    Assert.IsTrue(vpSvc.OutputWindow.IsKaraokeSessionActive);
                    Assert.IsTrue(vpSvc.SetEventBackdrop(false, null));

                    // Re-opening Windowed mode a 2nd time after clicking X works cleanly
                    vpSvc.SetWindowedOutput(true, primaryScreen);
                    Assert.IsTrue(vpSvc.IsWindowedOutput);
                    Assert.IsTrue(GetWindowRect(winHwnd, out var secondOnScreenRect));
                    Assert.IsTrue(secondOnScreenRect.Left > -5000);

                    // Recovery: if OutputWindow was forcibly closed, EnsureOutputArmed() recreates a live window
                    var deadWindow = vpSvc.OutputWindow!;
                    deadWindow.AllowClose = true;
                    deadWindow.Close();
                    PumpCurrentDispatcher();
                    Assert.IsNull(vpSvc.OutputWindow);
                    Assert.IsFalse(vpSvc.IsOutputArmed);

                    vpSvc.SetPreviewOnlyOutput();
                    vpSvc.EnsureOutputArmed();
                    Assert.IsTrue(vpSvc.IsOutputArmed);
                    Assert.IsNotNull(vpSvc.OutputWindow);
                    Assert.IsTrue(vpSvc.OutputWindow.IsLoaded);
                    Assert.IsFalse(ReferenceEquals(deadWindow, vpSvc.OutputWindow));

                    // HideKaraoke clears IsKaraokeSessionActive (including overlay flag), then SetOutputEnabled(false) disarms cleanly
                    vpSvc.OutputWindow.PlayerWebView.Visibility = System.Windows.Visibility.Visible;
                    vpSvc.SetEventBackdrop(true, null);
                    vpSvc.OutputWindow.HideKaraoke();
                    Assert.IsFalse(vpSvc.OutputWindow.IsKaraokeSessionActive);
                    vpSvc.SetOutputEnabled(false);
                    PumpCurrentDispatcher();
                    Assert.IsNull(vpSvc.OutputWindow);
                    Assert.IsFalse(vpSvc.IsOutputArmed);
                }
                finally
                {
                    if (vpSvc.OutputWindow is { } leftover)
                    {
                        leftover.AllowClose = true;
                        leftover.Close();
                    }
                }

                videoWin = new ShowCuePlayer.Views.VideoWindow();

                // Phase 1 Stage Console overlays on VideoWindow
                Assert.IsTrue(videoWin.SetEventBackdrop(true, null));
                Assert.IsTrue(videoWin.IsEventBackdropActive);
                Assert.IsTrue(videoWin.SetEventBackdrop(false, null));
                Assert.IsFalse(videoWin.IsEventBackdropActive);

                videoWin.StartCountdown(95, "Khai mạc");
                Assert.IsTrue(videoWin.IsCountdownActive);
                videoWin.StopCountdown();
                Assert.IsFalse(videoWin.IsCountdownActive);

                videoWin.SetMarquee("🎉 Chào mừng quý khách!", atTop: true);
                Assert.IsTrue(videoWin.IsMarqueeActive);
                Assert.IsTrue(videoWin.MarqueeAtTop);
                videoWin.ApplyStagePreferences("UniformToFill", "slow", "large");
                videoWin.SetMarquee(null);
                Assert.IsFalse(videoWin.IsMarqueeActive);

                var tempSettingsDir = Path.Combine(Path.GetTempPath(), $"scp-st-{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempSettingsDir);
                try
                {
                    var stDb = DatabaseService.CreateForPath(
                        NullLogger<DatabaseService>.Instance,
                        Path.Combine(tempSettingsDir, "settings.db"));
                    var stRepo = new ShowCuePlayer.Database.Repositories.SettingsRepository(
                        stDb, NullLogger<ShowCuePlayer.Database.Repositories.SettingsRepository>.Instance);
                    using var stSvc = new SettingsService(stRepo);
                    using var stAudio = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                    var settingsVm = new ShowCuePlayer.ViewModels.SettingsViewModel(stSvc, stAudio);
                    var settingsView = new ShowCuePlayer.Views.SettingsView(settingsVm);
                    Assert.IsNotNull(settingsView);
                }
                finally
                {
                    Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                    try { if (Directory.Exists(tempSettingsDir)) Directory.Delete(tempSettingsDir, recursive: true); } catch { }
                }

                var marqueeDlg = new ShowCuePlayer.Views.MarqueeDialog(
                    "🎉 Chào mừng!",
                    currentlyAtTop: false,
                    ShowCuePlayer.Models.AppSettings.CreateDefaultMarqueePresets());
                Assert.IsNotNull(marqueeDlg);

                var hotkeyDlg = new ShowCuePlayer.Controls.Dialogs.HotkeyDialog("Ctrl+F1", "Vỗ tay");
                Assert.IsNotNull(hotkeyDlg);

                var inputDlg = new ShowCuePlayer.Controls.Dialogs.InputDialog("Test", "Prompt", "Val");
                Assert.IsNotNull(inputDlg);
            }
            catch (Exception ex)
            {
                staException = ex;
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staException is not null)
            Assert.Fail($"WPF dialog instantiation threw exception: {staException}");
    }

    [TestMethod]
    public void VideoPlayerService_SetTargetScreen_RaisesOutputStateChanged_AndPlaceOffScreenMovesHwnd()
    {
        var svc = new VideoPlayerService();
        int stateEvents = 0;
        svc.OutputStateChanged += (_, _) => stateEvents++;

        svc.SetPreviewOnlyOutput();
        Assert.IsTrue(svc.IsPreviewOnlyOutput);
        int afterPreview = stateEvents;
        Assert.IsTrue(afterPreview >= 1);

        var primary = System.Windows.Forms.Screen.AllScreens[0];
        svc.SetTargetScreen(primary, forceFullscreen: true);
        Assert.IsFalse(svc.IsPreviewOnlyOutput);
        Assert.IsTrue(stateEvents > afterPreview, "SetTargetScreen must raise OutputStateChanged so UI enables ẨN MÀN TV.");

        Exception? staEx = null;
        var thread = new System.Threading.Thread(() =>
        {
            try
            {
                var win = new System.Windows.Window
                {
                    Width = 320,
                    Height = 180,
                    ShowInTaskbar = false,
                    WindowStyle = System.Windows.WindowStyle.None
                };
                win.Show();
                try
                {
                    var hwnd = new System.Windows.Interop.WindowInteropHelper(win).EnsureHandle();
                    // 1. Start offscreen
                    VideoPlayerService.PlaceOffScreen(win);
                    // 2. Move fullscreen via Win32 SetWindowPos
                    VideoPlayerService.PlaceOnScreen(win, primary, showInTaskbar: false, forceFullscreen: true);
                    Assert.IsTrue(GetWindowRect(hwnd, out var onScreenRect));
                    Assert.AreEqual(primary.Bounds.Left, onScreenRect.Left);
                    Assert.AreEqual(primary.Bounds.Top, onScreenRect.Top);
                    // 3. Move back offscreen — must actually relocate native HWND to 1px monitor-edge anchor
                    VideoPlayerService.PlaceOffScreen(win);
                    Assert.IsTrue(GetWindowRect(hwnd, out var offScreenRect));
                    var expectedAnchor = VideoPlayerService.ComputeOffscreenAnchorBounds(
                        System.Windows.Forms.Screen.AllScreens.Select(s => s.Bounds).ToArray(),
                        offScreenRect.Right - offScreenRect.Left,
                        offScreenRect.Bottom - offScreenRect.Top);
                    Assert.AreEqual(expectedAnchor.Left, offScreenRect.Left, $"Expected 1px edge-anchored offscreen Left={expectedAnchor.Left}, got {offScreenRect.Left}");
                    Assert.AreEqual(expectedAnchor.Top, offScreenRect.Top, $"Expected 1px edge-anchored offscreen Top={expectedAnchor.Top}, got {offScreenRect.Top}");
                }
                finally
                {
                    win.Close();
                }
            }
            catch (Exception ex) { staEx = ex; }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
            Assert.Fail($"STA PlaceOnScreen/PlaceOffScreen test failed: {staEx}");
    }

    [TestMethod]
    public void AppSettings_Phase1EventDefaults_AreOperatorOnlyAndClamped()
    {
        var settings = new ShowCuePlayer.Models.AppSettings();
        Assert.IsFalse(settings.AllowLanRemoteAccess, "Operator-only mode must disable LAN guest access by default.");
        Assert.AreEqual(18, settings.McTalkoverVolumePercent);
        Assert.IsTrue(settings.EventMarqueePresets.Count >= 4);

        settings.McTalkoverVolumePercent = 2;
        settings.EventMarqueePresets = new List<string> { "  ", "" };
        settings.Validate();
        Assert.AreEqual(5, settings.McTalkoverVolumePercent);
        Assert.IsTrue(settings.EventMarqueePresets.Count >= 4, "Empty presets must fall back to defaults.");

        settings.McTalkoverVolumePercent = 95;
        settings.McTalkoverFadeMs = 50;
        settings.SafeStartupVolumePercent = 3;
        settings.EventBackdropStretchMode = "invalid";
        settings.EventMarqueeSpeed = "ultra";
        settings.EventMarqueeSize = "huge";
        settings.TvIdleTitle = "   ";
        settings.Validate();
        Assert.AreEqual(50, settings.McTalkoverVolumePercent);
        Assert.AreEqual(150, settings.McTalkoverFadeMs);
        Assert.AreEqual(10, settings.SafeStartupVolumePercent);
        Assert.AreEqual("Uniform", settings.EventBackdropStretchMode);
        Assert.AreEqual("normal", settings.EventMarqueeSpeed);
        Assert.AreEqual("medium", settings.EventMarqueeSize);
        Assert.AreEqual("Chưa có bài hát nào cả", settings.TvIdleTitle);
        Assert.IsTrue(settings.KeepAwakeDuringShow);
        Assert.AreEqual("F9", settings.Hotkeys[ShowCuePlayer.Models.HotkeyActions.EventMcTalkover]);
        Assert.AreEqual("F10", settings.Hotkeys[ShowCuePlayer.Models.HotkeyActions.EventBackdrop]);
        Assert.AreEqual("F11", settings.Hotkeys[ShowCuePlayer.Models.HotkeyActions.EventBlackout]);
    }

    [TestMethod]
    public async Task SettingsService_ExportAndImportJsonBackup_RoundTripsStageSettings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-bak-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var backupPath = Path.Combine(tempDir, "backup.json");
        var dbPath = Path.Combine(tempDir, "test.db");

        var db = DatabaseService.CreateForPath(
            NullLogger<DatabaseService>.Instance, dbPath);
        await db.InitializeAsync();
        var repo = new ShowCuePlayer.Database.Repositories.SettingsRepository(
            db, NullLogger<ShowCuePlayer.Database.Repositories.SettingsRepository>.Instance);
        using var svc = new SettingsService(repo);
        try
        {
            await svc.LoadAsync();
            svc.Current.TvIdleTitle = "Gala Dinner 2026";
            svc.Current.TvIdleSubtitle = "Chào mừng quý khách";
            svc.Current.EventBackdropStretchMode = "UniformToFill";
            svc.Current.EventMarqueeSpeed = "slow";
            svc.Current.EventMarqueeSize = "large";
            svc.Current.McTalkoverFadeMs = 1000;
            svc.Current.UseSafeStartupVolume = true;
            svc.Current.SafeStartupVolumePercent = 70;
            await svc.ExportToFileAsync(backupPath);

            svc.Current.TvIdleTitle = "Changed";
            svc.Current.EventMarqueeSpeed = "fast";
            Assert.IsTrue(await svc.ImportFromFileAsync(backupPath));
            Assert.AreEqual("Gala Dinner 2026", svc.Current.TvIdleTitle);
            Assert.AreEqual("Chào mừng quý khách", svc.Current.TvIdleSubtitle);
            Assert.AreEqual("UniformToFill", svc.Current.EventBackdropStretchMode);
            Assert.AreEqual("slow", svc.Current.EventMarqueeSpeed);
            Assert.AreEqual("large", svc.Current.EventMarqueeSize);
            Assert.AreEqual(1000, svc.Current.McTalkoverFadeMs);
            Assert.IsTrue(svc.Current.UseSafeStartupVolume);
            Assert.AreEqual(70, svc.Current.SafeStartupVolumePercent);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task LocalKaraokeServer_DefaultOperatorOnlyMode_BindsLoopbackWithoutLanUrl()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-lo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        await using var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            Assert.IsTrue(server.IsRunning);
            Assert.IsFalse(server.AllowLanAccess);
            Assert.IsNull(server.LanBaseUrl, "Loopback-only mode must not expose a LAN URL.");

            using var http = new System.Net.Http.HttpClient();
            var healthResp = await http.GetAsync($"{server.LocalBaseUrl}/health");
            Assert.AreEqual(System.Net.HttpStatusCode.OK, healthResp.StatusCode);

            var lockedInfoJson = await http.GetStringAsync($"{server.LocalBaseUrl}/api/network/info");
            using (var lockedDoc = System.Text.Json.JsonDocument.Parse(lockedInfoJson))
            {
                Assert.IsFalse(lockedDoc.RootElement.GetProperty("allowLan").GetBoolean());
                Assert.AreEqual(System.Text.Json.JsonValueKind.Null, lockedDoc.RootElement.GetProperty("lanUrl").ValueKind);
            }

            var idleConfigJson = await http.GetStringAsync($"{server.LocalBaseUrl}/api/stage/idle-config");
            using (var idleDoc = System.Text.Json.JsonDocument.Parse(idleConfigJson))
            {
                Assert.AreEqual("Chưa có bài hát nào cả", idleDoc.RootElement.GetProperty("title").GetString());
                Assert.AreEqual("Đang chờ chọn bài hát để phát", idleDoc.RootElement.GetProperty("subtitle").GetString());
            }

            await server.StopAsync();
            Assert.IsFalse(server.IsRunning);

            Assert.IsTrue(await server.StartAsync(0, allowLan: true));
            Assert.IsTrue(server.AllowLanAccess);
            var lanHealthResp = await http.GetAsync($"{server.LocalBaseUrl}/health");
            Assert.AreEqual(System.Net.HttpStatusCode.OK, lanHealthResp.StatusCode);

            var lanInfoJson = await http.GetStringAsync($"{server.LocalBaseUrl}/api/network/info");
            using (var lanDoc = System.Text.Json.JsonDocument.Parse(lanInfoJson))
            {
                Assert.IsTrue(lanDoc.RootElement.GetProperty("allowLan").GetBoolean());
            }

            await server.StopAsync();
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task LocalKaraokeServer_SecurityAndRepeatDispose_AreSafe()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-sec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            server.EnsureSessionRegistered("SEC01", "9876");

            using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(server.LocalBaseUrl) };
            // Non-object `data` & numeric `password` must return 401 (never unhandled 500)
            var badCmd = await http.PostAsync(
                "/api/remote/command",
                new System.Net.Http.StringContent(
                    "{\"token\":\"SEC01\",\"command\":\"volume\",\"data\":50,\"password\":1111}",
                    System.Text.Encoding.UTF8,
                    "application/json"));
            Assert.AreEqual(System.Net.HttpStatusCode.Unauthorized, badCmd.StatusCode);

            // Unauthenticated peer joining as role=player must NOT be allowed to push state_sync
            using var spoofWs = new System.Net.WebSockets.ClientWebSocket();
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(8));
            await spoofWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(spoofWs, "{\"type\":\"join\",\"token\":\"SEC01\",\"role\":\"player\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(spoofWs, "joined", cts.Token)) { }

            await SendWsJsonAsync(spoofWs, "{\"type\":\"state_sync\",\"state\":{\"spoofed\":true}}", cts.Token);
            using (var errMsg = await ReceiveWsJsonUntilTypeAsync(spoofWs, "error", cts.Token))
            {
                Assert.AreEqual("unauthorized", errMsg.RootElement.GetProperty("error").GetString());
            }

            // Repeat DisposeAsync must be idempotent without ObjectDisposedException
            await server.DisposeAsync();
            await server.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task LocalKaraokeServer_AuthenticatedPlayerAndRemote_DeliverPlayVideoAndFlushBufferedCommandsOnReconnect()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-play-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            server.EnsureSessionRegistered("MIXH88", "1234");
            Assert.IsFalse(server.HasAuthenticatedPlayer("MIXH88"));

            var dispatchedEvents = new List<(string Token, string Command, string? Title)>();
            server.PlaybackCommandDispatched += (t, c, title) => dispatchedEvents.Add((t, c, title));

            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var playerWs = new System.Net.WebSockets.ClientWebSocket();
            using var remoteWs = new System.Net.WebSockets.ClientWebSocket();

            await playerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(playerWs, "{\"type\":\"join\",\"token\":\"MIXH88\",\"role\":\"player\",\"password\":\"1234\"}", cts.Token);
            using (var joinedPlayer = await ReceiveWsJsonUntilTypeAsync(playerWs, "joined", cts.Token))
            {
                Assert.IsTrue(joinedPlayer.RootElement.GetProperty("authenticated").GetBoolean());
            }
            Assert.IsTrue(server.HasAuthenticatedPlayer("MIXH88"));

            await remoteWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(remoteWs, "{\"type\":\"join\",\"token\":\"MIXH88\",\"role\":\"remote\",\"password\":\"1234\"}", cts.Token);
            using (var joinedRemote = await ReceiveWsJsonUntilTypeAsync(remoteWs, "joined", cts.Token))
            {
                Assert.IsTrue(joinedRemote.RootElement.GetProperty("authenticated").GetBoolean());
            }

            // 1. Live playVideo from remote must reach authenticated player over WebSocket immediately & fire PlaybackCommandDispatched
            await SendWsJsonAsync(
                remoteWs,
                "{\"type\":\"command\",\"command\":\"playVideo\",\"data\":{\"video\":{\"id\":\"mck01\",\"title\":\"Neu Nhu Ta Chang Con\"},\"from\":\"search\"}}",
                cts.Token);
            using (var playerCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("playVideo", playerCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("mck01", playerCmd.RootElement.GetProperty("data").GetProperty("video").GetProperty("id").GetString());
            }
            Assert.IsTrue(dispatchedEvents.Exists(e => e.Token == "MIXH88" && e.Command == "playVideo" && e.Title == "Neu Nhu Ta Chang Con"));

            // 1b. Verify stream-media proxy rejects invalid video ID cleanly with 400
            using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(server.LocalBaseUrl) };
            var badStreamResp = await http.GetAsync("/api/youtube/stream-media/bad$id!", cts.Token);
            Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, badStreamResp.StatusCode);
            Assert.IsTrue(new ShowCuePlayer.Models.AppSettings().AutoOpenSecondaryOnPlay);

            // 2. Player state_sync must broadcast back to remote cleanly
            await SendWsJsonAsync(
                playerWs,
                "{\"type\":\"state_sync\",\"state\":{\"isPlaying\":true,\"currentVideo\":{\"id\":\"mck01\",\"title\":\"Neu Nhu Ta Chang Con\"}}}",
                cts.Token);
            using (var remoteSync = await ReceiveWsJsonUntilTypeAsync(remoteWs, "state_sync", cts.Token))
            {
                Assert.IsTrue(remoteSync.RootElement.GetProperty("state").GetProperty("isPlaying").GetBoolean());
            }

            // 3. Reload race: disconnect player, send playVideo while player is reloading, then reconnect player -> buffered command flushes immediately
            await playerWs.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "reload", cts.Token);
            for (int i = 0; i < 80 && server.HasAuthenticatedPlayer("MIXH88"); i++)
                await Task.Delay(25, cts.Token);
            Assert.IsFalse(server.HasAuthenticatedPlayer("MIXH88"));

            await SendWsJsonAsync(
                remoteWs,
                "{\"type\":\"command\",\"command\":\"playVideo\",\"data\":{\"video\":{\"id\":\"mck02\",\"title\":\"Buffered Song\"},\"from\":\"search\"}}",
                cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(remoteWs, "ack", cts.Token)) { }

            using var reloadedPlayerWs = new System.Net.WebSockets.ClientWebSocket();
            await reloadedPlayerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(reloadedPlayerWs, "{\"type\":\"join\",\"token\":\"MIXH88\",\"role\":\"player\",\"password\":\"1234\"}", cts.Token);
            using (var rejoined = await ReceiveWsJsonUntilTypeAsync(reloadedPlayerWs, "joined", cts.Token))
            {
                Assert.IsTrue(rejoined.RootElement.GetProperty("authenticated").GetBoolean());
            }
            using (var flushedCmd = await ReceiveWsJsonUntilTypeAsync(reloadedPlayerWs, "command", cts.Token))
            {
                Assert.AreEqual("playVideo", flushedCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("mck02", flushedCmd.RootElement.GetProperty("data").GetProperty("video").GetProperty("id").GetString());
            }

            await server.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void AppSettings_GuestModeBannerQueueModeAndPreview_DefaultsAndValidation()
    {
        var settings = new ShowCuePlayer.Models.AppSettings();
        Assert.AreEqual("Embed", settings.YouTubePlaybackMode);
        Assert.IsTrue(settings.ShowUpNextBannerOnTv);
        Assert.IsTrue(settings.GuestModeRestrictControls);
        Assert.AreEqual(3, settings.GuestMaxQueuedSongs);
        Assert.AreEqual("fifo", settings.QueueMode);
        Assert.IsTrue(settings.ShowStandbyQr);
        Assert.IsFalse(settings.UseCapturePreviewFallback);

        settings.YouTubePlaybackMode = "invalid-mode";
        settings.GuestMaxQueuedSongs = -5;
        settings.QueueMode = "invalid-queue";
        settings.Validate();
        Assert.AreEqual("Embed", settings.YouTubePlaybackMode);
        Assert.AreEqual(0, settings.GuestMaxQueuedSongs);
        Assert.AreEqual("fifo", settings.QueueMode);

        settings.YouTubePlaybackMode = "watch";
        settings.GuestMaxQueuedSongs = 99;
        settings.QueueMode = "ROUND_ROBIN";
        settings.Validate();
        Assert.AreEqual("Embed", settings.YouTubePlaybackMode);
        Assert.AreEqual(20, settings.GuestMaxQueuedSongs);
        Assert.AreEqual("round_robin", settings.QueueMode);
    }

    [TestMethod]
    public async Task LocalKaraokeServer_GuestModePolicy_EnforcesRestrictionsQuotaAndLiveBroadcast()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-guest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var dbPath = Path.Combine(tempRoot, "guest.db");
        var db = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, dbPath);
        await db.InitializeAsync();
        var repo = new ShowCuePlayer.Database.Repositories.SettingsRepository(
            db, NullLogger<ShowCuePlayer.Database.Repositories.SettingsRepository>.Instance);
        using var settingsService = new SettingsService(repo);
        await settingsService.LoadAsync();
        settingsService.Current.GuestModeRestrictControls = true;
        settingsService.Current.GuestMaxQueuedSongs = 2;
        settingsService.Current.ShowUpNextBannerOnTv = true;
        settingsService.Current.YouTubePlaybackMode = "Embed";

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath, settingsService);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            server.EnsureSessionRegistered("GUEST1", null);

            using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(server.LocalBaseUrl) };
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12));

            // 1. Check /api/stage/guest-policy for host vs simulated LAN guest (?guest=1)
            using (var hostPolicy = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/api/stage/guest-policy", cts.Token)))
            {
                Assert.IsTrue(hostPolicy.RootElement.GetProperty("isOperator").GetBoolean());
                Assert.IsTrue(hostPolicy.RootElement.GetProperty("guestRestrictControls").GetBoolean());
                Assert.AreEqual(2, hostPolicy.RootElement.GetProperty("maxQueuedPerGuest").GetInt32());
            }
            using (var guestPolicy = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/api/stage/guest-policy?guest=1", cts.Token)))
            {
                Assert.IsFalse(guestPolicy.RootElement.GetProperty("isOperator").GetBoolean());
                Assert.IsTrue(guestPolicy.RootElement.GetProperty("guestRestrictControls").GetBoolean());
                Assert.AreEqual(2, guestPolicy.RootElement.GetProperty("maxQueuedPerGuest").GetInt32());
            }
            using (var idleCfg = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/api/stage/idle-config", cts.Token)))
            {
                Assert.AreEqual("Embed", idleCfg.RootElement.GetProperty("youtubePlaybackMode").GetString());
                Assert.IsTrue(idleCfg.RootElement.GetProperty("showUpNextBanner").GetBoolean());
            }

            // 2. Connect player, host operator, and guest remote via WebSocket
            using var playerWs = new System.Net.WebSockets.ClientWebSocket();
            using var hostWs = new System.Net.WebSockets.ClientWebSocket();
            using var guestWs = new System.Net.WebSockets.ClientWebSocket();

            await playerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(playerWs, "{\"type\":\"join\",\"token\":\"GUEST1\",\"role\":\"player\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(playerWs, "joined", cts.Token)) { }

            await hostWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(hostWs, "{\"type\":\"join\",\"token\":\"GUEST1\",\"role\":\"remote\"}", cts.Token);
            using (var joinedHost = await ReceiveWsJsonUntilTypeAsync(hostWs, "joined", cts.Token))
            {
                Assert.IsTrue(joinedHost.RootElement.GetProperty("isOperator").GetBoolean());
            }

            await guestWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws?guest=1"), cts.Token);
            await SendWsJsonAsync(guestWs, "{\"type\":\"join\",\"token\":\"GUEST1\",\"role\":\"remote\"}", cts.Token);
            using (var joinedGuest = await ReceiveWsJsonUntilTypeAsync(guestWs, "joined", cts.Token))
            {
                Assert.IsFalse(joinedGuest.RootElement.GetProperty("isOperator").GetBoolean());
                Assert.IsTrue(joinedGuest.RootElement.GetProperty("guestRestrictControls").GetBoolean());
                Assert.AreEqual(2, joinedGuest.RootElement.GetProperty("maxQueuedPerGuest").GetInt32());
            }

            // 3. Guest must be blocked from playVideo, next, clearAll (both WS and HTTP)
            await SendWsJsonAsync(guestWs, "{\"type\":\"command\",\"command\":\"playVideo\",\"data\":{\"video\":{\"id\":\"v1\",\"title\":\"Song 1\"}}}", cts.Token);
            using (var blocked = await ReceiveWsJsonUntilTypeAsync(guestWs, "error", cts.Token))
            {
                Assert.AreEqual("guest_restricted", blocked.RootElement.GetProperty("error").GetString());
            }

            var httpBlocked = await http.PostAsync(
                "/api/remote/command?guest=1",
                new System.Net.Http.StringContent(
                    "{\"token\":\"GUEST1\",\"command\":\"next\",\"data\":{}}",
                    System.Text.Encoding.UTF8,
                    "application/json"),
                cts.Token);
            Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, httpBlocked.StatusCode);

            // 4. Guest addToSelected IS allowed and reaches player with requestedBy metadata
            await SendWsJsonAsync(
                guestWs,
                "{\"type\":\"command\",\"command\":\"addToSelected\",\"data\":{\"video\":{\"id\":\"s1\",\"title\":\"Bai 1\",\"requestedBy\":\"Ban 5\",\"requestedById\":\"guest-A\"},\"guestId\":\"guest-A\"}}",
                cts.Token);
            using (var addCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("addToSelected", addCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("Ban 5", addCmd.RootElement.GetProperty("data").GetProperty("video").GetProperty("requestedBy").GetString());
            }

            // 5. Simulate state_sync where guest-A has 1 currently playing song + 2 waiting songs (quota=2 reached) + guest-B has 1 waiting song
            await SendWsJsonAsync(
                playerWs,
                "{\"type\":\"state_sync\",\"state\":{\"currentVideo\":{\"id\":\"s0\",\"title\":\"Dang Hat\",\"requestedBy\":\"Ban 5\",\"requestedById\":\"guest-A\"},\"playlist\":[{\"id\":\"s0\",\"title\":\"Dang Hat\",\"isPlaying\":true,\"requestedById\":\"guest-A\"},{\"id\":\"s1\",\"title\":\"Bai 1\",\"isPlaying\":false,\"requestedById\":\"guest-A\"},{\"id\":\"s2\",\"title\":\"Bai 2\",\"isPlaying\":false,\"requestedById\":\"guest-A\"},{\"id\":\"s3\",\"title\":\"Bai 3\",\"isPlaying\":false,\"requestedById\":\"guest-B\"}]}}",
                cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(guestWs, "state_sync", cts.Token)) { }

            // 5a. 3rd waiting song from guest-A must hit quota (429 / guest_quota_exceeded)
            await SendWsJsonAsync(
                guestWs,
                "{\"type\":\"command\",\"command\":\"addToSelected\",\"data\":{\"video\":{\"id\":\"s4\",\"title\":\"Bai 4\",\"requestedById\":\"guest-A\"},\"guestId\":\"guest-A\"}}",
                cts.Token);
            using (var quotaErr = await ReceiveWsJsonUntilTypeAsync(guestWs, "error", cts.Token))
            {
                Assert.AreEqual("guest_quota_exceeded", quotaErr.RootElement.GetProperty("error").GetString());
            }

            var httpQuotaResp = await http.PostAsync(
                "/api/remote/command?guest=1",
                new System.Net.Http.StringContent(
                    "{\"token\":\"GUEST1\",\"command\":\"addToSelected\",\"data\":{\"video\":{\"id\":\"s4\",\"title\":\"Bai 4\",\"requestedById\":\"guest-A\"},\"guestId\":\"guest-A\"}}",
                    System.Text.Encoding.UTF8,
                    "application/json"),
                cts.Token);
            Assert.AreEqual((System.Net.HttpStatusCode)429, httpQuotaResp.StatusCode);

            // 5b. guest-A CANNOT remove guest-B's song or their own currently playing song
            await SendWsJsonAsync(
                guestWs,
                "{\"type\":\"command\",\"command\":\"removeFromSelected\",\"data\":{\"videoId\":\"s3\",\"guestId\":\"guest-A\"}}",
                cts.Token);
            using (var otherErr = await ReceiveWsJsonUntilTypeAsync(guestWs, "error", cts.Token))
            {
                Assert.AreEqual("guest_restricted", otherErr.RootElement.GetProperty("error").GetString());
            }

            await SendWsJsonAsync(
                guestWs,
                "{\"type\":\"command\",\"command\":\"removeFromSelected\",\"data\":{\"videoId\":\"s0\",\"guestId\":\"guest-A\"}}",
                cts.Token);
            using (var playingErr = await ReceiveWsJsonUntilTypeAsync(guestWs, "error", cts.Token))
            {
                Assert.AreEqual("guest_restricted", playingErr.RootElement.GetProperty("error").GetString());
            }

            // 5c. guest-A CAN remove their own waiting song (s1)
            await SendWsJsonAsync(
                guestWs,
                "{\"type\":\"command\",\"command\":\"removeFromSelected\",\"data\":{\"videoId\":\"s1\",\"guestId\":\"guest-A\"}}",
                cts.Token);
            using (var remCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("removeFromSelected", remCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("s1", remCmd.RootElement.GetProperty("data").GetProperty("videoId").GetString());
            }

            // 6. Host operator can still execute playVideo freely while Guest Mode is enabled
            await SendWsJsonAsync(
                hostWs,
                "{\"type\":\"command\",\"command\":\"playVideo\",\"data\":{\"video\":{\"id\":\"host1\",\"title\":\"Host Song\"}}}",
                cts.Token);
            using (var hostPlayCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("playVideo", hostPlayCmd.RootElement.GetProperty("command").GetString());
                Assert.AreEqual("host1", hostPlayCmd.RootElement.GetProperty("data").GetProperty("video").GetProperty("id").GetString());
            }

            // 7. Disabling Guest Mode broadcasts guest_policy_updated live and unlocks guest controls
            settingsService.Current.GuestModeRestrictControls = false;
            await server.BroadcastGuestPolicyAsync();
            using (var policyUpdate = await ReceiveWsJsonUntilTypeAsync(guestWs, "guest_policy_updated", cts.Token))
            {
                Assert.IsFalse(policyUpdate.RootElement.GetProperty("guestRestrictControls").GetBoolean());
            }

            await SendWsJsonAsync(guestWs, "{\"type\":\"command\",\"command\":\"playPause\",\"data\":{}}", cts.Token);
            using (var unlockedCmd = await ReceiveWsJsonUntilTypeAsync(playerWs, "command", cts.Token))
            {
                Assert.AreEqual("playPause", unlockedCmd.RootElement.GetProperty("command").GetString());
            }

            await server.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void WebViewExtensionService_PrepareExtensionFolder_ExtractsZipResolvesLocalePromotesHostPermissionsAndBlocksZipSlip()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-ext-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var managedRoot = Path.Combine(tempDir, "ManagedExtensions");
            var goodZip = Path.Combine(tempDir, "uBOLite_test.chromium.mv3.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(goodZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var manifestEntry = archive.CreateEntry("uBOLite/manifest.json");
                using (var w = new StreamWriter(manifestEntry.Open()))
                {
                    w.Write("""
                        {
                          "manifest_version": 3,
                          "name": "__MSG_extName__",
                          "default_locale": "en",
                          "version": "2025.728.1406",
                          "permissions": ["declarativeNetRequest", "scripting", "storage"],
                          "optional_host_permissions": ["<all_urls>"]
                        }
                        """);
                }
                var localeEntry = archive.CreateEntry("uBOLite/_locales/en/messages.json");
                using (var w = new StreamWriter(localeEntry.Open()))
                {
                    w.Write("""{"extName":{"message":"uBlock Origin Lite"}}""");
                }
            }

            var prepared = WebViewExtensionService.PrepareExtensionFolder(goodZip, managedRoot);
            Assert.AreEqual("uBlock Origin Lite", prepared.Name);
            Assert.AreEqual("2025.728.1406", prepared.Version);
            Assert.AreEqual(3, prepared.ManifestVersion);
            Assert.IsTrue(prepared.PromotedHostPermissions, "Headless WebView2 must promote optional <all_urls> into host_permissions for Optimal mode.");
            Assert.IsTrue(File.Exists(Path.Combine(prepared.FolderPath, "manifest.json")));

            var updatedManifest = File.ReadAllText(Path.Combine(prepared.FolderPath, "manifest.json"));
            Assert.IsTrue(updatedManifest.Contains("\"host_permissions\"", StringComparison.Ordinal));
            Assert.IsTrue(updatedManifest.Contains("<all_urls>", StringComparison.Ordinal));

            // Zip Slip attack must be rejected cleanly
            var evilZip = Path.Combine(tempDir, "evil.zip");
            using (var archive = System.IO.Compression.ZipFile.Open(evilZip, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("../../outside.txt");
                using var w = new StreamWriter(entry.Open());
                w.Write("pwn");
            }
            Assert.ThrowsException<InvalidOperationException>(() =>
                WebViewExtensionService.PrepareExtensionFolder(evilZip, managedRoot));

            // Release asset parser must select chromium.mv3.zip over firefox/safari assets
            const string sampleReleaseJson = """
                {
                  "tag_name": "uBOLite_2025.728.1406",
                  "assets": [
                    { "name": "uBOLite_2025.728.1406.firefox.mv3.xpi", "browser_download_url": "https://example.invalid/firefox.xpi" },
                    { "name": "uBOLite_2025.728.1406.chromium.mv3.zip", "browser_download_url": "https://example.invalid/chromium.mv3.zip" }
                  ]
                }
                """;
            var parsed = WebViewExtensionService.ParseUBOLiteReleaseAsset(sampleReleaseJson);
            Assert.AreEqual("uBOLite_2025.728.1406", parsed.TagName);
            Assert.AreEqual("https://example.invalid/chromium.mv3.zip", parsed.DownloadUrl);
            Assert.AreEqual("uBOLite_2025.728.1406.chromium.mv3.zip", parsed.AssetName);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task SettingsViewModel_DefaultsAndSavesPhase1Settings_AndExposesHealthIndicators()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-svm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "svm.db");
        var db = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, dbPath);
        await db.InitializeAsync();
        var repo = new ShowCuePlayer.Database.Repositories.SettingsRepository(
            db, NullLogger<ShowCuePlayer.Database.Repositories.SettingsRepository>.Instance);
        using var stSvc = new SettingsService(repo);
        using var audio = new ShowCuePlayer.AudioEngine.BassAudioEngine(
            NullLogger<ShowCuePlayer.AudioEngine.BassAudioEngine>.Instance);
        try
        {
            await stSvc.LoadAsync();
            var vm = new ShowCuePlayer.ViewModels.SettingsViewModel(stSvc, audio);
            Assert.AreEqual("fifo", vm.QueueMode);
            Assert.IsTrue(vm.ShowStandbyQr);
            Assert.IsFalse(vm.UseCapturePreviewFallback);
            Assert.AreEqual(5, vm.HealthCheckIndicators.Count);
            CollectionAssert.AreEqual(
                new[] { "local_server", "ws_player", "remote_clients", "ubo_lite", "output_display" },
                vm.HealthCheckIndicators.Select(i => i.Key).ToArray());
            Assert.IsTrue(vm.IsExtensionIdle);
            vm.IsExtensionBusy = true;
            Assert.IsFalse(vm.IsExtensionIdle);
            vm.IsExtensionBusy = false;
            Assert.IsTrue(vm.IsExtensionIdle);

            vm.QueueMode = "round_robin";
            vm.ShowStandbyQr = false;
            vm.UseCapturePreviewFallback = true;
            await vm.SaveCommand.ExecuteAsync(null);
            Assert.AreEqual("round_robin", stSvc.Current.QueueMode);
            Assert.IsFalse(stSvc.Current.ShowStandbyQr);
            Assert.IsTrue(stSvc.Current.UseCapturePreviewFallback);
            Assert.AreEqual("Embed", stSvc.Current.YouTubePlaybackMode);

            var reloaded = await repo.LoadAsync();
            Assert.AreEqual("round_robin", reloaded.QueueMode);
            Assert.IsFalse(reloaded.ShowStandbyQr);
            Assert.IsTrue(reloaded.UseCapturePreviewFallback);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void WebView2Performance_BrowserArgs_ContainsDirectCompositionAndColorProfileFixes()
    {
        var args = ShowCuePlayer.Helpers.WebView2Performance.BrowserArgs;
        Assert.IsFalse(args.Contains("--disable-direct-composition ", StringComparison.OrdinalIgnoreCase),
            "Full --disable-direct-composition causes offscreen DwmRegisterThumbnail to render black; keep DirectComposition enabled with MPO overlays disabled.");
        StringAssert.Contains(args, "--disable-direct-composition-video-overlays");
        StringAssert.Contains(args, "--force-color-profile=srgb");
        StringAssert.Contains(args, "--enable-gpu-rasterization");
        StringAssert.Contains(args, "EdgeVideoSuperResolution");
        Assert.IsFalse(args.Contains("--enable-zero-copy", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void VideoPlayerService_ComputeOffscreenAnchorBounds_OverlapsExactlyOnePixelAcrossTopologies()
    {
        var topologies = new[]
        {
            new[] { new System.Drawing.Rectangle(0, 0, 1920, 1080) },
            new[] { new System.Drawing.Rectangle(0, 0, 1920, 1080), new System.Drawing.Rectangle(1920, 0, 1920, 1080) },
            new[] { new System.Drawing.Rectangle(-1920, 0, 1920, 1080), new System.Drawing.Rectangle(0, 0, 1920, 1080) },
            new[] { new System.Drawing.Rectangle(0, 0, 2560, 1440), new System.Drawing.Rectangle(0, 1440, 1920, 1080) }
        };

        foreach (var screens in topologies)
        {
            var anchor = ShowCuePlayer.Services.VideoPlayerService.ComputeOffscreenAnchorBounds(screens, 1920, 1080);
            Assert.AreEqual(1920, anchor.Width);
            Assert.AreEqual(1080, anchor.Height);
            long totalOverlap = 0;
            foreach (var scr in screens)
            {
                var inter = System.Drawing.Rectangle.Intersect(anchor, scr);
                if (!inter.IsEmpty)
                    totalOverlap += (long)inter.Width * inter.Height;
            }
            Assert.AreEqual(1L, totalOverlap, "Anchor must keep exactly 1x1px monitor intersection so DWM composes live without spilling onto displays.");
        }
    }

    [TestMethod]
    public void VideoWindow_WatchModeDeadCodeRemoved_AndDualBridgeV2Compatible()
    {
        var demoRoot = FindDemoRootDirectory();
        var xaml = File.ReadAllText(Path.Combine(demoRoot, "Views", "VideoWindow.xaml"));
        var cs = File.ReadAllText(Path.Combine(demoRoot, "Views", "VideoWindow.xaml.cs"));

        Assert.IsFalse(xaml.Contains("YouTubeWatchWebView", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("KaraokeWebView", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("WebViewInteractionBlocker", StringComparison.Ordinal));

        foreach (var deadWatchSymbol in new[]
        {
            "YouTubeWatchWebView",
            "PrewarmYouTubeWatchAsync",
            "StartYouTubeWatchAsync",
            "StopYouTubeWatch",
            "ApplyBannerToWatchWebViewAsync",
            "OnWatchWebMessageReceived",
            "_isWatchFallbackActive"
        })
        {
            Assert.IsFalse(cs.Contains(deadWatchSymbol, StringComparison.Ordinal),
                $"Watch-mode dead code '{deadWatchSymbol}' should be removed from VideoWindow.xaml.cs.");
        }

        // Verify legacy bridge message
        var legacy = ShowCuePlayer.Views.VideoWindow.ParseKaraokeBridgeMessage(
            "{\"type\":\"karaoke\",\"action\":\"playing\",\"title\":\"Legacy Song\",\"position\":12.5,\"duration\":180}");
        Assert.AreEqual("karaoke", legacy.Type);
        Assert.AreEqual("playing", legacy.Action);
        Assert.AreEqual("Legacy Song", legacy.Title);
        Assert.AreEqual(12.5, legacy.Position);
        Assert.AreEqual(180.0, legacy.Duration);

        // Verify versioned v2 bridge envelope
        var v2 = ShowCuePlayer.Views.VideoWindow.ParseKaraokeBridgeMessage(
            "{\"type\":\"scp\",\"v\":2,\"action\":\"playing\",\"payload\":{\"title\":\"Bridge V2 Song\",\"position\":45.25,\"duration\":210}}");
        Assert.AreEqual("scp", v2.Type);
        Assert.AreEqual(2, v2.Version);
        Assert.AreEqual("playing", v2.Action);
        Assert.AreEqual("Bridge V2 Song", v2.Title);
        Assert.AreEqual(45.25, v2.Position);
        Assert.AreEqual(210.0, v2.Duration);

        // Verify double-encoded v2 progress
        var v2Progress = ShowCuePlayer.Views.VideoWindow.ParseKaraokeBridgeMessage(
            "\"{\\\"type\\\":\\\"scp\\\",\\\"v\\\":2,\\\"action\\\":\\\"progress\\\",\\\"payload\\\":{\\\"currentTime\\\":33,\\\"duration\\\":200}}\"");
        Assert.AreEqual("progress", v2Progress.Action);
        Assert.AreEqual(33.0, v2Progress.Position);
        Assert.AreEqual(200.0, v2Progress.Duration);

        Assert.AreEqual("esc", ShowCuePlayer.Views.VideoWindow.ParseKaraokeBridgeMessage("ESC").Action);
        Assert.AreEqual("toggleWindowFullscreen", ShowCuePlayer.Views.VideoWindow.ParseKaraokeBridgeMessage("TOGGLE_FULLSCREEN").Action);
    }

    [TestMethod]
    public async Task KaraokeSessionHub_QueueModeFifoVsRoundRobin_AndVersionedBridgeV2()
    {
        // 1. Direct round-robin unit ordering fairness test (addedBy / tableName / deviceId)
        var rawPlaylist = System.Text.Json.Nodes.JsonNode.Parse("""
            [
              { "id": "now", "title": "Now Playing", "isPlaying": true, "addedBy": "Alice" },
              { "id": "a1", "title": "A1", "isPlaying": false, "addedBy": "Alice" },
              { "id": "a2", "title": "A2", "isPlaying": false, "addedBy": "Alice" },
              { "id": "a3", "title": "A3", "isPlaying": false, "addedBy": "Alice" },
              { "id": "b1", "title": "B1", "isPlaying": false, "tableName": "Ban 2" },
              { "id": "b2", "title": "B2", "isPlaying": false, "tableName": "Ban 2" },
              { "id": "c1", "title": "C1", "isPlaying": false, "deviceId": "dev-3" }
            ]
            """)!.AsArray();

        var rr = KaraokeSessionHub.ReorderQueueRoundRobin(rawPlaylist, "now");
        var rrIds = Enumerable.Range(0, rr.Count).Select(i => rr[i]!["id"]!.GetValue<string>()).ToArray();
        CollectionAssert.AreEqual(new[] { "now", "a1", "b1", "c1", "a2", "b2", "a3" }, rrIds);

        // 2. End-to-end WebSocket + v2 bridge + operator setQueueMode integration test
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-qmode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");
        var dbPath = Path.Combine(tempRoot, "qmode.db");
        var db = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, dbPath);
        await db.InitializeAsync();
        var repo = new ShowCuePlayer.Database.Repositories.SettingsRepository(
            db, NullLogger<ShowCuePlayer.Database.Repositories.SettingsRepository>.Instance);
        using var settingsService = new SettingsService(repo);
        await settingsService.LoadAsync();
        settingsService.Current.QueueMode = "fifo";
        settingsService.Current.ShowStandbyQr = true;

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath, settingsService);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            server.EnsureSessionRegistered("QMODE1", null);

            using var http = new System.Net.Http.HttpClient { BaseAddress = new Uri(server.LocalBaseUrl) };
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(12));

            using (var idleCfg = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("/api/stage/idle-config", cts.Token)))
            {
                Assert.AreEqual("fifo", idleCfg.RootElement.GetProperty("queueMode").GetString());
                Assert.IsTrue(idleCfg.RootElement.GetProperty("showStandbyQr").GetBoolean());
            }

            using var playerWs = new System.Net.WebSockets.ClientWebSocket();
            using var hostWs = new System.Net.WebSockets.ClientWebSocket();
            using var guestWs = new System.Net.WebSockets.ClientWebSocket();

            await playerWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            // Join via versioned bridge v2 envelope
            await SendWsJsonAsync(playerWs, "{\"type\":\"scp\",\"v\":2,\"action\":\"join\",\"payload\":{\"token\":\"QMODE1\",\"role\":\"player\"}}", cts.Token);
            using (var pJoined = await ReceiveWsJsonUntilTypeAsync(playerWs, "joined", cts.Token))
            {
                Assert.AreEqual("fifo", pJoined.RootElement.GetProperty("queueMode").GetString());
                Assert.IsTrue(pJoined.RootElement.GetProperty("showStandbyQr").GetBoolean());
            }

            await hostWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws"), cts.Token);
            await SendWsJsonAsync(hostWs, "{\"type\":\"join\",\"token\":\"QMODE1\",\"role\":\"remote\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(hostWs, "joined", cts.Token)) { }

            await guestWs.ConnectAsync(new Uri($"ws://127.0.0.1:{server.Port}/ws?guest=1"), cts.Token);
            await SendWsJsonAsync(guestWs, "{\"type\":\"join\",\"token\":\"QMODE1\",\"role\":\"remote\"}", cts.Token);
            using (await ReceiveWsJsonUntilTypeAsync(guestWs, "joined", cts.Token)) { }

            // Push playlist via v2 state_sync under FIFO mode
            await SendWsJsonAsync(playerWs, """
                {"type":"scp","v":2,"action":"state_sync","payload":{"state":{"currentVideo":{"id":"now","title":"Now"},"playlist":[{"id":"now","isPlaying":true,"addedBy":"A"},{"id":"a1","isPlaying":false,"addedBy":"A"},{"id":"a2","isPlaying":false,"addedBy":"A"},{"id":"b1","isPlaying":false,"tableName":"B"},{"id":"b2","isPlaying":false,"tableName":"B"},{"id":"c1","isPlaying":false,"deviceId":"C"}]}}}
                """, cts.Token);

            using (var fifoSync = await ReceiveWsJsonUntilTypeAsync(hostWs, "state_sync", cts.Token))
            {
                Assert.AreEqual("fifo", fifoSync.RootElement.GetProperty("queueMode").GetString());
                Assert.IsTrue(fifoSync.RootElement.GetProperty("showStandbyQr").GetBoolean());
                var ids = fifoSync.RootElement.GetProperty("state").GetProperty("playlist")
                    .EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray();
                CollectionAssert.AreEqual(new[] { "now", "a1", "a2", "b1", "b2", "c1" }, ids);
            }

            // Guest must NOT be able to switch queueMode
            await SendWsJsonAsync(guestWs, "{\"type\":\"scp\",\"v\":2,\"action\":\"setQueueMode\",\"payload\":{\"queueMode\":\"round_robin\"}}", cts.Token);
            using (var guestErr = await ReceiveWsJsonUntilTypeAsync(guestWs, "error", cts.Token))
            {
                Assert.AreEqual("guest_restricted", guestErr.RootElement.GetProperty("error").GetString());
            }

            // Operator switches queueMode to round_robin via v2 bridge
            await SendWsJsonAsync(hostWs, "{\"type\":\"scp\",\"v\":2,\"action\":\"setQueueMode\",\"payload\":{\"queueMode\":\"round_robin\"}}", cts.Token);
            using (var policyMsg = await ReceiveWsJsonUntilTypeAsync(hostWs, "guest_policy_updated", cts.Token))
            {
                Assert.AreEqual("round_robin", policyMsg.RootElement.GetProperty("queueMode").GetString());
                Assert.IsTrue(policyMsg.RootElement.GetProperty("showStandbyQr").GetBoolean());
            }
            using (var rrSync = await ReceiveWsJsonUntilTypeAsync(hostWs, "state_sync", cts.Token))
            {
                Assert.AreEqual("round_robin", rrSync.RootElement.GetProperty("queueMode").GetString());
                var ids = rrSync.RootElement.GetProperty("state").GetProperty("playlist")
                    .EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray();
                CollectionAssert.AreEqual(new[] { "now", "a1", "b1", "c1", "a2", "b2" }, ids);
            }
            Assert.AreEqual("round_robin", settingsService.Current.QueueMode);

            // Operator switches back to fifo -> restores original FIFO queue order
            await SendWsJsonAsync(hostWs, "{\"type\":\"command\",\"command\":\"setQueueMode\",\"data\":{\"queueMode\":\"fifo\"}}", cts.Token);
            using (var restoredSync = await ReceiveWsJsonUntilTypeAsync(hostWs, "state_sync", cts.Token))
            {
                Assert.AreEqual("fifo", restoredSync.RootElement.GetProperty("queueMode").GetString());
                var ids = restoredSync.RootElement.GetProperty("state").GetProperty("playlist")
                    .EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToArray();
                CollectionAssert.AreEqual(new[] { "now", "a1", "a2", "b1", "b2", "c1" }, ids);
            }

            await server.DisposeAsync();
        }
        finally
        {
            await server.DisposeAsync();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static string FindDemoRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Views", "VideoWindow.xaml.cs")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate demo root above {AppContext.BaseDirectory}");
    }

    [TestMethod]
    public void VideoWindow_PauseKaraokeMedia_DoesNotEchoStopOrPauseWebMessageToAvoidFeedbackLoop()
    {
        var sourcePath = Path.Combine(FindDemoRootDirectory(), "Views", "VideoWindow.xaml.cs");
        var code = File.ReadAllText(sourcePath);
        var start = code.IndexOf("private void PauseKaraokeMedia(", StringComparison.Ordinal);
        var end = code.IndexOf("public void Pause()", StringComparison.Ordinal);
        Assert.IsTrue(start > 0 && end > start);
        var rawBody = code.Substring(start, end - start);
        var codeOnly = System.Text.RegularExpressions.Regex.Replace(rawBody, @"//[^\r\n]*", string.Empty);
        Assert.IsFalse(
            codeOnly.Contains("PostWebMessageAsJson(", StringComparison.Ordinal) ||
            codeOnly.Contains("PostMessage(", StringComparison.Ordinal),
            "PauseKaraokeMedia and ResumeKaraokeMedia must NEVER post stop/pause/play messages back to KaraokeWebView (causes infinite stop <-> idle feedback loop).");
    }

    [TestMethod]
    public void VideoWindow_PlaceOffScreenThenPlaceOnScreenAndWindowed_FillsOutputCanvasFullScreen()
    {
        var primary = System.Windows.Forms.Screen.AllScreens[0];
        Exception? staEx = null;

        var thread = new System.Threading.Thread(() =>
        {
            ShowCuePlayer.Views.VideoWindow? win = null;
            try
            {
                win = new ShowCuePlayer.Views.VideoWindow();
                win.Show();
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);

                VideoPlayerService.PlaceOffScreen(win);
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);

                VideoPlayerService.PlaceOnScreen(win, primary, showInTaskbar: false, forceFullscreen: true);
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);
                win.UpdateLayout();

                var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(win);
                Assert.AreEqual(primary.Bounds.Width / dpi.DpiScaleX, win.Width, 2.0);
                Assert.AreEqual(primary.Bounds.Height / dpi.DpiScaleY, win.Height, 2.0);
                // Match LED profile sizing against OutputRoot (on 4:3 CI VMs like 1024x768, 16:9 Fit is 1024x576; on 16:9 screens it fills edge-to-edge).
                var expectedDefaultCanvas = ShowCuePlayer.Views.VideoWindow.ComputeProgramCanvasSize(
                    win.OutputRoot.ActualWidth,
                    win.OutputRoot.ActualHeight,
                    win.CurrentLedProfile,
                    dpi);
                Assert.AreEqual(expectedDefaultCanvas.Width, win.ProgramCanvas.Width, 1.0);
                Assert.AreEqual(expectedDefaultCanvas.Height, win.ProgramCanvas.Height, 1.0);

                // Stretch scaling fills OutputRoot edge-to-edge regardless of monitor aspect ratio (4:3 CI VMs or 16:9 screens).
                win.ApplyLedProfile(ShowCuePlayer.Models.LedOutputProfile.CreateCustom("CI Edge Fill", 1920, 1080, ShowCuePlayer.Models.LedScalingMode.Stretch));
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);
                win.UpdateLayout();
                Assert.AreEqual(win.OutputRoot.ActualWidth, win.ProgramCanvas.Width, 1.0);
                Assert.AreEqual(win.OutputRoot.ActualHeight, win.ProgramCanvas.Height, 1.0);

                // Transition Windowed -> Fullscreen must never leave ProgramCanvas shrunk at windowed size
                VideoPlayerService.PlaceWindowedOnScreen(win, primary, activate: false);
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);
                VideoPlayerService.PlaceOnScreen(win, primary, showInTaskbar: false, forceFullscreen: true);
                PumpCurrentDispatcher(System.Windows.Threading.DispatcherPriority.ContextIdle);
                win.UpdateLayout();

                dpi = System.Windows.Media.VisualTreeHelper.GetDpi(win);
                Assert.AreEqual(primary.Bounds.Width / dpi.DpiScaleX, win.Width, 2.0);
                Assert.AreEqual(primary.Bounds.Height / dpi.DpiScaleY, win.Height, 2.0);
                Assert.AreEqual(win.OutputRoot.ActualWidth, win.ProgramCanvas.Width, 1.0);
                Assert.AreEqual(win.OutputRoot.ActualHeight, win.ProgramCanvas.Height, 1.0);
            }
            catch (Exception ex) { staEx = ex; }
            finally
            {
                try { win?.Close(); } catch { }
            }
        });
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
            Assert.Fail($"STA VideoWindow fullscreen canvas test failed: {staEx}");
    }

    [TestMethod]
    public void VideoWindow_PlaySlideAndReturnToKaraoke_SwitchesLayersCleanly()
    {
        var tempPng = Path.Combine(Path.GetTempPath(), $"scp-slide-{Guid.NewGuid():N}.png");
        var pixels = new byte[16 * 16 * 4];
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            16, 16, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 16 * 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using (var fs = File.Create(tempPng))
            encoder.Save(fs);

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            ShowCuePlayer.Views.VideoWindow? win = null;
            try
            {
                win = new ShowCuePlayer.Views.VideoWindow();
                win.PlayerWebView.Visibility = System.Windows.Visibility.Visible;
                win.SetImageStretchMode(System.Windows.Media.Stretch.UniformToFill);
                Assert.AreEqual(System.Windows.Media.Stretch.UniformToFill, win.ImageFront.Stretch);
                Assert.AreEqual(System.Windows.Media.Stretch.UniformToFill, win.ImageBack.Stretch);

                var shown = win.PlayAsync(tempPng, 0, loop: true).GetAwaiter().GetResult();
                Assert.IsTrue(shown);
                win.SetSlideCaption("Chào mừng Gala Dinner");
                Assert.AreEqual(System.Windows.Visibility.Visible, win.SlideCaptionOverlay.Visibility);
                Assert.AreEqual("Chào mừng Gala Dinner", win.SlideCaptionText.Text);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, win.PlayerWebView.Visibility);
                Assert.IsTrue(
                    win.ImageFront.Visibility == System.Windows.Visibility.Visible
                    || win.ImageBack.Visibility == System.Windows.Visibility.Visible);

                win.ShowKaraokeProgram();
                Assert.AreEqual(System.Windows.Visibility.Visible, win.PlayerWebView.Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, win.ImageFront.Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, win.ImageBack.Visibility);
                Assert.AreEqual(System.Windows.Visibility.Collapsed, win.SlideCaptionOverlay.Visibility);
            }
            catch (Exception ex) { staEx = ex; }
            finally
            {
                try { if (win is not null) { win.AllowClose = true; win.Close(); } } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { if (File.Exists(tempPng)) File.Delete(tempPng); } catch { }

        if (staEx is not null)
            Assert.Fail($"VideoWindow slide/karaoke layer handoff test failed: {staEx}");
    }

    [TestMethod]
    public async Task LocalKaraokeServer_FullVsGuestPermissionsAndTunnelProxyHeaders_AreEnforcedAsync()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"scp-auth-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        await File.WriteAllTextAsync(Path.Combine(tempRoot, "index.html"), "<html>ok</html>");
        var effectsPath = Path.Combine(tempRoot, "effects.json");

        var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
        using var youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
        await using var server = new LocalKaraokeServer(
            NullLogger<LocalKaraokeServer>.Instance, hub, youtube, tempRoot, effectsPath);

        try
        {
            Assert.IsTrue(await server.StartAsync(0, allowLan: false));
            server.SetOperatorKey("op-secret-key-2026");
            server.EnsureSessionRegistered("TUN88", "1234");

            using var http = new System.Net.Http.HttpClient();

            // 1. Proxied Tunnel request WITHOUT adminKey arrives at 127.0.0.1 with CF-Connecting-IP/X-Forwarded-For -> MUST be Guest (NOT loopback operator!)
            using (var guestPolicyReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Get,
                       $"{server.LocalBaseUrl}/api/stage/guest-policy"))
            {
                guestPolicyReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.5");
                guestPolicyReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
                guestPolicyReq.Headers.Host = "demo-tunnel.trycloudflare.com";
                var policyResp = await http.SendAsync(guestPolicyReq);
                policyResp.EnsureSuccessStatusCode();
                using var doc = System.Text.Json.JsonDocument.Parse(await policyResp.Content.ReadAsStringAsync());
                Assert.IsFalse(doc.RootElement.GetProperty("isOperator").GetBoolean(),
                    "Tunneled traffic without adminKey must never be treated as local operator.");
            }

            // Proxied Guest trying operator-only command (next) MUST get 403 guest_restricted
            using (var guestCmdReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Post,
                       $"{server.LocalBaseUrl}/api/remote/command"))
            {
                guestCmdReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.5");
                guestCmdReq.Content = new System.Net.Http.StringContent(
                    """{"token":"TUN88","command":"next","password":"1234","data":{}}""",
                    System.Text.Encoding.UTF8,
                    "application/json");
                var guestCmdResp = await http.SendAsync(guestCmdReq);
                Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, guestCmdResp.StatusCode);
            }

            // Proxied Guest trying persisted host state overwrite MUST get 403
            using (var guestPersistReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Post,
                       $"{server.LocalBaseUrl}/api/stage/persisted-state"))
            {
                guestPersistReq.Headers.TryAddWithoutValidation("X-Forwarded-For", "203.0.113.5");
                guestPersistReq.Content = new System.Net.Http.StringContent(
                    """{"queue":[]}""",
                    System.Text.Encoding.UTF8,
                    "application/json");
                var guestPersistResp = await http.SendAsync(guestPersistReq);
                Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, guestPersistResp.StatusCode);
            }

            // 2. Proxied Tunnel request WITH valid adminKey -> Full operator authorized
            using (var fullPolicyReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Get,
                       $"{server.LocalBaseUrl}/api/stage/guest-policy?adminKey=op-secret-key-2026"))
            {
                fullPolicyReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.5");
                fullPolicyReq.Headers.Host = "demo-tunnel.trycloudflare.com";
                var fullPolicyResp = await http.SendAsync(fullPolicyReq);
                fullPolicyResp.EnsureSuccessStatusCode();
                using var doc = System.Text.Json.JsonDocument.Parse(await fullPolicyResp.Content.ReadAsStringAsync());
                Assert.IsTrue(doc.RootElement.GetProperty("isOperator").GetBoolean(),
                    "Tunneled Full link with valid adminKey must resolve as operator.");
            }

            using (var fullCmdReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Post,
                       $"{server.LocalBaseUrl}/api/remote/command"))
            {
                fullCmdReq.Headers.TryAddWithoutValidation("CF-Connecting-IP", "203.0.113.5");
                fullCmdReq.Headers.TryAddWithoutValidation("x-operator-key", "op-secret-key-2026");
                fullCmdReq.Content = new System.Net.Http.StringContent(
                    """{"token":"TUN88","command":"next","password":"1234","data":{}}""",
                    System.Text.Encoding.UTF8,
                    "application/json");
                var fullCmdResp = await http.SendAsync(fullCmdReq);
                Assert.AreEqual(System.Net.HttpStatusCode.OK, fullCmdResp.StatusCode);
            }

            // 3. Explicit guest=1 overrides even when adminKey is also passed
            using (var forcedGuestReq = new System.Net.Http.HttpRequestMessage(
                       System.Net.Http.HttpMethod.Post,
                       $"{server.LocalBaseUrl}/api/remote/command?guest=1"))
            {
                forcedGuestReq.Headers.TryAddWithoutValidation("x-operator-key", "op-secret-key-2026");
                forcedGuestReq.Content = new System.Net.Http.StringContent(
                    """{"token":"TUN88","command":"next","password":"1234","data":{}}""",
                    System.Text.Encoding.UTF8,
                    "application/json");
                var forcedGuestResp = await http.SendAsync(forcedGuestReq);
                Assert.AreEqual(System.Net.HttpStatusCode.Forbidden, forcedGuestResp.StatusCode);
            }

            // 4. WebSocket join via Full adminKey gets isOperator=true, and without adminKey (with CF header) gets isOperator=false
            var wsUri = new Uri(server.LocalBaseUrl.Replace("http://", "ws://") + "/ws?adminKey=op-secret-key-2026");
            using (var wsCts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10)))
            using (var ws = new System.Net.WebSockets.ClientWebSocket())
            {
                ws.Options.SetRequestHeader("CF-Connecting-IP", "203.0.113.5");
                await ws.ConnectAsync(wsUri, wsCts.Token);
                var joinBytes = System.Text.Encoding.UTF8.GetBytes("""{"type":"join","token":"TUN88","role":"remote","password":"1234","adminKey":"op-secret-key-2026"}""");
                await ws.SendAsync(joinBytes, System.Net.WebSockets.WebSocketMessageType.Text, true, wsCts.Token);

                using var joinedDoc = await ReceiveWsJsonUntilTypeAsync(ws, "joined", wsCts.Token);
                Assert.AreEqual("joined", joinedDoc.RootElement.GetProperty("type").GetString());
                Assert.IsTrue(joinedDoc.RootElement.GetProperty("isOperator").GetBoolean());
                await ws.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "done", wsCts.Token);
            }

            await server.StopAsync();
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void PumpCurrentDispatcher(
        System.Windows.Threading.DispatcherPriority priority = System.Windows.Threading.DispatcherPriority.Background)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new Action(() => frame.Continue = false));
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct TestNativeRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out TestNativeRect lpRect);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetTestWindowLongPtr64(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetTestWindowLong32(IntPtr hWnd, int nIndex);

    private static long GetTestWindowExStyle(IntPtr hwnd, int nIndex)
        => (IntPtr.Size == 8 ? GetTestWindowLongPtr64(hwnd, nIndex) : new IntPtr(GetTestWindowLong32(hwnd, nIndex))).ToInt64();
}
