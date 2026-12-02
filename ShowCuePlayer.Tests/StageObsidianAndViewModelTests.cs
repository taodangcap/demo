using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ShowCuePlayer.AudioEngine;
using ShowCuePlayer.Database;
using ShowCuePlayer.Database.Repositories;
using ShowCuePlayer.Models;
using ShowCuePlayer.Services;
using ShowCuePlayer.ViewModels;
using ShowCuePlayer.Views;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Packaging;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Forms;
using System.Windows.Media;

namespace ShowCuePlayer.Tests;

[TestClass]
public sealed class StageObsidianAndViewModelTests
{
    private sealed class FakeVideoPlayerService : IVideoPlayerService
    {
        public bool IsOutputArmed { get; set; }
        public bool IsPlaying { get; set; }
        public Guid? ActiveOwnerId { get; set; }
        public LedOutputProfile ActiveLedProfile { get; private set; } = LedOutputProfile.CreatePresets()[0].Clone();
        public LedTestPattern? ActiveTestPattern { get; private set; }
        public long TestPatternVersion { get; private set; }
        public long SafeSceneVersion { get; private set; }
        public bool IsBlackout { get; private set; }
        public bool IsMuted { get; private set; }
        public bool IsStandby { get; private set; }
        public bool IsFrozen { get; private set; }
        public bool IsSafeScene { get; private set; }
        public bool IsEventBackdropActive { get; private set; }
        public bool IsCountdownActive { get; private set; }
        public bool IsMarqueeActive => !string.IsNullOrWhiteSpace(ActiveMarqueeText);
        public string ActiveMarqueeText { get; private set; } = string.Empty;
        public bool ActiveMarqueeAtTop { get; private set; }
        public Screen? TargetScreen { get; private set; }
        public bool IsWindowedOutput { get; private set; }
        public bool IsPreviewOnlyOutput { get; private set; }
        public VideoWindow? OutputWindow => null;

        public event EventHandler<Guid>? MediaEnded;
        public void RaiseMediaEnded(Guid ownerId) => MediaEnded?.Invoke(this, ownerId);
        public event EventHandler? WindowCreated { add { } remove { } }
        public event EventHandler? OutputStateChanged;

