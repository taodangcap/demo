using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Database;
using ShowCuePlayer.Database.Repositories;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using ShowCuePlayer.ViewModels;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace ShowCuePlayer.Tests;

[TestClass]
public sealed class ProjectServiceTests
{
    [TestMethod]
    public async Task SevenZyx_RoundTrip_PreservesKaraokeSoundboard()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"showcue-{Guid.NewGuid():N}.7zyx");
        try
        {
            var writer = new ProjectService();
            var project = await writer.NewProjectAsync();
            project.KaraokeSoundEffects = new()
            {
                new KaraokeSoundEffect
                {
                    Id = "applause",
                    Name = "Vỗ tay",
                    FilePath = @"D:\SoundFX\applause.mp3",
                    Loop = true,
                    Volume = 0.65,
                    HotkeyText = "Ctrl+F1"
                }
            };
            await writer.SaveAsAsync(filePath);

            var reader = new ProjectService();
            var loaded = await reader.OpenAsync(filePath);

            Assert.IsNotNull(loaded);
            Assert.IsNotNull(loaded.KaraokeSoundEffects);
            Assert.AreEqual(1, loaded.KaraokeSoundEffects.Count);
            Assert.AreEqual("Vỗ tay", loaded.KaraokeSoundEffects[0].Name);
            Assert.AreEqual(@"D:\SoundFX\applause.mp3", loaded.KaraokeSoundEffects[0].FilePath);
            Assert.IsTrue(loaded.KaraokeSoundEffects[0].Loop);
            Assert.AreEqual(0.65, loaded.KaraokeSoundEffects[0].Volume, 0.001);
            Assert.AreEqual("Ctrl+F1", loaded.KaraokeSoundEffects[0].HotkeyText);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [TestMethod]
    public async Task OpenAsync_CorruptJson_ReturnsNullSafely()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"corrupt-{Guid.NewGuid():N}.7zyx");
        try
        {
            await File.WriteAllTextAsync(filePath, "{ invalid json !!");
            using var reader = new ProjectService();
            var loaded = await reader.OpenAsync(filePath);
            Assert.IsNull(loaded);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [TestMethod]
    public async Task SevenZyx_RoundTrip_PreservesAllSettingsWebEffectsAndKaraokeHistories()
    {
        var filePath = Path.Combine(Path.GetTempPath(), $"full-{Guid.NewGuid():N}.7zyx");
        try
        {
            var writer = new ProjectService();
            var project = await writer.NewProjectAsync();
            project.HasSavedSettings = true;
            project.Settings.TvIdleTitle = "Sân khấu Gala 2026";
            project.Settings.QueueMode = "round_robin";
            project.Settings.GuestMaxQueuedSongs = 5;
            project.Settings.McTalkoverVolumePercent = 24;
            project.Settings.MasterVolume = 0.72;
            project.Settings.EmbeddedKaraokePort = 19292;
            project.WebSoundEffects = JsonNode.Parse("{\"pad1\":{\"url\":\"http://localhost/fx.mp3\",\"volume\":85}}");

            var pl = new PlaylistModel { Name = "Nhạc Sống", Type = PlaylistType.Audio };
            project.Playlists.Add(pl);
            project.ActivePlaylistId = pl.Id.ToString();
            project.Cues.Add(new CueModel
            {
                Title = "Intro Khai Mạc",
                PlaylistId = pl.Id.ToString(),
                FilePath = @"C:\Music\intro.mp3"
            });

            project.KaraokeState = new KaraokeSessionSnapshot
            {
                CurrentSong = JsonNode.Parse("{\"id\":\"vid-now\",\"title\":\"Vùng Lá Me Bay\"}"),
                Queue = new() { JsonNode.Parse("{\"id\":\"vid-q1\",\"title\":\"Chuyện Hoa Sim\",\"senderName\":\"Huy\"}")! },
                WatchHistory = new() { JsonNode.Parse("{\"id\":\"vid-h1\",\"title\":\"Thành Phố Buồn\"}")! },
                SearchHistory = new() { "bkt", "vùng lá me bay" },
                SavedPlaylists = new() { JsonNode.Parse("{\"id\":\"custom-1\",\"name\":\"Bolero Hay\"}")! },
                Favorites = new() { JsonValue.Create("vid-q1")! },
                QueueMode = "round_robin",
                AutoPlayNext = false,
                ShowStandbyQr = false
            };

            await writer.SaveAsAsync(filePath);

            var reader = new ProjectService();
            var loaded = await reader.OpenAsync(filePath);

            Assert.IsNotNull(loaded);
            Assert.IsTrue(loaded.HasSavedSettings);
            Assert.AreEqual("Sân khấu Gala 2026", loaded.Settings.TvIdleTitle);
            Assert.AreEqual("round_robin", loaded.Settings.QueueMode);
            Assert.AreEqual(5, loaded.Settings.GuestMaxQueuedSongs);
            Assert.AreEqual(24, loaded.Settings.McTalkoverVolumePercent);
            Assert.AreEqual(0.72, loaded.Settings.MasterVolume, 0.001);
            Assert.AreEqual(19292, loaded.Settings.EmbeddedKaraokePort);
            Assert.IsNotNull(loaded.WebSoundEffects);
            Assert.AreEqual(pl.Id.ToString(), loaded.ActivePlaylistId);
            Assert.AreEqual(1, loaded.Cues.Count);
            Assert.IsNotNull(loaded.KaraokeState);
            Assert.AreEqual("vid-now", loaded.KaraokeState.CurrentSong?["id"]?.GetValue<string>());
            Assert.AreEqual(1, loaded.KaraokeState.Queue.Count);
            Assert.AreEqual("vid-q1", loaded.KaraokeState.Queue[0]["id"]?.GetValue<string>());
            Assert.AreEqual(1, loaded.KaraokeState.WatchHistory.Count);
            Assert.AreEqual("vid-h1", loaded.KaraokeState.WatchHistory[0]["id"]?.GetValue<string>());
            CollectionAssert.AreEqual(new[] { "bkt", "vùng lá me bay" }, loaded.KaraokeState.SearchHistory);
            Assert.AreEqual("round_robin", loaded.KaraokeState.QueueMode);
            Assert.IsFalse(loaded.KaraokeState.AutoPlayNext);
            Assert.IsFalse(loaded.KaraokeState.ShowStandbyQr);
        }
        finally
        {
            if (File.Exists(filePath))
                File.Delete(filePath);
        }
    }

    [TestMethod]
    public void MainViewModel_AutoSavesSettingsSoundEffectsPlaylistsAndKaraokeHistoriesToSevenZyx()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-autosave-{Guid.NewGuid():N}");
        var webRoot = Path.Combine(tempDir, "wwwroot");
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "index.html"), "<html>ok</html>");
        var projectPath = Path.Combine(tempDir, "show-state.7zyx");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            MainViewModel? vm1 = null;
            MainViewModel? vm2 = null;
            SettingsService? st1 = null;
            SettingsService? st2 = null;
            BassAudioEngine? audio1 = null;
            BassAudioEngine? audio2 = null;
            LocalKaraokeServer? srv1 = null;
            LocalKaraokeServer? srv2 = null;
            YouTubeProxyService? yt1 = null;
            YouTubeProxyService? yt2 = null;
            HotkeyService? hk1 = null;
            HotkeyService? hk2 = null;

            try
            {
                var db1 = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, Path.Combine(tempDir, "db1.db"));
                db1.InitializeAsync().GetAwaiter().GetResult();
                st1 = new SettingsService(new SettingsRepository(db1, NullLogger<SettingsRepository>.Instance));
                audio1 = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                var fade1 = new FadeEngine(NullLogger<FadeEngine>.Instance);
                var cross1 = new CrossfadeEngine(audio1, fade1, NullLogger<CrossfadeEngine>.Instance);
                var meta1 = new MetadataService();
                var pre1 = new PreloadManager(audio1, NullLogger<PreloadManager>.Instance);
                var imp1 = new ImportService(meta1);
                var projSvc1 = new ProjectService(projectPath);
                var search1 = new SearchService();
                hk1 = new HotkeyService(NullLogger<HotkeyService>.Instance);
                var vp1 = new TestNoopVideoPlayerService();
                var hub1 = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
                yt1 = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
                srv1 = new LocalKaraokeServer(NullLogger<LocalKaraokeServer>.Instance, hub1, yt1, webRoot, Path.Combine(tempDir, "fx.json"), st1);
                srv1.StartAsync(0, allowLan: false).GetAwaiter().GetResult();

                var sc1 = new ServiceCollection();
                sc1.AddSingleton<IFadeEngine>(fade1);
                sc1.AddSingleton<IMetadataService>(meta1);
                using var p1 = sc1.BuildServiceProvider();

                vm1 = new MainViewModel(p1, audio1, imp1, projSvc1, search1, st1, hk1, vp1, pre1, cross1, srv1);
                vm1.InitializationTask.GetAwaiter().GetResult();

                Assert.IsTrue(File.Exists(projectPath), "Auto-save .7zyx file should be created automatically.");

                // Mutate setting + sound effect + desktop playlist + web Karaoke queue & search/watch history
                st1.Current.TvIdleTitle = "Phòng VIP Tự Động Lưu";
                st1.Current.KaraokeSoundEffects.Add(new KaraokeSoundEffect
                {
                    Id = "sfx-claps",
                    Name = "Tiếng vỗ tay",
                    FilePath = @"C:\SFX\clap.mp3",
                    Volume = 0.8
                });
                st1.SaveAsync().GetAwaiter().GetResult();
                vm1.AddPlaylistCommand.Execute(null);

                using (var http = new HttpClient())
                {
                    var postContent = new StringContent(
                        "{\"queue\":[{\"id\":\"yt-99\",\"title\":\"Bài Hát Chờ\"}],\"watchHistory\":[{\"id\":\"yt-01\",\"title\":\"Bài Đã Hát\"}],\"searchHistory\":[\"bkt\"],\"queueMode\":\"round_robin\"}",
                        System.Text.Encoding.UTF8,
                        "application/json");
                    var resp = http.PostAsync($"{srv1.LocalBaseUrl}/api/stage/persisted-state", postContent).GetAwaiter().GetResult();
                    Assert.IsTrue(resp.IsSuccessStatusCode);
                }

                vm1.FlushAutoSaveBlocking();
                vm1.Dispose();
                vm1 = null;
                srv1.DisposeAsync().AsTask().GetAwaiter().GetResult();
                srv1 = null;

                // Boot brand-new empty SQLite + new MainViewModel pointing at the same .7zyx file
                var db2 = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, Path.Combine(tempDir, "db2.db"));
                db2.InitializeAsync().GetAwaiter().GetResult();
                st2 = new SettingsService(new SettingsRepository(db2, NullLogger<SettingsRepository>.Instance));
                audio2 = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                var fade2 = new FadeEngine(NullLogger<FadeEngine>.Instance);
                var cross2 = new CrossfadeEngine(audio2, fade2, NullLogger<CrossfadeEngine>.Instance);
                var meta2 = new MetadataService();
                var pre2 = new PreloadManager(audio2, NullLogger<PreloadManager>.Instance);
                var imp2 = new ImportService(meta2);
                var projSvc2 = new ProjectService(projectPath);
                var search2 = new SearchService();
                hk2 = new HotkeyService(NullLogger<HotkeyService>.Instance);
                var vp2 = new TestNoopVideoPlayerService();
                var hub2 = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
                yt2 = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
                srv2 = new LocalKaraokeServer(NullLogger<LocalKaraokeServer>.Instance, hub2, yt2, webRoot, Path.Combine(tempDir, "fx.json"), st2);

                var sc2 = new ServiceCollection();
                sc2.AddSingleton<IFadeEngine>(fade2);
                sc2.AddSingleton<IMetadataService>(meta2);
                using var p2 = sc2.BuildServiceProvider();

                vm2 = new MainViewModel(p2, audio2, imp2, projSvc2, search2, st2, hk2, vp2, pre2, cross2, srv2);
                vm2.InitializationTask.GetAwaiter().GetResult();

                Assert.AreEqual("Phòng VIP Tự Động Lưu", st2.Current.TvIdleTitle);
                Assert.AreEqual(1, st2.Current.KaraokeSoundEffects.Count);
                Assert.AreEqual("Tiếng vỗ tay", st2.Current.KaraokeSoundEffects[0].Name);
                Assert.IsTrue(vm2.Playlists.Any(pl => pl.Type == PlaylistType.Audio));

                var restoredState = srv2.GetPersistedKaraokeState();
                Assert.AreEqual(1, restoredState.Queue.Count);
                Assert.AreEqual("yt-99", restoredState.Queue[0]["id"]?.GetValue<string>());
                Assert.AreEqual(1, restoredState.WatchHistory.Count);
                Assert.AreEqual("yt-01", restoredState.WatchHistory[0]["id"]?.GetValue<string>());
                CollectionAssert.AreEqual(new[] { "bkt" }, restoredState.SearchHistory);
                Assert.AreEqual("round_robin", restoredState.QueueMode);
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
            finally
            {
                try { vm1?.Dispose(); } catch { }
                try { vm2?.Dispose(); } catch { }
                try { hk1?.Dispose(); } catch { }
                try { hk2?.Dispose(); } catch { }
                try { audio1?.Dispose(); } catch { }
                try { audio2?.Dispose(); } catch { }
                try { srv1?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { srv2?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { yt1?.Dispose(); } catch { }
                try { yt2?.Dispose(); } catch { }
                try { st1?.Dispose(); } catch { }
                try { st2?.Dispose(); } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }

        if (staEx is not null)
            Assert.Fail($"MainViewModel auto-save .7zyx test failed: {staEx}");
    }

    private sealed class TestNoopVideoPlayerService : IVideoPlayerService
    {
        public bool IsOutputArmed => false;
        public bool IsPlaying => false;
        public Guid? ActiveOwnerId => null;
        public LedOutputProfile ActiveLedProfile { get; private set; } = LedOutputProfile.CreatePresets()[0].Clone();
        public LedTestPattern? ActiveTestPattern => null;
        public long TestPatternVersion => 0;
        public long SafeSceneVersion => 0;
        public bool IsBlackout => false;
        public bool IsMuted => false;
        public bool IsStandby => false;
        public bool IsFrozen => false;
        public bool IsSafeScene => false;
        public bool IsEventBackdropActive => false;
        public bool IsCountdownActive => false;
        public bool IsMarqueeActive => false;
        public string ActiveMarqueeText => string.Empty;
        public bool ActiveMarqueeAtTop => false;
        public System.Windows.Forms.Screen? TargetScreen => null;
        public bool IsWindowedOutput => false;
        public bool IsPreviewOnlyOutput => false;
        public ShowCuePlayer.Views.VideoWindow? OutputWindow => null;
        public event EventHandler<Guid>? MediaEnded { add { } remove { } }
        public event EventHandler? WindowCreated { add { } remove { } }
        public event EventHandler? OutputStateChanged { add { } remove { } }
        public Task<bool> PrepareAsync(string filePath) => Task.FromResult(true);
        public Task<bool> PlayAsync(Guid ownerId, string filePath, double volume = 1.0, bool loop = false, double startSeconds = 0) => Task.FromResult(true);
        public void Pause() { }
        public void Resume() { }
        public bool Restart(Guid ownerId) => true;
        public void Stop(Guid ownerId) { }
        public double GetPosition() => 0;
        public double GetDuration() => 0;
        public void Seek(double positionSeconds) { }
        public void Stop() { }
        public void SetVolume(double volume) { }
        public void SetMasterVolume(double masterVolume) { }
        public void SetMuted(bool enabled) { }
        public void SetLoop(bool enabled) { }
        public void SetImageStretchMode(System.Windows.Media.Stretch stretch) { }
        public void SetSlideCaption(string? caption) { }
        public void ShowKaraokeProgram(bool autoResumeMedia = false) { }
        public System.Collections.Generic.List<System.Windows.Forms.Screen> GetAvailableScreens() => new(System.Windows.Forms.Screen.AllScreens);
        public void ApplyLedProfile(LedOutputProfile profile) => ActiveLedProfile = profile;
        public void ShowTestPattern(LedTestPattern pattern) { }
        public void ClearTestPattern() { }
        public void SetBlackout(bool enabled) { }
        public void ShowStandby() { }
        public void SetFreeze(bool enabled) { }
        public bool ShowSafeScene(string? imagePath) => false;
        public void ClearSafeScene() { }
        public bool SetEventBackdrop(bool enabled, string? imagePath = null) => false;
        public void StartCountdown(int totalSeconds, string? title = null) { }
        public void StopCountdown() { }
        public void SetMarquee(string? text, bool atTop = false) { }
        public void ApplyStagePreferences(string? backdropStretchMode, string? marqueeSpeed, string? marqueeSize) { }
        public Task<bool> FadeProgramMaskAsync(bool toBlack, double durationSeconds) => Task.FromResult(true);
        public void ClearProgramTransitionMask() { }
        public void CancelPendingProgramStart() { }
        public void SetOutputEnabled(bool enabled) { }
        public void EnsureOutputArmed() { }
        public void SetPreviewOnlyOutput() { }
        public void SetWindowedOutput(bool windowed, System.Windows.Forms.Screen? screen = null) { }
        public void SetTargetScreen(System.Windows.Forms.Screen? screen, bool forceFullscreen = false) { }
        public void CaptureOutputScreenshot() { }
    }
}