        public Task<bool> PrepareAsync(string filePath) => Task.FromResult(true);
        public System.Windows.Media.Stretch LastImageStretchMode { get; private set; } = System.Windows.Media.Stretch.Uniform;
        public string? LastPlayedPath { get; private set; }
        public string? LastSlideCaption { get; private set; }
        public double LastStartSeconds { get; private set; }
        public Task<bool> PlayAsync(Guid ownerId, string filePath, double volume = 1.0, bool loop = false, double startSeconds = 0)
        {
            IsOutputArmed = true;
            ActiveOwnerId = ownerId;
            LastPlayedPath = filePath;
            LastStartSeconds = startSeconds;
            IsPlaying = true;
            OutputStateChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(true);
        }
        public void Pause() => IsPlaying = false;
        public void Resume() => IsPlaying = true;
        public bool Restart(Guid ownerId) => true;
        public void Stop(Guid ownerId) => IsPlaying = false;
        public double GetPosition() => 0;
        public double GetDuration() => 0;
        public void Seek(double positionSeconds) { }
        public void Stop() => IsPlaying = false;
        public void SetVolume(double volume) { }
        public void SetMasterVolume(double masterVolume) { }
        public void SetMuted(bool enabled) => IsMuted = enabled;
        public void SetLoop(bool enabled) { }
        public void SetImageStretchMode(System.Windows.Media.Stretch stretch) => LastImageStretchMode = stretch;
        public void SetSlideCaption(string? caption) => LastSlideCaption = caption;
        public void ShowKaraokeProgram(bool autoResumeMedia = false) { IsPlaying = false; ActiveOwnerId = null; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public List<Screen> GetAvailableScreens() => new(Screen.AllScreens);
        public void ApplyLedProfile(LedOutputProfile profile) => ActiveLedProfile = profile;
        public void ShowTestPattern(LedTestPattern pattern) { ActiveTestPattern = pattern; TestPatternVersion++; }
        public void ClearTestPattern() { ActiveTestPattern = null; TestPatternVersion++; }
        public void SetBlackout(bool enabled) { IsBlackout = enabled; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void ShowStandby() { IsStandby = true; IsPlaying = false; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void SetFreeze(bool enabled) { IsFrozen = enabled; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public bool ShowSafeScene(string? imagePath) { IsSafeScene = true; SafeSceneVersion++; return true; }
        public void ClearSafeScene() { IsSafeScene = false; SafeSceneVersion++; }
        public bool SetEventBackdrop(bool enabled, string? imagePath = null) { IsEventBackdropActive = enabled; OutputStateChanged?.Invoke(this, EventArgs.Empty); return true; }
        public void StartCountdown(int totalSeconds, string? title = null) { IsCountdownActive = true; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void StopCountdown() { IsCountdownActive = false; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void SetMarquee(string? text, bool atTop = false)
        {
            ActiveMarqueeText = text?.Trim() ?? string.Empty;
            ActiveMarqueeAtTop = atTop;
            if (!string.IsNullOrWhiteSpace(ActiveMarqueeText)) IsOutputArmed = true;
            OutputStateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void ApplyStagePreferences(string? backdropStretchMode, string? marqueeSpeed, string? marqueeSize) { }
        public Task<bool> FadeProgramMaskAsync(bool toBlack, double durationSeconds) => Task.FromResult(true);
        public void ClearProgramTransitionMask() { }
        public void CancelPendingProgramStart() { }
        public void SetOutputEnabled(bool enabled) { IsOutputArmed = enabled; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void EnsureOutputArmed() { IsOutputArmed = true; OutputStateChanged?.Invoke(this, EventArgs.Empty); }
        public void SetPreviewOnlyOutput()
        {
            IsPreviewOnlyOutput = true;
            IsWindowedOutput = false;
            OutputStateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void SetWindowedOutput(bool windowed, Screen? screen = null)
        {
            IsWindowedOutput = windowed;
            IsPreviewOnlyOutput = false;
            TargetScreen = screen;
            OutputStateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void SetTargetScreen(Screen? screen, bool forceFullscreen = false)
        {
            TargetScreen = screen;
            IsPreviewOnlyOutput = false;
            IsWindowedOutput = false;
            OutputStateChanged?.Invoke(this, EventArgs.Empty);
        }
        public void CaptureOutputScreenshot() { }
    }

    [TestMethod]
    public void KaraokeSoundEffect_ComputePlaybackProgress_HandlesBoundariesAndInvalidValues()
    {
        Assert.AreEqual(0.0, KaraokeSoundEffect.ComputePlaybackProgress(1.0, 0.0));
        Assert.AreEqual(0.0, KaraokeSoundEffect.ComputePlaybackProgress(1.0, -5.0));
        Assert.AreEqual(0.0, KaraokeSoundEffect.ComputePlaybackProgress(-2.0, 10.0));
        Assert.AreEqual(0.0, KaraokeSoundEffect.ComputePlaybackProgress(double.NaN, 10.0));
        Assert.AreEqual(0.0, KaraokeSoundEffect.ComputePlaybackProgress(2.0, double.PositiveInfinity));
        Assert.AreEqual(0.25, KaraokeSoundEffect.ComputePlaybackProgress(1.5, 6.0), 0.0001);
        Assert.AreEqual(1.0, KaraokeSoundEffect.ComputePlaybackProgress(12.0, 6.0), 0.0001);
    }

    [TestMethod]
    public void KaraokeSoundEffect_UpdatePlaybackProgress_UpdatesDisplayAndNotifications()
    {
        var effect = new KaraokeSoundEffect { Name = "Trống dồn" };
        Assert.AreEqual("--:--", effect.DurationDisplay);
        Assert.AreEqual(string.Empty, effect.HotkeyBadgeText);

        var changed = new List<string>();
        effect.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null)
                changed.Add(e.PropertyName);
        };

        effect.HotkeyText = "  Ctrl+1  ";
        Assert.AreEqual("Ctrl+1", effect.HotkeyBadgeText);
        CollectionAssert.Contains(changed, nameof(KaraokeSoundEffect.HotkeyBadgeText));

        effect.IsPlaying = true;
        effect.UpdatePlaybackProgress(3.2, 12.0);
        Assert.AreEqual(12.0, effect.DurationSeconds, 0.0001);
        Assert.AreEqual(3.2, effect.PositionSeconds, 0.0001);
        Assert.AreEqual(3.2 / 12.0, effect.PlaybackProgress, 0.0001);
        Assert.AreEqual("0:03 / 0:12", effect.DurationDisplay);
        CollectionAssert.Contains(changed, nameof(KaraokeSoundEffect.PlaybackProgress));
        CollectionAssert.Contains(changed, nameof(KaraokeSoundEffect.DurationDisplay));

        effect.IsPlaying = false;
        effect.IsPaused = false;
        Assert.AreEqual("0:12", effect.DurationDisplay);
    }

    [TestMethod]
    public void StageObsidianTheme_DefinesExpectedPaletteAndModularStyles()
    {
        var demoRoot = FindDemoRootDirectory();
        var colorsUri = new Uri(Path.Combine(demoRoot, "Assets", "Themes", "Colors.xaml"), UriKind.Absolute).AbsoluteUri;
        var stylesUri = new Uri(Path.Combine(demoRoot, "Assets", "Themes", "Styles.xaml"), UriKind.Absolute).AbsoluteUri;
        var xaml = $"""
            <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                <ResourceDictionary.MergedDictionaries>
                    <ResourceDictionary Source="{System.Security.SecurityElement.Escape(colorsUri)}"/>
                    <ResourceDictionary Source="{System.Security.SecurityElement.Escape(stylesUri)}"/>
                </ResourceDictionary.MergedDictionaries>
            </ResourceDictionary>
            """;

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            try
            {
                var res = (ResourceDictionary)System.Windows.Markup.XamlReader.Parse(xaml);

                AssertBrushHex(res, "BgDeepBrush", "#121417");
                AssertBrushHex(res, "BgBaseBrush", "#181B20");
                AssertBrushHex(res, "BgPanelBrush", "#1F242B");
                AssertBrushHex(res, "BgCardBrush", "#272D36");
                AssertBrushHex(res, "BorderSubtleBrush", "#2E3540");
                AssertBrushHex(res, "AccentPrimaryBrush", "#2563EB");
                AssertBrushHex(res, "AccentHoverBrush", "#3B82F6");
                AssertBrushHex(res, "LiveEmeraldBrush", "#10B981");
                AssertBrushHex(res, "PlayingGreenBrush", "#10B981");
                AssertBrushHex(res, "DangerBrush", "#EF4444");
                AssertBrushHex(res, "AmberBrush", "#F59E0B");
                AssertBrushHex(res, "PausedAmberBrush", "#F59E0B");
                AssertBrushHex(res, "VioletBrush", "#8B5CF6");

                foreach (var styleKey in new[]
                {
                    "FlatButtonStyle",
                    "AccentButtonStyle",
                    "TabularNumberTextStyle",
                    "ObsidianSurfaceCardStyle",
                    "ObsidianPillBorderStyle",
                    "ObsidianActionButtonStyle",
                    "ObsidianPrimaryButtonStyle",
                    "ObsidianSuccessButtonStyle",
                    "ObsidianAmberButtonStyle",
                    "ObsidianDangerButtonStyle",
                    "StageEventPillButtonStyle",
                    "SoundboardPadButtonStyle"
                })
                {
                    Assert.IsInstanceOfType<Style>(res[styleKey], $"Missing or invalid style '{styleKey}'.");
                }
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staEx is not null)
            Assert.Fail($"Theme verification failed: {staEx}");
    }

    [TestMethod]
    public void MainViewModel_ModularPropertiesAndSoundboardLogic_WorkCohesively()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-p4-{Guid.NewGuid():N}");
        var webRoot = Path.Combine(tempDir, "wwwroot");
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "index.html"), "<html>ok</html>");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            MainViewModel? vm = null;
            SettingsService? settingsSvc = null;
            BassAudioEngine? audio = null;
            LocalKaraokeServer? server = null;
            YouTubeProxyService? youtube = null;
            IHotkeyService? hotkeys = null;

            try
            {
                var db = DatabaseService.CreateForPath(
                    NullLogger<DatabaseService>.Instance,
                    Path.Combine(tempDir, "test.db"));
                db.InitializeAsync().GetAwaiter().GetResult();
                var repo = new SettingsRepository(db, NullLogger<SettingsRepository>.Instance);
                settingsSvc = new SettingsService(repo);
                audio = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                var fade = new FadeEngine(NullLogger<FadeEngine>.Instance);
                var crossfade = new CrossfadeEngine(audio, fade, NullLogger<CrossfadeEngine>.Instance);
                var metadata = new MetadataService();
                var preload = new PreloadManager(audio, NullLogger<PreloadManager>.Instance);
                var import = new ImportService(metadata);
                var project = new ProjectService();
                var search = new SearchService();
                hotkeys = new HotkeyService(NullLogger<HotkeyService>.Instance);
                var videoPlayer = new FakeVideoPlayerService();
                var hub = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
                youtube = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
                server = new LocalKaraokeServer(
                    NullLogger<LocalKaraokeServer>.Instance,
                    hub,
                    youtube,
                    webRoot,
                    Path.Combine(tempDir, "effects.json"),
                    settingsSvc);

                var services = new ServiceCollection();
                services.AddSingleton<IFadeEngine>(fade);
                services.AddSingleton<IMetadataService>(metadata);
                using var provider = services.BuildServiceProvider();

                vm = new MainViewModel(
                    provider, audio, import, project, search, settingsSvc,
                    hotkeys, videoPlayer, preload, crossfade, server);
                vm.InitializationTask.GetAwaiter().GetResult();

                // 1. Server badge before embedded server starts
                Assert.AreEqual("huy.sale", vm.EmbeddedServerBadgeText);

                // 2. OBS PROGRAM Tally state transitions
                Assert.AreEqual("OFF", vm.ProgramTallyState);
                Assert.AreEqual("● OFFLINE", vm.ProgramTallyText);

                videoPlayer.SetPreviewOnlyOutput();
                vm.SetKaraokeOutputOn(true);
                Assert.AreEqual("PREVIEW", vm.ProgramTallyState);
                Assert.AreEqual("● PREVIEW", vm.ProgramTallyText);

                var primaryScreen = Screen.AllScreens[0];
                videoPlayer.SetWindowedOutput(true, primaryScreen);
                vm.RefreshProgramTally();
                Assert.AreEqual("LIVE", vm.ProgramTallyState);
                Assert.AreEqual("● LIVE · CỬA SỔ", vm.ProgramTallyText);

                videoPlayer.SetTargetScreen(primaryScreen, forceFullscreen: true);
                vm.RefreshProgramTally();
                Assert.AreEqual("LIVE", vm.ProgramTallyState);
                StringAssert.Contains(vm.ProgramTallyText, "● LIVE · ");
                StringAssert.EndsWith(vm.ProgramTallyText, " FULL");

                // 3. Header Now-Playing visual states
                vm.ApplyKaraokeBridgeState("playing", "Nơi Tình Yêu Bắt Đầu");
                Assert.AreEqual("Playing", vm.KaraokePlaybackVisualState);
                Assert.AreEqual("Nơi Tình Yêu Bắt Đầu", vm.KaraokeNowTitle);

                vm.ApplyKaraokeBridgeState("paused", null);
                Assert.AreEqual("Paused", vm.KaraokePlaybackVisualState);
                Assert.AreEqual("⏸ Nơi Tình Yêu Bắt Đầu", vm.KaraokeNowTitle);

                vm.SetKaraokeStoppedState();
                Assert.AreEqual("Idle", vm.KaraokePlaybackVisualState);
                Assert.AreEqual("Idle", vm.KaraokeNowTitle);

                // 4. Soundboard module sync, live progress & hotkey conflict detection
                var pad1 = new KaraokeSoundEffect { Name = "Vỗ tay", HotkeyText = "Ctrl+1" };
                var pad2 = new KaraokeSoundEffect { Name = "Cười", HotkeyText = "" };
                settingsSvc.Current.KaraokeSoundEffects.Add(pad1);
                settingsSvc.Current.KaraokeSoundEffects.Add(pad2);
                vm.SyncSoundEffectsFromSettings();
                Assert.IsTrue(vm.HasSoundEffects);
                Assert.AreEqual("2", vm.SoundEffectCountText);
                Assert.AreEqual(2, vm.SoundEffects.Count);

                vm.UpdateSoundEffectLiveProgress(pad1, 2.5, 10.0);
                Assert.AreEqual(0.25, pad1.PlaybackProgress, 0.0001);
                vm.ResetSoundEffectProgress(pad1);
                Assert.AreEqual(0.0, pad1.PlaybackProgress, 0.0001);

                var conflict = vm.GetSoundEffectHotkeyConflict(pad2, "F9");
                Assert.IsNotNull(conflict, "F9 is reserved for EventMcTalkover and should report a conflict.");
            }
            catch (Exception ex)
            {
                staEx = ex;
            }
            finally
            {
                try { vm?.Dispose(); } catch { }
                try { hotkeys?.Dispose(); } catch { }
                try { audio?.Dispose(); } catch { }
                try { server?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { youtube?.Dispose(); } catch { }
                try { settingsSvc?.Dispose(); } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }

        if (staEx is not null)
            Assert.Fail($"MainViewModel STA test failed: {staEx}");
    }

    [TestMethod]
    public void VideoWindow_ComputeProgramCanvasSize_FillsFull16By9AndPreservesLedModes()
    {
        var fullHd = LedOutputProfile.CreatePresets().First(p => p.Id == "full-hd");
        var hd = LedOutputProfile.CreatePresets().First(p => p.Id == "hd");
        var ledWide = LedOutputProfile.CreatePresets().First(p => p.Id == "led-wide");

        // 150% DPI 1080p logical size (1280x720) fills edge-to-edge
        var scaled150 = Views.VideoWindow.ComputeProgramCanvasSize(1280, 720, fullHd, new DpiScale(1.5, 1.5));
        Assert.AreEqual(1280.0, scaled150.Width, 0.01);
        Assert.AreEqual(720.0, scaled150.Height, 0.01);

        // Near-16:9 1366x768 snaps edge-to-edge instead of leaving a 1px sliver
        var laptop1366 = Views.VideoWindow.ComputeProgramCanvasSize(1366, 768, fullHd, new DpiScale(1.0, 1.0));
        Assert.AreEqual(1366.0, laptop1366.Width, 0.01);
        Assert.AreEqual(768.0, laptop1366.Height, 0.01);

        // Stretch fills arbitrary non-16:9 panels
        var stretched = Views.VideoWindow.ComputeProgramCanvasSize(
            1920,
            1200,
            LedOutputProfile.CreateCustom("Stretch", 1920, 1080, LedScalingMode.Stretch),
            new DpiScale(1.0, 1.0));
        Assert.AreEqual(1920.0, stretched.Width, 0.01);
        Assert.AreEqual(1200.0, stretched.Height, 0.01);

        // PixelPerfect divides physical canvas dimensions by monitor DPI
        var pixelPerfect = Views.VideoWindow.ComputeProgramCanvasSize(
            1920,
            1080,
            LedOutputProfile.CreateCustom("1:1 HD", hd.CanvasWidth, hd.CanvasHeight, LedScalingMode.PixelPerfect),
            new DpiScale(1.5, 1.5));
        Assert.AreEqual(1280.0 / 1.5, pixelPerfect.Width, 0.01);
        Assert.AreEqual(720.0 / 1.5, pixelPerfect.Height, 0.01);

        // Non-16:9 LED wide profile (3:1, e.g. 2880x960) stays letterboxed inside 16:9 (1920x640)
        var wide = Views.VideoWindow.ComputeProgramCanvasSize(1920, 1080, ledWide, new DpiScale(1.0, 1.0));
        double expectedWideHeight = 1920.0 * ledWide.CanvasHeight / ledWide.CanvasWidth;
        Assert.IsTrue(expectedWideHeight < 1080.0);
        Assert.AreEqual(1920.0, wide.Width, 0.01);
        Assert.AreEqual(expectedWideHeight, wide.Height, 0.01);

        // 4:3 host display (e.g. 1024x768 CI VM): 16:9 Fit letterboxes to 1024x576 while Stretch fills 1024x768
        var vmFit = Views.VideoWindow.ComputeProgramCanvasSize(1024, 768, fullHd, new DpiScale(1.0, 1.0));
        Assert.AreEqual(1024.0, vmFit.Width, 0.01);
        Assert.AreEqual(576.0, vmFit.Height, 0.01);
    }

    [TestMethod]
    public void MainWindow_ComputeProgramFrameHeight_UsesFull16By9WithoutCramped152Cap()
    {
        // Standard 1080p desktop (~396 DIP preview width) uses full 16:9 (~222.75 DIPs), not clamped to 152.
        var desktop1080 = MainWindow.ComputeProgramFrameHeight(396.0, 1032.0);
        Assert.AreEqual(396.0 * 9.0 / 16.0, desktop1080, 0.01);

        // 1080p @ 125% DPI (864 DIP tall window) still fits full 16:9 cleanly.
        var laptop125 = MainWindow.ComputeProgramFrameHeight(396.0, 864.0);
        Assert.AreEqual(396.0 * 9.0 / 16.0, laptop125, 0.01);

        // Compact 720 DIP tall windows cap safely to protect Soundboard vertical space.
        var compact720 = MainWindow.ComputeProgramFrameHeight(396.0, 720.0);
        Assert.AreEqual(148.0, compact720, 0.01);

        // Invalid widths fall back safely.
        Assert.AreEqual(180.0, MainWindow.ComputeProgramFrameHeight(0.0, 1000.0), 0.01);
    }

    [TestMethod]
    public void MainWindow_HasSaveAndOpen7zyxProjectButtons_AndDialogHelpersWork()
    {
        var xaml = File.ReadAllText(Path.Combine(FindDemoRootDirectory(), "Views", "MainWindow.xaml"));
        Assert.IsTrue(xaml.Contains("x:Name=\"BtnSaveProjectFile\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("Command=\"{Binding SaveProjectAsCommand}\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("x:Name=\"BtnOpenProjectFile\"", StringComparison.Ordinal));
        Assert.IsTrue(xaml.Contains("Command=\"{Binding OpenProjectCommand}\"", StringComparison.Ordinal));

        Assert.AreEqual("ShowCueProject.7zyx", MainViewModel.BuildDefaultProjectFileName(null));
        Assert.AreEqual("ShowCueProject.7zyx", MainViewModel.BuildDefaultProjectFileName("   "));
        Assert.AreEqual("Gala_TiecCuoi.7zyx", MainViewModel.BuildDefaultProjectFileName("Gala/TiecCuoi.7zyx"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-proj-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var autoSavePath = Path.Combine(tempDir, "autosave.7zyx");
            var userDir = Path.Combine(tempDir, "Shows");
            Directory.CreateDirectory(userDir);
            var userProjectPath = Path.Combine(userDir, "DemNhac.7zyx");

            // Skips internal autosave file and resolves the real user folder when present.
            Assert.AreEqual(
                userDir,
                MainViewModel.ResolveProjectDialogInitialDirectory(autoSavePath, userProjectPath, autoSavePath));
            Assert.AreEqual(
                userDir,
                MainViewModel.ResolveProjectDialogInitialDirectory(userProjectPath, null, autoSavePath));
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void ShareUrlAndTunnelExtraction_SeparateGuestAndFullLinksCleanly()
    {
        var guestUrl = MainViewModel.BuildShareUrl(
            "https://fast-cat-moon.trycloudflare.com/",
            "MIXH88",
            "1234",
            embedPin: true,
            isFullPermission: false,
            operatorKey: "secret-admin-key");
        Assert.IsTrue(guestUrl.Contains("session=MIXH88", StringComparison.Ordinal));
        Assert.IsTrue(guestUrl.Contains("guest=1", StringComparison.Ordinal));
        Assert.IsTrue(guestUrl.Contains("pwd=1234", StringComparison.Ordinal));
        Assert.IsFalse(guestUrl.Contains("adminKey", StringComparison.Ordinal));
        Assert.IsFalse(guestUrl.Contains("op=1", StringComparison.Ordinal));

        var fullUrl = MainViewModel.BuildShareUrl(
            "https://fast-cat-moon.trycloudflare.com/remote",
            "MIXH88",
            "1234",
            embedPin: false,
            isFullPermission: true,
            operatorKey: "secret-admin-key");
        Assert.IsTrue(fullUrl.Contains("session=MIXH88", StringComparison.Ordinal));
        Assert.IsTrue(fullUrl.Contains("op=1", StringComparison.Ordinal));
        Assert.IsTrue(fullUrl.Contains("adminKey=secret-admin-key", StringComparison.Ordinal));
        Assert.IsFalse(fullUrl.Contains("guest=1", StringComparison.Ordinal));
        Assert.IsFalse(fullUrl.Contains("pwd=", StringComparison.Ordinal));

        Assert.AreEqual(
            "https://three-leaves-draws-sticky.trycloudflare.com",
            KaraokeTunnelService.TryExtractQuickTunnelUrl(
                "2026-12-01T10:00:00Z INF |  https://three-leaves-draws-sticky.trycloudflare.com  |"));
        Assert.IsNull(KaraokeTunnelService.TryExtractQuickTunnelUrl("ERR failed to connect"));
        Assert.IsNull(KaraokeTunnelService.TryExtractQuickTunnelUrl(null));
    }

    [TestMethod]
    public void ShowDeck_VideoSlideAndSevenZyxRoundTrip_WorkCohesively()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"scp-showdeck-{Guid.NewGuid():N}");
        var webRoot = Path.Combine(tempDir, "wwwroot");
        Directory.CreateDirectory(webRoot);
        File.WriteAllText(Path.Combine(webRoot, "index.html"), "<html>ok</html>");
        var videoFile = Path.Combine(tempDir, "sponsor_intro.mp4");
        var videoFile2 = Path.Combine(tempDir, "second_clip.mp4");
        var audioFile = Path.Combine(tempDir, "gala_jingle.wav");
        File.WriteAllBytes(videoFile, new byte[] { 0x00, 0x00, 0x00, 0x18 });
        File.WriteAllBytes(videoFile2, new byte[] { 0x00, 0x00, 0x00, 0x18 });
        File.WriteAllBytes(audioFile, new byte[] { 0x52, 0x49, 0x46, 0x46 });
        var slide1 = CreateTinyPngFile(Path.Combine(tempDir, "slide_01.png"));
        var slideVideo = Path.Combine(tempDir, "slide_motion.mp4");
        File.WriteAllBytes(slideVideo, new byte[] { 0x00, 0x00, 0x00, 0x18 });
        var slide2 = CreateTinyPngFile(Path.Combine(tempDir, "slide_02.png"));
        var projectPath = Path.Combine(tempDir, "event-show.7zyx");

        Exception? staEx = null;
        var thread = new Thread(() =>
        {
            MainViewModel? vm1 = null;
            MainViewModel? vm2 = null;
            SettingsService? settingsSvc1 = null;
            SettingsService? settingsSvc2 = null;
            BassAudioEngine? audio1 = null;
            BassAudioEngine? audio2 = null;
            LocalKaraokeServer? server1 = null;
            LocalKaraokeServer? server2 = null;
            YouTubeProxyService? yt1 = null;
            YouTubeProxyService? yt2 = null;
            IHotkeyService? hk1 = null;
            IHotkeyService? hk2 = null;

            try
            {
                var db1 = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, Path.Combine(tempDir, "d1.db"));
                db1.InitializeAsync().GetAwaiter().GetResult();
                settingsSvc1 = new SettingsService(new SettingsRepository(db1, NullLogger<SettingsRepository>.Instance));
                audio1 = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                var fade1 = new FadeEngine(NullLogger<FadeEngine>.Instance);
                var cross1 = new CrossfadeEngine(audio1, fade1, NullLogger<CrossfadeEngine>.Instance);
                var meta1 = new MetadataService();
                var pre1 = new PreloadManager(audio1, NullLogger<PreloadManager>.Instance);
                var imp1 = new ImportService(meta1);
                var proj1 = new ProjectService(projectPath);
                var search1 = new SearchService();
                hk1 = new HotkeyService(NullLogger<HotkeyService>.Instance);
                var vp1 = new FakeVideoPlayerService();
                var hub1 = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
                yt1 = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
                server1 = new LocalKaraokeServer(NullLogger<LocalKaraokeServer>.Instance, hub1, yt1, webRoot, Path.Combine(tempDir, "fx1.json"), settingsSvc1);

                var sc1 = new ServiceCollection();
                sc1.AddSingleton<IFadeEngine>(fade1);
                sc1.AddSingleton<IMetadataService>(meta1);
                using var p1 = sc1.BuildServiceProvider();

                vm1 = new MainViewModel(p1, audio1, imp1, proj1, search1, settingsSvc1, hk1, vp1, pre1, cross1, server1);
                vm1.InitializationTask.GetAwaiter().GetResult();

                // 1. Add Video + Audio Show Cues, verify trim math, metadata, conflict check & filtering
                var addedCues = vm1.AddShowCuesFromPathsAsync(new[] { videoFile, videoFile2, audioFile }).GetAwaiter().GetResult();
                Assert.AreEqual(3, addedCues);
                Assert.AreEqual(3, vm1.ShowStageCues.Count);
                Assert.AreEqual(ShowCueKind.Video, vm1.ShowStageCues[0].Kind);
                Assert.AreEqual(ShowCueKind.Video, vm1.ShowStageCues[1].Kind);
                Assert.AreEqual(ShowCueKind.Audio, vm1.ShowStageCues[2].Kind);

                var videoCue1 = vm1.ShowStageCues[0];
                var videoCue2 = vm1.ShowStageCues[1];
                var audioCue = vm1.ShowStageCues[2];

                videoCue1.StartSeconds = 12.5;
                videoCue1.EndSeconds = 42.5;
                videoCue1.Category = "INTRO";
                videoCue1.AccentColorHex = "#3B82F6";
                videoCue1.Notes = "MC goi dau re";
                videoCue1.HotkeyText = "Ctrl+Shift+9";
                vm1.NotifyShowCueEdited(videoCue1);

                Assert.IsTrue(videoCue1.HasTrimRange);
                Assert.IsTrue(videoCue1.HasHotkey);
                Assert.AreEqual("INTRO", videoCue1.CategoryDisplay);
                Assert.IsNull(vm1.GetShowCueHotkeyConflict(videoCue1, "Ctrl+Shift+9"));
                Assert.IsNotNull(vm1.GetShowCueHotkeyConflict(videoCue2, "Ctrl+Shift+9"));
                Assert.IsNotNull(vm1.GetShowCueHotkeyConflict(videoCue2, "F9"));

                videoCue1.UpdatePlaybackProgress(22.5, 90.0);
                videoCue1.IsPlaying = true;
                Assert.AreEqual("-0:20", videoCue1.RemainingDisplay);
                videoCue1.ResetPlaybackState();

                vm1.SetShowCueFilterCommand.Execute("AUDIO");
                Assert.AreEqual(1, vm1.FilteredShowCues.Count);
                Assert.AreEqual(ShowCueKind.Audio, vm1.FilteredShowCues[0].Kind);
                vm1.SetShowCueFilterCommand.Execute("ALL");
                Assert.AreEqual(3, vm1.FilteredShowCues.Count);

                // 2. Play local trimmed Video Cue onto PROGRAM with Sequential Video Auto-Next
                vm1.VideoCueAutoNext = true;
                Assert.AreEqual("KARAOKE", vm1.HeaderWorkspaceBadgeText);
                Assert.IsTrue(vm1.PlayShowCueAsync(videoCue1, useFade: true).GetAwaiter().GetResult());
                Assert.AreEqual(ShowProgramSourceKind.LocalVideo, vm1.ActiveProgramSource);
                Assert.AreEqual(videoFile, vp1.LastPlayedPath);
                Assert.AreEqual(12.5, vp1.LastStartSeconds, 0.01);
                Assert.AreEqual("VIDEO · SHOW", vm1.HeaderWorkspaceBadgeText);
                StringAssert.Contains(vm1.HeaderNowPlayingText, videoCue1.Name);
                StringAssert.Contains(vm1.ProgramTallyText, "VIDEO · ");

                vp1.RaiseMediaEnded(videoCue1.Id);
                Assert.AreEqual(videoFile2, vp1.LastPlayedPath);

                // 3. Add mixed Photo + Video Slides, Caption, DurationOverride & Linked Background Audio Cue
                Assert.AreEqual(3, vm1.AddSlideImagesFromPaths(new[] { slide1, slideVideo, slide2 }));
                Assert.IsFalse(vm1.SlideItems[0].IsVideoSlide);
                Assert.IsTrue(vm1.SlideItems[1].IsVideoSlide);
                Assert.IsFalse(vm1.SlideItems[2].IsVideoSlide);

                vm1.SlideItems[0].Caption = "Chào mừng Gala Dinner 2026";
                vm1.SlideItems[0].DurationOverrideSeconds = 12;
                vm1.NotifySlideItemEdited(vm1.SlideItems[0]);

                vm1.SelectedLinkedAudioCue = audioCue;
                Assert.AreEqual(audioCue.Id, vm1.SlideSettings.LinkedAudioCueId);

                vm1.SlideSettings.IntervalSeconds = 8;
                vm1.SlideSettings.StretchFill = true;
                vm1.SlideSettings.AutoAdvance = true;
                Assert.AreEqual(System.Windows.Media.Stretch.UniformToFill, vp1.LastImageStretchMode);

                vm1.StartSlideshowCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.AreEqual(ShowProgramSourceKind.Slide, vm1.ActiveProgramSource);
                Assert.AreEqual("SLIDE SHOW", vm1.HeaderWorkspaceBadgeText);
                StringAssert.Contains(vm1.HeaderNowPlayingText, "Slide 1/3");
                Assert.IsTrue(vm1.IsSlidePlaying);
                Assert.AreEqual(0, vm1.CurrentSlideIndex);
                Assert.IsTrue(vm1.SlideItems[0].IsActive);
                Assert.IsFalse(vm1.SlideItems[1].IsActive);
                Assert.AreEqual(slide1, vp1.LastPlayedPath);
                Assert.AreEqual("Chào mừng Gala Dinner 2026", vp1.LastSlideCaption);

                vm1.NextSlideCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.AreEqual(1, vm1.CurrentSlideIndex);
                Assert.IsTrue(vm1.SlideItems[1].IsActive);
                Assert.AreEqual(slideVideo, vp1.LastPlayedPath);
                Assert.IsNull(vp1.LastSlideCaption);

                // Mixed Video Slide finishes -> auto-advances to Slide #3
                vp1.RaiseMediaEnded(vp1.ActiveOwnerId!.Value);
                Assert.AreEqual(2, vm1.CurrentSlideIndex);
                Assert.AreEqual(slide2, vp1.LastPlayedPath);

                vm1.PrevSlideCommand.ExecuteAsync(null).GetAwaiter().GetResult();
                Assert.AreEqual(1, vm1.CurrentSlideIndex);

                vm1.ReturnToKaraokeAsync(useFade: false).GetAwaiter().GetResult();
                Assert.AreEqual(ShowProgramSourceKind.Karaoke, vm1.ActiveProgramSource);
                Assert.AreEqual("KARAOKE", vm1.HeaderWorkspaceBadgeText);
                Assert.IsFalse(vm1.IsSlidePlaying);

                // 4. .7zyx round-trip preserves VideoCueAutoNext + Show Cues (Trim/Category/Color/Hotkey/Notes) + Mixed Slides
                vm1.FlushAutoSaveBlocking();
                vm1.Dispose();
                vm1 = null;

                var db2 = DatabaseService.CreateForPath(NullLogger<DatabaseService>.Instance, Path.Combine(tempDir, "d2.db"));
                db2.InitializeAsync().GetAwaiter().GetResult();
                settingsSvc2 = new SettingsService(new SettingsRepository(db2, NullLogger<SettingsRepository>.Instance));
                audio2 = new BassAudioEngine(NullLogger<BassAudioEngine>.Instance);
                var fade2 = new FadeEngine(NullLogger<FadeEngine>.Instance);
                var cross2 = new CrossfadeEngine(audio2, fade2, NullLogger<CrossfadeEngine>.Instance);
                var meta2 = new MetadataService();
                var pre2 = new PreloadManager(audio2, NullLogger<PreloadManager>.Instance);
                var imp2 = new ImportService(meta2);
                var proj2 = new ProjectService(projectPath);
                var search2 = new SearchService();
                hk2 = new HotkeyService(NullLogger<HotkeyService>.Instance);
                var vp2 = new FakeVideoPlayerService();
                var hub2 = new KaraokeSessionHub(NullLogger<KaraokeSessionHub>.Instance);
                yt2 = new YouTubeProxyService(NullLogger<YouTubeProxyService>.Instance);
                server2 = new LocalKaraokeServer(NullLogger<LocalKaraokeServer>.Instance, hub2, yt2, webRoot, Path.Combine(tempDir, "fx2.json"), settingsSvc2);

                var sc2 = new ServiceCollection();
                sc2.AddSingleton<IFadeEngine>(fade2);
                sc2.AddSingleton<IMetadataService>(meta2);
                using var p2 = sc2.BuildServiceProvider();

                vm2 = new MainViewModel(p2, audio2, imp2, proj2, search2, settingsSvc2, hk2, vp2, pre2, cross2, server2);
                vm2.InitializationTask.GetAwaiter().GetResult();

                Assert.IsTrue(vm2.VideoCueAutoNext);
                Assert.AreEqual(3, vm2.ShowStageCues.Count);
                Assert.AreEqual(12.5, vm2.ShowStageCues[0].StartSeconds, 0.01);
                Assert.AreEqual(42.5, vm2.ShowStageCues[0].EndSeconds, 0.01);
                Assert.AreEqual("INTRO", vm2.ShowStageCues[0].Category);
                Assert.AreEqual("#3B82F6", vm2.ShowStageCues[0].AccentColorHex);
                Assert.AreEqual("MC goi dau re", vm2.ShowStageCues[0].Notes);
                Assert.AreEqual("Ctrl+Shift+9", vm2.ShowStageCues[0].HotkeyText);
                Assert.AreEqual(3, vm2.SlideItems.Count);
                Assert.IsTrue(vm2.SlideItems[1].IsVideoSlide);
                Assert.AreEqual("Chào mừng Gala Dinner 2026", vm2.SlideItems[0].Caption);
                Assert.AreEqual(12.0, vm2.SlideItems[0].DurationOverrideSeconds, 0.01);
                Assert.AreEqual(audioCue.Id, vm2.SlideSettings.LinkedAudioCueId);
                Assert.AreEqual(8.0, vm2.SlideSettings.IntervalSeconds, 0.01);
                Assert.IsTrue(vm2.SlideSettings.StretchFill);
            }
            catch (Exception ex) { staEx = ex; }
            finally
            {
                try { vm1?.Dispose(); } catch { }
                try { vm2?.Dispose(); } catch { }
                try { hk1?.Dispose(); } catch { }
                try { hk2?.Dispose(); } catch { }
                try { audio1?.Dispose(); } catch { }
                try { audio2?.Dispose(); } catch { }
                try { server1?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { server2?.DisposeAsync().AsTask().GetAwaiter().GetResult(); } catch { }
                try { yt1?.Dispose(); } catch { }
                try { yt2?.Dispose(); } catch { }
                try { settingsSvc1?.Dispose(); } catch { }
                try { settingsSvc2?.Dispose(); } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }

        if (staEx is not null)
            Assert.Fail($"ShowDeck STA test failed: {staEx}");
    }

    private static string CreateTinyPngFile(string path)
    {
        var pixels = new byte[8 * 8 * 4];
        var bmp = System.Windows.Media.Imaging.BitmapSource.Create(
            8, 8, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null, pixels, 8 * 4);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        encoder.Save(fs);
        return path;
    }

    private static string FindDemoRootDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ShowCuePlayer.csproj")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException($"Could not locate demo root above {AppContext.BaseDirectory}");
    }

    private static void AssertBrushHex(ResourceDictionary res, string key, string expectedHex)
    {
        Assert.IsTrue(res.Contains(key), $"Missing resource brush '{key}'.");
        var brush = res[key] as SolidColorBrush;
        Assert.IsNotNull(brush, $"Resource '{key}' is not a SolidColorBrush.");
        var actual = $"#{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}";
        Assert.AreEqual(expectedHex, actual, $"Unexpected color for '{key}'.");
    }
}
